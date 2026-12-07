using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core;
using LeagueBackupper.Core.Layout;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Optimization;
using LeagueBackupper.Core.Pack;
using LeagueBackupper.Core.Structure;

namespace Test;

[TestClass]
public class RepositoryOptimizerTests
{
    private string _root = null!;
    private string Source => Path.Combine(_root, "source");
    private string Destination => Path.Combine(_root, "destination");
    private string Workspace => Path.Combine(_root, "workspace");
    private static string Hash(byte[] data) => Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
    private static RepositoryOptimizationSettings Settings() => new()
    {
        PerformanceStatistics = false, VerificationCacheGiB = 0,
        Analysis = new() { BudgetsGiB = [2], AffinityBudgetGiB = 2, ContainerGiB = 1 }, MaterializationCacheGiB = 1
    };

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "lb-optimize-" + Guid.NewGuid().ToString("N"));
        foreach (string dir in new[] { "data", "patches", "chunksinfo" }) Directory.CreateDirectory(Path.Combine(Source, dir));
        byte[][] data = [[1, 2, 3], [4, 5], []];
        using (var archive = ZipFile.Open(Path.Combine(Source, "data", "a.zip"), ZipArchiveMode.Create))
            foreach (byte[] bytes in data)
            { using var output = archive.CreateEntry(Hash(bytes), CompressionLevel.NoCompression).Open(); output.Write(bytes); }
        string[] versions = ["one", "two"];
        foreach (string version in versions)
        {
            int[] order = version == "one" ? [1, 0, 1, 2] : [0, 1, 0];
            byte[] expected = order.SelectMany(i => data[i]).ToArray();
            var definition = new MultiChunkFileInfo { FileHash = Hash(expected), Length = expected.Length,
                Chunks = order.Select(i => new ChunkInfo { Hash = Hash(data[i]), Length = data[i].Length }).ToList() };
            File.WriteAllText(Path.Combine(Source, "patches", version + ".json"), JsonSerializer.Serialize(new PatchInfo(version)
            { PatchFiles = new() { new PatchFileInfo("test.bin", expected.Length, Hash(expected), version) } }));
            File.WriteAllText(Path.Combine(Source, "chunksinfo", version + ".json"), JsonSerializer.Serialize(new[] { definition }));
        }
        File.WriteAllText(Path.Combine(Source, "info.json"), JsonSerializer.Serialize(new RepoInfo { Version = "1", PatchVersions = versions.ToList() }));
    }

    [TestCleanup] public void Cleanup() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [TestMethod]
    public void OneCommandVerifiesEveryVersionBeforePublicationAndPreservesSource()
    {
        var before = Directory.GetFiles(Source, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        var state = new RepositoryOptimizer().Run(Source, Destination, Workspace, Settings());
        Assert.AreEqual("success", state.Status);
        Assert.AreEqual(5, state.Completed.Count);
        Assert.AreEqual(2, state.Validation!.VersionCount);
        Assert.AreEqual(2L, state.Validation.FileCount);
        Assert.IsTrue(PackRepositoryMigration.IsPack(Destination));
        Assert.IsFalse(Directory.Exists(Path.Combine(Workspace, "candidate-repository")));
        foreach (var item in before) CollectionAssert.AreEqual(item.Value, File.ReadAllBytes(item.Key));
        Assert.IsTrue(File.Exists(Path.Combine(Workspace, "selection.json")));
        Assert.IsTrue(File.Exists(Path.Combine(Workspace, "verification.json")));
        Assert.IsFalse(File.Exists(Path.Combine(Workspace, "analyze.stats.json")));
        var resumed = new RepositoryOptimizer().Run(Source, Destination, Workspace, options: new() { Resume = true });
        Assert.AreEqual("success", resumed.Status);
    }

    [TestMethod]
    public void PauseAtEveryStageAndResumeWithExternalDecision()
    {
        var optimizer = new RepositoryOptimizer();
        optimizer.Run(Source, Destination, Workspace, Settings(), new() { StopAfter = OptimizationStage.Analyze });
        Assert.IsFalse(Directory.Exists(Destination));
        var analysis = DefaultLayoutAnalysis.Load(Path.Combine(Workspace, "analysis"));
        var candidate = analysis.Candidates.Single(c => c.Id == "batch-affinity-2g");
        string decision = Path.Combine(_root, "decision.json");
        File.WriteAllText(decision, JsonSerializer.Serialize(new { Candidate = candidate.Id, PlanSha256 = candidate.Sha256, Reason = "Reviewed externally", Scores = Array.Empty<object>() }));
        var state = optimizer.Run(Source, Destination, Workspace, options: new()
        { Resume = true, StopAfter = OptimizationStage.Select, DecisionFile = decision });
        Assert.AreEqual("external-decision", state.Selection!.Selector);
        optimizer.Run(Source, Destination, Workspace, options: new() { Resume = true, StopAfter = OptimizationStage.Materialize });
        Assert.IsTrue(Directory.Exists(Path.Combine(Workspace, "candidate-repository")));
        Assert.IsFalse(Directory.Exists(Destination));
        optimizer.Run(Source, Destination, Workspace, options: new() { Resume = true, StopAfter = OptimizationStage.Verify });
        Assert.IsFalse(Directory.Exists(Destination));
        state = optimizer.Run(Source, Destination, Workspace, options: new() { Resume = true });
        Assert.AreEqual("success", state.Status);
    }

    [TestMethod]
    public void ResumeRejectsChangedSourceAndSettingsAndPlans()
    {
        var optimizer = new RepositoryOptimizer();
        optimizer.Run(Source, Destination, Workspace, Settings(), new() { StopAfter = OptimizationStage.Analyze });
        var settings = Settings(); settings.Selector = "minimum-ranges";
        Assert.ThrowsException<InvalidDataException>(() => optimizer.Run(Source, Destination, Workspace, settings, new() { Resume = true }));
        string plan = Directory.GetFiles(Path.Combine(Workspace, "analysis"), "*.tsv")[0];
        string original = File.ReadAllText(plan); File.AppendAllText(plan, "\n");
        Assert.ThrowsException<InvalidDataException>(() => optimizer.Run(Source, Destination, Workspace, options: new() { Resume = true }));
        File.WriteAllText(plan, original);
        File.AppendAllText(Path.Combine(Source, "info.json"), " ");
        Assert.ThrowsException<InvalidDataException>(() => optimizer.Run(Source, Destination, Workspace, options: new() { Resume = true }));
        Assert.IsFalse(Directory.Exists(Destination));
    }

    private sealed class FailingValidator : IRepositoryOptimizationValidation
    {
        public RepositoryValidationResult Verify(OptimizationContext context, string repository) => throw new InvalidDataException("simulated invalid payload");
    }

    [TestMethod]
    public void ValidationFailureNeverPublishesAndCanRetryVerification()
    {
        Assert.ThrowsException<InvalidDataException>(() => new RepositoryOptimizer(validation: new FailingValidator())
            .Run(Source, Destination, Workspace, Settings()));
        Assert.IsFalse(Directory.Exists(Destination));
        Assert.IsTrue(Directory.Exists(Path.Combine(Workspace, "candidate-repository")));
        var state = new RepositoryOptimizer().Run(Source, Destination, Workspace, options: new() { Resume = true });
        Assert.AreEqual("success", state.Status);
    }

    [TestMethod]
    public void RejectsExistingOrNestedPathsAndUnknownStrategies()
    {
        var optimizer = new RepositoryOptimizer();
        Assert.ThrowsException<IOException>(() => optimizer.Run(Source, Path.Combine(Source, "output"), Workspace, Settings()));
        Assert.ThrowsException<IOException>(() => optimizer.Run(Source, Destination, Path.Combine(Source, "work"), Settings()));
        var settings = Settings(); settings.Selector = "missing";
        Assert.ThrowsException<ArgumentException>(() => optimizer.Run(Source, Destination, Workspace, settings));
        Directory.CreateDirectory(Destination);
        Assert.ThrowsException<IOException>(() => optimizer.Run(Source, Destination, Workspace, Settings()));
    }

    [TestMethod]
    public void SelectionUsesWeightsLimitsAndDeterministicTieBreak()
    {
        RepositoryLayoutAnalyzer.Metric Metric(string name, long ranges, long read) => new(name, "v", 4, 1, 10, ranges, ranges, 100, read, read - 100);
        var analysis = new LayoutAnalysisResult("unused", new[]
        {
            new LayoutCandidate("bad", "bad", "bad", new[] { Metric("bad", 200, 100) }),
            new LayoutCandidate("b", "b", "b", new[] { Metric("b", 50, 100) }),
            new LayoutCandidate("a", "a", "a", new[] { Metric("a", 50, 100) })
        }, new[] { Metric("historical-virtual-raw", 100, 100) });
        var result = new BalancedLayoutSelector().Select(analysis, new());
        Assert.AreEqual("a", result.Candidate);
        Assert.IsFalse(result.Scores.Single(s => s.Id == "bad").Eligible);
        Assert.AreEqual("minimum-ranges", new MinimumRangesSelector().Select(analysis, new()).Selector);
    }

    private sealed class Observer : IOptimizationStageObserver
    {
        public List<OptimizationStage> Seen { get; } = new();
        public void BeforeStage(OptimizationStage stage, OptimizationContext context) => Seen.Add(stage);
        public void AfterStage(OptimizationStage stage, OptimizationContext context) { }
    }
    private sealed class CustomSelector : ILayoutSelectionStrategy
    {
        public string Id => "custom";
        public LayoutSelection Select(LayoutAnalysisResult result, SelectionSettings settings)
        {
            var candidate = result.Candidates.Single(c => c.Id == "first-use");
            return new(candidate.Id, candidate.Sha256, Id, "Injected application strategy", Array.Empty<CandidateScore>());
        }
    }

    [TestMethod]
    public void CoreAcceptsInjectedSelectionAndStageObserver()
    {
        var observer = new Observer(); var selector = new CustomSelector(); var settings = Settings(); settings.Selector = selector.Id;
        var optimizer = new RepositoryOptimizer(selectors: new Dictionary<string, ILayoutSelectionStrategy> { [selector.Id] = selector }, observers: new[] { observer });
        var state = optimizer.Run(Source, Destination, Workspace, settings, new() { StopAfter = OptimizationStage.Select });
        Assert.AreEqual("first-use", state.Selection!.Candidate);
        CollectionAssert.AreEqual(new[] { OptimizationStage.Analyze, OptimizationStage.Select }, observer.Seen);
    }

    private sealed class ReverseGenerator : ILayoutCandidateGenerator
    {
        public string Id => "reverse";
        public IEnumerable<int> Order(IReadOnlyList<LayoutChunkProfile> chunks) => chunks.Reverse().Select(c => c.Id);
    }

    [TestMethod]
    public void CoreAcceptsCustomCandidateAlgorithmAndRejectsStaleExternalDecision()
    {
        var generator = new ReverseGenerator(); var settings = Settings(); settings.Analysis.CandidateAlgorithms = [generator.Id];
        var optimizer = new RepositoryOptimizer(analysis: new DefaultLayoutAnalysis(
            new Dictionary<string, ILayoutCandidateGenerator> { [generator.Id] = generator }));
        optimizer.Run(Source, Destination, Workspace, settings, new() { StopAfter = OptimizationStage.Analyze });
        var analysis = DefaultLayoutAnalysis.Load(Path.Combine(Workspace, "analysis"));
        Assert.AreEqual(generator.Id, analysis.Candidates.Single().Id);
        string path = Path.Combine(_root, "decision.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { Candidate = generator.Id, PlanSha256 = "bad" }));
        Assert.ThrowsException<InvalidDataException>(() => optimizer.Run(Source, Destination, Workspace,
            options: new() { Resume = true, DecisionFile = path }));
        Assert.IsFalse(Directory.Exists(Destination));
        var state = optimizer.Run(Source, Destination, Workspace,
            options: new() { Resume = true, Candidate = generator.Id, StopAfter = OptimizationStage.Select });
        Assert.AreEqual("manual", state.Selection!.Selector);
        Assert.ThrowsException<InvalidOperationException>(() => optimizer.Run(Source, Destination, Workspace,
            options: new() { Resume = true, Candidate = generator.Id }));
    }

    [TestMethod]
    public void ResumeRejectsCandidateModifiedAfterMaterialization()
    {
        var optimizer = new RepositoryOptimizer();
        optimizer.Run(Source, Destination, Workspace, Settings(), new() { StopAfter = OptimizationStage.Materialize });
        string info = Path.Combine(Workspace, "candidate-repository", "info.json");
        File.AppendAllText(info, " ");
        Assert.ThrowsException<InvalidDataException>(() => optimizer.Run(Source, Destination, Workspace, options: new() { Resume = true }));
        Assert.IsFalse(Directory.Exists(Destination));
    }

    [TestMethod]
    public void SelectionRejectsRegressingCandidatesAndInvalidSettings()
    {
        var baseline = new RepositoryLayoutAnalyzer.Metric("historical-virtual-raw", "v", 4, 1, 1, 10, 10, 10, 10, 0);
        var analysis = new LayoutAnalysisResult("unused", new[]
        {
            new LayoutCandidate("bad", "unused", "hash", new[] { baseline with { Layout = "bad", MergedRanges = 20 } })
        }, new[] { baseline });
        Assert.ThrowsException<InvalidOperationException>(() => new BalancedLayoutSelector().Select(analysis, new()));
        var settings = Settings(); settings.Analysis.AffinityBudgetGiB = 8;
        Assert.ThrowsException<ArgumentException>(() => settings.Validate());
        Assert.ThrowsException<ArgumentException>(() => new SelectionSettings { RangeWeight = double.NaN }.Validate());
    }

    private sealed class DuplicateGenerator : ILayoutCandidateGenerator
    {
        public string Id => "duplicate";
        public IEnumerable<int> Order(IReadOnlyList<LayoutChunkProfile> chunks) => new[] { 0, 0 };
    }

    [TestMethod]
    public void InvalidInjectedGeneratorCannotPublishIncompleteLayout()
    {
        var generator = new DuplicateGenerator(); var settings = Settings(); settings.Analysis.CandidateAlgorithms = [generator.Id];
        var optimizer = new RepositoryOptimizer(analysis: new DefaultLayoutAnalysis(
            new Dictionary<string, ILayoutCandidateGenerator> { [generator.Id] = generator }));
        Assert.ThrowsException<InvalidDataException>(() => optimizer.Run(Source, Destination, Workspace, settings));
        Assert.IsFalse(Directory.Exists(Destination));
    }

    [TestMethod]
    public void OptionalStatisticsAreWrittenForStagesAndNestedVersionValidation()
    {
        var settings = Settings(); settings.PerformanceStatistics = true;
        var state = new RepositoryOptimizer().Run(Source, Destination, Workspace, settings);
        Assert.AreEqual("success", state.Status);
        foreach (string stage in new[] { "analyze", "select", "materialize", "verify", "publish" })
        {
            using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(Workspace, stage + ".stats.json")));
            Assert.AreEqual("success", report.RootElement.GetProperty("Status").GetString());
        }
        Assert.AreEqual(2, Directory.GetFiles(Path.Combine(Workspace, "validation"), "*.stats.json").Length);
        Assert.IsNull(LeagueBackupper.Core.Diagnostics.PerformanceStatistics.Current);
    }
}