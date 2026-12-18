using System.IO.Compression;
using System.Text.Json;
using LeagueBackupper.Core.Layout;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Optimization;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.Pack;

/// <summary>Read-only 1.x ZIP input to a new, fully verified 2.0 Pack repository.</summary>
public static class RepositoryConverter
{
    public static void Convert(string source, string destination, bool optimize = false,
        string? workspace = null, int cacheGiB = 4, bool statistics = true, Action<string>? progress = null)
    {
        if (cacheGiB < 1 || cacheGiB > 64) throw new ArgumentOutOfRangeException(nameof(cacheGiB));
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        workspace = Path.GetFullPath(workspace ?? destination + ".conversion");
        PackRepositoryMigration.EnsureSeparatePaths(source, destination);
        PackRepositoryMigration.EnsureSeparatePaths(source, workspace);
        PackRepositoryMigration.EnsureSeparatePaths(destination, workspace);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
        if (Path.Exists(destination) || Path.Exists(workspace))
            throw new IOException("Destination and conversion workspace must not exist. No overwrite or automatic resume.");
        if (PackRepositoryMigration.IsPack(source)) throw new NotSupportedException("Conversion expects a 1.x ZIP repository, not Pack.");
        foreach (string path in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories))
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Source contains a reparse point.");
        using var locks = new PackRepositoryMigration.SourceReadLocks(source);
        var snapshot = PackRepositoryMigration.Snapshot(source);
        var oldInfo = JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(Path.Combine(source, "info.json")))
            ?? throw new InvalidDataException("Invalid info.json.");
        if (!Version.TryParse(oldInfo.Version, out var format) || format.Major != 1)
            throw new NotSupportedException("Only repository format 1.x can be converted; 2.x Pack uses optimize-repository instead.");
        var versions = oldInfo.PatchVersions ?? throw new InvalidDataException("Missing PatchVersions: original import order cannot be inferred safely.");
        if (versions.Count == 0 || versions.Distinct(StringComparer.OrdinalIgnoreCase).Count() != versions.Count ||
            versions.Any(v => string.IsNullOrWhiteSpace(v) || Path.GetFileName(v) != v || v.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException("Empty, duplicate or invalid import versions.");
        foreach (string directory in new[] { "patches", "chunksinfo" })
        {
            var names = Directory.GetFiles(Path.Combine(source, directory), "*.json").Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.Ordinal);
            if (!names.SetEquals(versions)) throw new InvalidDataException("Unregistered/missing version metadata in " + directory);
        }
        string[] archives = Directory.GetFiles(Path.Combine(source, "data"), "*.zip");
        if (archives.Length == 0 || Directory.EnumerateFiles(Path.Combine(source, "data"), "*.lbp").Any())
            throw new InvalidDataException("Missing ZIP data or mixed storage formats.");
        var lengths = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (string path in archives)
        {
            progress?.Invoke("Inspecting legacy ZIP: " + Path.GetFileName(path));
            using var archive = ZipFile.OpenRead(path);
            foreach (var entry in archive.Entries)
                if (entry.Name != entry.FullName || entry.Name.Length != 32 || !entry.Name.All(c => char.IsAsciiHexDigit(c)) ||
                    entry.Name != entry.Name.ToLowerInvariant() || !lengths.TryAdd(entry.Name, entry.Length))
                    throw new InvalidDataException("Duplicate or invalid ZIP chunk: " + entry.FullName);
        }
        PackRepositoryMigration.VerifyManifests(source, lengths);
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var dependencies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string version in versions)
        {
            var patch = JsonSerializer.Deserialize<PatchInfo>(File.ReadAllText(Path.Combine(source, "patches", version + ".json")))!;
            if (patch.PatchVersion != version) throw new InvalidDataException("Patch identity mismatch: " + version);
            var definitions = JsonSerializer.Deserialize<List<MultiChunkFileInfo>>(File.ReadAllText(Path.Combine(source, "chunksinfo", version + ".json")))!;
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var chunk in definitions.SelectMany(file => file.Chunks))
            {
                if (!lengths.TryGetValue(chunk.Hash, out long length) || length != chunk.Length)
                    throw new InvalidDataException("Missing chunk or length mismatch: " + chunk.Hash);
                if (owners.TryGetValue(chunk.Hash, out string? owner))
                { if (owner != version) used.Add(owner); }
                else owners.Add(chunk.Hash, version);
            }
            dependencies.Add(version, versions.Where(used.Contains).ToList());
        }
        if (lengths.Keys.Any(hash => !owners.ContainsKey(hash)))
            throw new InvalidDataException("Unregistered ZIP chunks found; inspect incomplete legacy imports before conversion.");
        var upgraded = new RepoInfo { Version = RepoInfo.CurrentFormatVersion, PatchVersions = versions.ToList(), PatchDependencies = dependencies };
        long required = checked(lengths.Values.Sum() + lengths.Count * 32L + archives.Length * 80L + 1024L * 1024 * 1024);
        var drive = new DriveInfo(Path.GetPathRoot(destination)!);
        if (drive.IsReady && drive.AvailableFreeSpace < required)
            throw new IOException($"Insufficient destination space; estimated minimum {required} bytes including 1 GiB reserve.");
        Directory.CreateDirectory(workspace);
        using var jobLock = new FileStream(Path.Combine(workspace, "job.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var settings = new RepositoryOptimizationSettings
        {
            PerformanceStatistics = statistics, VerificationCacheGiB = cacheGiB,
            MaterializationCacheGiB = cacheGiB,
            Analysis = new() { ContainerGiB = Math.Min(4, cacheGiB) }
        };
        var context = new OptimizationContext(source, destination, workspace, settings, progress);
        var state = new ConversionReport { Source = source, Destination = destination, Optimize = optimize, OriginalVersion = oldInfo.Version };
        string statePath = Path.Combine(workspace, "conversion.json");
        void CheckSource()
        {
            if (!snapshot.OrderBy(p => p.Key).SequenceEqual(PackRepositoryMigration.Snapshot(source).OrderBy(p => p.Key)))
                throw new IOException("Source changed during conversion; destination must not be published.");
        }
        void FinalizeRepository(string staging)
        {
            OptimizationArtifacts.Write(Path.Combine(staging, "info.json"), upgraded);
            Shared.EnsureSupportedVersion(staging);
            RepositoryStorageAnalyzer.Record(staging);
            state.Validation = new FullRepositoryOptimizationValidation().Verify(context, staging);
            CheckSource();
            // Close validation reports and all Pack handles before the caller renames staging.
        }
        OptimizationArtifacts.Write(statePath, state);
        OptimizationArtifacts.Write(Path.Combine(workspace, "source-audit.json"), snapshot);
        try
        {
            if (optimize)
            {
                var analysis = new DefaultLayoutAnalysis().Analyze(context);
                var selection = new BalancedLayoutSelector().Select(analysis, settings.Selection);
                state.Selection = selection;
                OptimizationArtifacts.Write(Path.Combine(workspace, "selection.json"), selection);
                var candidate = analysis.Candidates.Single(c => c.Id == selection.Candidate);
                RepositoryLayoutMaterializer.RunCore(source, candidate.PlanPath, destination, progress, cacheGiB, FinalizeRepository);
            }
            else PackRepositoryMigration.MigrateCore(source, destination, progress, FinalizeRepository);
            state.Status = "success";
            OptimizationArtifacts.Write(statePath, state);
            progress?.Invoke("Converted and fully verified 2.0 Pack repository: " + destination);
        }
        catch (Exception exception)
        {
            state.Status = Directory.Exists(destination) ? "published-report-error" : "failed";
            state.Error = exception.ToString();
            OptimizationArtifacts.Write(statePath, state);
            throw new IOException($"Conversion did not complete normally. Source opened read-only; inspect workspace {workspace} and any incomplete output. Nothing is overwritten on retry.", exception);
        }
    }

    private sealed class ConversionReport
    {
        public string Source { get; set; } = "";
        public string Destination { get; set; } = "";
        public string OriginalVersion { get; set; } = "";
        public bool Optimize { get; set; }
        public string Status { get; set; } = "running";
        public string? Error { get; set; }
        public LayoutSelection? Selection { get; set; }
        public RepositoryValidationResult? Validation { get; set; }
    }
}