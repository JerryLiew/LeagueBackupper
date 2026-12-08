using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core;
using LeagueBackupper.Core.Layout;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Structure;
using LeagueBackupper.Core.Pack;
using LeagueBackupper.Core.Pipeline;

namespace Test;

[TestClass]
public class RepositoryLayoutAnalyzerTests
{
    [TestMethod]
    public void AnalysisPreservesSourceAndPlansEveryChunkExactlyOnceAtAllBudgets()
    {
        string root = Path.Combine(Path.GetTempPath(), "lb-layout-" + Guid.NewGuid().ToString("N"));
        try
        {
            string source = Path.Combine(root, "source"), reports = Path.Combine(root, "reports");
            foreach (string dir in new[] { "data", "patches", "chunksinfo" }) Directory.CreateDirectory(Path.Combine(source, dir));
            byte[][] payloads = [[1, 2], [3, 4, 5], [], [6]];
            string[] hashes = payloads.Select(b => Convert.ToHexString(MD5.HashData(b)).ToLowerInvariant()).ToArray();
            using (var archive = ZipFile.Open(Path.Combine(source, "data", "a.zip"), ZipArchiveMode.Create))
                for (int i = 0; i < payloads.Length; i++)
                { using var output = archive.CreateEntry(hashes[i], CompressionLevel.NoCompression).Open(); output.Write(payloads[i]); }
            string[] versions = ["a", "b"];
            foreach (string version in versions)
            {
                int[] order = version == "a" ? [1, 0, 1, 2] : [0, 1];
                string fileHash = version;
                long length = order.Sum(i => payloads[i].Length);
                var definition = new MultiChunkFileInfo { FileHash = fileHash, Length = length,
                    Chunks = order.Select(i => new ChunkInfo { Hash = hashes[i], Length = payloads[i].Length }).ToList() };
                File.WriteAllText(Path.Combine(source, "patches", version + ".json"), JsonSerializer.Serialize(new PatchInfo(version)
                { PatchFiles = new() { new PatchFileInfo("test", length, fileHash, version) } }));
                File.WriteAllText(Path.Combine(source, "chunksinfo", version + ".json"), JsonSerializer.Serialize(new[] { definition }));
            }
            File.WriteAllText(Path.Combine(source, "info.json"), JsonSerializer.Serialize(new RepoInfo { Version = "1.0", PatchVersions = versions.ToList() }));
            var original = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
            RepositoryLayoutAnalyzer.Run(source, reports);
            foreach (var pair in original) CollectionAssert.AreEqual(pair.Value, File.ReadAllBytes(pair.Key));
            using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(reports, "summary.json")));
            Assert.AreEqual("success", summary.RootElement.GetProperty("Status").GetString());
            Assert.AreEqual(1, summary.RootElement.GetProperty("UnreferencedChunks").GetInt32());
            var metrics = JsonSerializer.Deserialize<List<RepositoryLayoutAnalyzer.Metric>>(File.ReadAllText(Path.Combine(reports, "metrics.json")))!;
            Assert.AreEqual(30, metrics.Count);
            Assert.IsTrue(metrics.All(m => m.RequiredBytes == 5 && m.ReadBytes >= m.RequiredBytes && m.MergedRanges <= m.ExactRanges));
            foreach (string plan in Directory.GetFiles(reports, "*.tsv"))
            {
                string[] plannedHashes = File.ReadAllLines(plan).Skip(1).Select(line => line.Split('\t')[0]).ToArray();
                CollectionAssert.AreEquivalent(hashes, plannedHashes);
            }
            string destination = Path.Combine(root, "reordered");
            string selectedPlan = Path.Combine(reports, "batch-affinity-4g.tsv");
            RepositoryLayoutMaterializer.Run(source, selectedPlan, destination);
            Assert.IsTrue(PackRepositoryMigration.IsPack(destination));
            using (var provider = new PackChunkDataProvider(Path.Combine(destination, "data")))
            {
                provider.Init("test");
                for (int i = 0; i < payloads.Length; i++)
                {
                    using var input = provider.OpenRead(hashes[i]);
                    using var output = new MemoryStream(); input.CopyTo(output);
                    CollectionAssert.AreEqual(payloads[i], output.ToArray());
                }
            }
            foreach (string version in versions)
            {
                string output = Path.Combine(root, "extracted-" + version);
                var pipeline = new DefaultPatchExtractPipelineBuilder(destination, output,
                    batchCacheBytes: 16, enableExperimentalPack: true).Build();
                pipeline.Extract(version);
                int[] order = version == "a" ? [1, 0, 1, 2] : [0, 1];
                CollectionAssert.AreEqual(order.SelectMany(i => payloads[i]).ToArray(), File.ReadAllBytes(Path.Combine(output, "test")));
            }
            foreach (var pair in original) CollectionAssert.AreEqual(pair.Value, File.ReadAllBytes(pair.Key));
            Assert.ThrowsException<IOException>(() => RepositoryLayoutMaterializer.Run(source, selectedPlan, destination));
            Assert.ThrowsException<IOException>(() => RepositoryLayoutMaterializer.Run(source, selectedPlan, Path.Combine(source, "nested")));
            string badPlan = Path.Combine(root, "bad.tsv");
            string[] lines = File.ReadAllLines(selectedPlan);
            File.WriteAllLines(badPlan, lines.Concat(new[] { lines[1] }));
            Assert.ThrowsException<InvalidDataException>(() => RepositoryLayoutMaterializer.Run(source, badPlan, Path.Combine(root, "bad-output")));
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "bad-output")));
            Assert.ThrowsException<IOException>(() => RepositoryLayoutAnalyzer.Run(source, reports));
            Assert.ThrowsException<IOException>(() => RepositoryLayoutAnalyzer.Run(source, Path.Combine(source, "reports")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}