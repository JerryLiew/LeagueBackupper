using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.Pack;

/// <summary>Read-only, hash-verified subset comparison. Reports warm-cache/order limitations.</summary>
public static class PackReadBenchmark
{
    public static void Run(string zipRepository, string packRepository, string version, string reportFolder)
    {
        PackRepositoryMigration.EnsureSeparatePaths(zipRepository, reportFolder);
        PackRepositoryMigration.EnsureSeparatePaths(packRepository, reportFolder);
        PackRepositoryMigration.ValidateMarker(packRepository);
        if (Directory.Exists(reportFolder)) throw new IOException("Benchmark report directory must be new.");
        Directory.CreateDirectory(reportFolder);
        var patch = new JsonPatchManager(Path.Combine(zipRepository, "patches")).GetPatchInfo(version);
        string[] names = ["DATA/FINAL/Global.wad.client", "DATA/FINAL/UI.wad.client"];
        var selected = patch.PatchFiles.Where(f => names.Contains(f.Filename.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase)).ToList();
        if (selected.Count != names.Length) throw new InvalidDataException("Benchmark representative files are missing.");
        var subset = new PatchInfo(version) { PatchFiles = selected };
        var results = new List<ReadBenchmarkResult>();
        (string Name, int Gap)[] policies = [("zip", 0), ("pack-16", 16), ("pack-64", 64), ("pack-256", 256), ("pack-1024", 1024)];
        for (int round = 0; round < 2; round++)
        {
            var sequence = round == 0 ? policies : policies.Reverse().ToArray();
            foreach (var policy in sequence)
            {
                string name = $"round-{round + 1}-{policy.Name}";
                Console.WriteLine($"Benchmark {name}: {selected.Sum(f => f.Length)} bytes");
                string repository = policy.Name == "zip" ? zipRepository : packRepository;
                using var statistics = new PerformanceStatistics("read-benchmark", Path.Combine(reportFolder, name + ".json"),
                    new() { ["repository"] = repository, ["version"] = version, ["policy"] = policy.Name, ["round"] = (round + 1).ToString(),
                        ["warning"] = "Subset benchmark, activity/order/OS cache uncontrolled; reverse order second round. No cache purging." });
                try
                {
                    ChunkDataProvider source;
                    Func<string, (string Archive, long Order)> order;
                    if (policy.Name == "zip")
                    {
                        var zip = new ZipFilesChunkDataProvider(true, true).WithFolder(Path.Combine(repository, "data"));
                        source = zip; order = zip.GetReadOrder;
                    }
                    else
                    {
                        var pack = new PackChunkDataProvider(Path.Combine(repository, "data"), policy.Gap);
                        source = pack; order = pack.GetReadOrder;
                    }
                    using var data = new DefaultPatchDataProvider(new JsonPatchMultiChunkFileInfoManager(Path.Combine(repository, "chunksinfo")),
                        new BatchChunkDataProvider(source, 2L * 1024 * 1024 * 1024, order));
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    data.Init(subset);
                    foreach (var file in selected)
                    {
                        using var stream = data.ResolvePatchFileStream(file);
                        if (!Convert.ToHexString(MD5.HashData(stream)).Equals(file.Hash, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"Benchmark output hash mismatch: {file.Filename}");
                    }
                    watch.Stop();
                    results.Add(new ReadBenchmarkResult(policy.Name, policy.Gap, round + 1, watch.Elapsed.TotalSeconds));
                    statistics.Complete();
                    File.WriteAllText(Path.Combine(reportFolder, "results.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception exception) { statistics.Fail(exception); throw; }
            }
        }
    }
}

public sealed record ReadBenchmarkResult(string Policy, int GapKiB, int Round, double Seconds);