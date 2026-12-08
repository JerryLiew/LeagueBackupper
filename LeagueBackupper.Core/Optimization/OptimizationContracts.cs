using LeagueBackupper.Core.Layout;

namespace LeagueBackupper.Core.Optimization;

public enum OptimizationStage { Analyze, Select, Materialize, Verify, Publish }

public sealed class RepositoryOptimizationSettings
{
    public int SchemaVersion { get; set; } = 1;
    public LayoutAnalysisSettings Analysis { get; set; } = new();
    public string Selector { get; set; } = "balanced";
    public SelectionSettings Selection { get; set; } = new();
    public int MaterializationCacheGiB { get; set; } = 4;
    public int VerificationCacheGiB { get; set; } = 4;
    public int PackGapKiB { get; set; } = 256;
    public bool PerformanceStatistics { get; set; } = true;

    public void Validate()
    {
        if (SchemaVersion != 1) throw new ArgumentException("Unsupported settings schema.");
        if (Analysis == null || Selection == null || string.IsNullOrWhiteSpace(Selector)) throw new ArgumentException("Missing analysis/selection settings.");
        Analysis.Validate(); Selection.Validate();
        if (MaterializationCacheGiB < Analysis.ContainerGiB || MaterializationCacheGiB > 64 ||
            VerificationCacheGiB < 0 || VerificationCacheGiB > 64 || PackGapKiB < 0 || PackGapKiB > 4096)
            throw new ArgumentException("Invalid cache/merge settings. Materialization cache must fit a container.");
    }
}

public sealed class SelectionSettings
{
    public double RangeWeight { get; set; } = 0.65;
    public double ReadBytesWeight { get; set; } = 0.30;
    public double ContainerVisitsWeight { get; set; } = 0.05;
    public double MaxRangeRatio { get; set; } = 1.05;
    public double MaxReadRatio { get; set; } = 1.10;
    public Dictionary<string, double> VersionWeights { get; set; } = new();
    public Dictionary<int, double> BudgetWeights { get; set; } = new();
    public void Validate()
    {
        if (VersionWeights == null || BudgetWeights == null) throw new ArgumentException("Missing scoring weight maps.");
        double[] values = [RangeWeight, ReadBytesWeight, ContainerVisitsWeight, MaxRangeRatio, MaxReadRatio];
        if (values.Any(v => !double.IsFinite(v) || v < 0) || RangeWeight + ReadBytesWeight + ContainerVisitsWeight <= 0 ||
            MaxRangeRatio < 1 || MaxReadRatio < 1 || VersionWeights.Values.Concat(BudgetWeights.Values).Any(v => !double.IsFinite(v) || v <= 0))
            throw new ArgumentException("Invalid scoring weights or regression limits.");
    }
}

public sealed record LayoutCandidate(string Id, string PlanPath, string Sha256,
    IReadOnlyList<RepositoryLayoutAnalyzer.Metric> Metrics);
public sealed record LayoutAnalysisResult(string Directory, IReadOnlyList<LayoutCandidate> Candidates,
    IReadOnlyList<RepositoryLayoutAnalyzer.Metric> Baseline);
public sealed record CandidateScore(string Id, double Score, bool Eligible, double WorstRangeRatio,
    double WorstReadRatio, string Reason);
public sealed record LayoutSelection(string Candidate, string PlanSha256, string Selector,
    string Reason, IReadOnlyList<CandidateScore> Scores);
public sealed record RepositoryValidationResult(int VersionCount, long FileCount, DateTimeOffset FinishedUtc);
public sealed record OptimizationContext(string Source, string Destination, string Workspace,
    RepositoryOptimizationSettings Settings, Action<string>? Progress);

public interface IRepositoryLayoutAnalysis
{
    LayoutAnalysisResult Analyze(OptimizationContext context);
}
public interface ILayoutSelectionStrategy
{
    string Id { get; }
    LayoutSelection Select(LayoutAnalysisResult analysis, SelectionSettings settings);
}
public interface IRepositoryLayoutMaterialization
{
    void Materialize(OptimizationContext context, LayoutCandidate candidate, string candidateRepository);
}
public interface IRepositoryOptimizationValidation
{
    RepositoryValidationResult Verify(OptimizationContext context, string candidateRepository);
}
public interface IOptimizationStageObserver
{
    // Can audit, request human approval by throwing, or invoke an external service.
    // Called only at stages actually executed; stage artifacts are also on disk.
    void BeforeStage(OptimizationStage stage, OptimizationContext context);
    void AfterStage(OptimizationStage stage, OptimizationContext context);
}

public sealed class OptimizationRunOptions
{
    public bool Resume { get; set; }
    public OptimizationStage StopAfter { get; set; } = OptimizationStage.Publish;
    public string? Candidate { get; set; }
    public string? DecisionFile { get; set; }
}

public sealed class OptimizationState
{
    public int SchemaVersion { get; set; } = 1;
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
    public string SettingsSha256 { get; set; } = "";
    public Dictionary<string, string> SourceSnapshot { get; set; } = new();
    public List<OptimizationStage> Completed { get; set; } = new();
    public string Status { get; set; } = "running";
    public string? Error { get; set; }
    public LayoutSelection? Selection { get; set; }
    public string? CandidateTreeSha256 { get; set; }
    public RepositoryValidationResult? Validation { get; set; }
}