using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.Extract;
using LeagueBackupper.Core.Layout;
using LeagueBackupper.Core.Pipeline;

namespace LeagueBackupper.Core.Optimization;

public sealed class DefaultLayoutAnalysis(
    IReadOnlyDictionary<string, ILayoutCandidateGenerator>? generators = null) : IRepositoryLayoutAnalysis
{
    public LayoutAnalysisResult Analyze(OptimizationContext context)
    {
        string directory = Path.Combine(context.Workspace, "analysis");
        RepositoryLayoutAnalyzer.Run(context.Source, directory, context.Progress, context.Settings.Analysis, generators);
        return Load(directory);
    }

    public static LayoutAnalysisResult Load(string directory)
    {
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "summary.json")));
        if (summary.RootElement.GetProperty("Status").GetString() != "success") throw new InvalidDataException("Analysis is incomplete.");
        var metrics = JsonSerializer.Deserialize<List<RepositoryLayoutAnalyzer.Metric>>(File.ReadAllText(Path.Combine(directory, "metrics.json")))
            ?? throw new InvalidDataException("Missing metrics.");
        var candidates = new List<LayoutCandidate>();
        foreach (var group in metrics.Where(m => m.Layout != "historical-virtual-raw").GroupBy(m => m.Layout))
        {
            if (Path.GetFileName(group.Key) != group.Key || group.Key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("Invalid candidate name.");
            string path = Path.Combine(directory, group.Key + ".tsv");
            candidates.Add(new(group.Key, path, HashFile(path), group.ToArray()));
        }
        if (candidates.Count == 0) throw new InvalidDataException("Analysis produced no candidates.");
        return new(directory, candidates, metrics.Where(m => m.Layout == "historical-virtual-raw").ToArray());
    }

    internal static string HashFile(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }
}

public sealed class DefaultLayoutMaterialization : IRepositoryLayoutMaterialization
{
    public void Materialize(OptimizationContext context, LayoutCandidate candidate, string candidateRepository) =>
        RepositoryLayoutMaterializer.Run(context.Source, candidate.PlanPath, candidateRepository,
            context.Progress, context.Settings.MaterializationCacheGiB);
}

public sealed class FullRepositoryOptimizationValidation : IRepositoryOptimizationValidation
{
    public RepositoryValidationResult Verify(OptimizationContext context, string candidateRepository)
    {
        var info = JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(Path.Combine(candidateRepository, "info.json")))
            ?? throw new InvalidDataException("Invalid candidate info.");
        var versions = info.PatchVersions ?? throw new InvalidDataException("Missing versions.");
        if (versions.Count == 0 || versions.Distinct().Count() != versions.Count) throw new InvalidDataException("Empty/duplicate versions.");
        string reports = Path.Combine(context.Workspace, "validation");
        Directory.CreateDirectory(reports);
        long files = 0;
        foreach (string version in versions)
        {
            if (Path.GetFileName(version) != version || version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("Invalid version name.");
            context.Progress?.Invoke($"Verifying all reconstructed files: {version}");
            using var statistics = context.Settings.PerformanceStatistics ? new PerformanceStatistics("optimize-validate",
                Path.Combine(reports, version + ".stats.json"), new() { ["repository"] = candidateRepository, ["version"] = version }) : null;
            try
            {
                var pipeline = new DefaultPatchExtractPipelineBuilder(candidateRepository, "", validateOnly: true,
                    batchCacheBytes: context.Settings.VerificationCacheGiB * 1024L * 1024 * 1024,
                    packGapKiB: context.Settings.PackGapKiB, enableExperimentalPack: true).Build();
                pipeline.Extract(version);
                if (!((ExtractedDataValidator)pipeline.ExtractedPatchDataProcessor).Identical)
                    throw new InvalidDataException($"Full-file hash validation failed: {version}");
                files += pipeline.PatchManager.GetPatchInfo(version).PatchFiles.Count;
                statistics?.Complete();
                OptimizationArtifacts.Write(Path.Combine(reports, version + ".result.json"),
                    new { Status = "passed", Version = version, FinishedUtc = DateTimeOffset.UtcNow });
            }
            catch (Exception exception) { statistics?.Fail(exception); throw; }
        }
        return new(versions.Count, files, DateTimeOffset.UtcNow);
    }
}

internal static class OptimizationArtifacts
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    internal static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json)
        ?? throw new InvalidDataException($"Invalid artifact: {path}");

    internal static void Write<T>(string path, T value)
    {
        string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, value, Json);
            output.Flush(true);
        }
        File.Move(temporary, path, true);
    }

    internal static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
}