using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.Pack;

namespace LeagueBackupper.Core.Optimization;

/// <summary>
/// Stage-boundary resumable, copy-only optimization. Inject implementations in trusted
/// application code; extension implementations are not sandboxed plugins.
/// </summary>
public sealed class RepositoryOptimizer
{
    private readonly IRepositoryLayoutAnalysis _analysis;
    private readonly IRepositoryLayoutMaterialization _materialization;
    private readonly IRepositoryOptimizationValidation _validation;
    private readonly IReadOnlyDictionary<string, ILayoutSelectionStrategy> _selectors;
    private readonly IReadOnlyList<IOptimizationStageObserver> _observers;

    public RepositoryOptimizer(IRepositoryLayoutAnalysis? analysis = null,
        IRepositoryLayoutMaterialization? materialization = null,
        IRepositoryOptimizationValidation? validation = null,
        IReadOnlyDictionary<string, ILayoutSelectionStrategy>? selectors = null,
        IReadOnlyList<IOptimizationStageObserver>? observers = null)
    {
        _analysis = analysis ?? new DefaultLayoutAnalysis();
        _materialization = materialization ?? new DefaultLayoutMaterialization();
        _validation = validation ?? new FullRepositoryOptimizationValidation();
        _selectors = selectors ?? new ILayoutSelectionStrategy[] { new BalancedLayoutSelector(), new MinimumRangesSelector() }.ToDictionary(s => s.Id);
        _observers = observers ?? Array.Empty<IOptimizationStageObserver>();
    }

    public OptimizationState Run(string source, string destination, string workspace,
        RepositoryOptimizationSettings? settings = null, OptimizationRunOptions? options = null, Action<string>? progress = null)
    {
        source = Path.GetFullPath(source); destination = Path.GetFullPath(destination); workspace = Path.GetFullPath(workspace);
        options ??= new();
        if (!Enum.IsDefined(options.StopAfter)) throw new ArgumentException("Invalid stop stage.");
        PackRepositoryMigration.EnsureSeparatePaths(source, destination);
        PackRepositoryMigration.EnsureSeparatePaths(source, workspace);
        PackRepositoryMigration.EnsureSeparatePaths(destination, workspace);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
        if (PackRepositoryMigration.IsPack(source)) PackRepository.RequirePack(source);
        if (!string.Equals(Path.GetPathRoot(workspace), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Workspace must be on the destination volume for rename publication.");
        if (Directory.Exists(workspace))
            foreach (string path in Directory.EnumerateFileSystemEntries(workspace, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Workspace contains a reparse point.");
        foreach (string path in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories))
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Source contains a reparse point.");
        string statePath = Path.Combine(workspace, "state.json"), settingsPath = Path.Combine(workspace, "settings.json");
        if (!options.Resume && (Directory.Exists(workspace) || File.Exists(workspace))) throw new IOException("Workspace must be new; use --resume at a completed stage boundary.");
        if (options.Resume && !File.Exists(statePath)) throw new IOException("No saved optimization state.");
        if (!options.Resume && (Directory.Exists(destination) || File.Exists(destination))) throw new IOException("Destination must not exist.");
        settings ??= options.Resume ? OptimizationArtifacts.Read<RepositoryOptimizationSettings>(settingsPath) : new();
        settings.Validate();
        if (!_selectors.ContainsKey(settings.Selector)) throw new ArgumentException($"Unknown selection strategy: {settings.Selector}");
        if (!Directory.Exists(workspace)) Directory.CreateDirectory(workspace);
        using var jobLock = new FileStream(Path.Combine(workspace, "job.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var sourceLocks = new PackRepositoryMigration.SourceReadLocks(source);
        var snapshot = PackRepositoryMigration.Snapshot(source);
        OptimizationState state;
        if (options.Resume)
        {
            state = OptimizationArtifacts.Read<OptimizationState>(statePath);
            if (state.SchemaVersion != 1 || !SamePath(state.Source, source) || !SamePath(state.Destination, destination) ||
                state.SettingsSha256 != OptimizationArtifacts.Hash(settings) || !SameSnapshot(state.SourceSnapshot, snapshot))
                throw new InvalidDataException("Source, paths, or settings changed. Start a NEW workspace; never reuse stale plans.");
            for (int i = 0; i < state.Completed.Count; i++)
                if ((int)state.Completed[i] != i) throw new InvalidDataException("Invalid stage history.");
        }
        else
        {
            state = new() { Source = source, Destination = destination, SourceSnapshot = snapshot, SettingsSha256 = OptimizationArtifacts.Hash(settings) };
            OptimizationArtifacts.Write(settingsPath, settings);
            OptimizationArtifacts.Write(statePath, state);
        }
        var context = new OptimizationContext(source, destination, workspace, settings, progress);
        string analysisDirectory = Path.Combine(workspace, "analysis"), candidateRepository = Path.Combine(workspace, "candidate-repository");
        LayoutAnalysisResult? analysis = null;
        void Save() => OptimizationArtifacts.Write(statePath, state);
        void CheckSource()
        {
            if (!SameSnapshot(snapshot, PackRepositoryMigration.Snapshot(source))) throw new IOException("Source changed during optimization.");
        }
        void Stage(OptimizationStage stage, Action action)
        {
            if (state.Completed.Contains(stage)) return;
            progress?.Invoke($"[optimize] {stage}");
            foreach (var observer in _observers) observer.BeforeStage(stage, context);
            using var statistics = settings.PerformanceStatistics ? new PerformanceStatistics("optimize-" + stage.ToString().ToLowerInvariant(),
                Path.Combine(workspace, stage.ToString().ToLowerInvariant() + ".stats.json"),
                new() { ["source"] = source, ["destination"] = destination, ["workspace"] = workspace }) : null;
            try
            {
                action(); CheckSource();
                foreach (var observer in _observers) observer.AfterStage(stage, context);
                state.Completed.Add(stage); state.Status = "running"; state.Error = null; Save(); statistics?.Complete();
            }
            catch (Exception exception) { statistics?.Fail(exception); throw; }
        }
        bool Pause(OptimizationStage stage)
        {
            if (options.StopAfter != stage) return false;
            state.Status = "paused"; state.Error = null; Save(); return true;
        }
        void CheckAnalysis()
        {
            var pinned = OptimizationArtifacts.Read<Dictionary<string, string>>(Path.Combine(workspace, "analysis-artifacts.json"));
            if (!SameSnapshot(pinned, AnalysisHashes(analysisDirectory))) throw new InvalidDataException("Analysis artifacts changed; use a NEW workspace for new plans.");
            analysis = DefaultLayoutAnalysis.Load(analysisDirectory);
        }
        void CheckCandidate()
        {
            if (state.CandidateTreeSha256 != TreeIdentity(candidateRepository)) throw new InvalidDataException("Candidate repository changed after materialization/verification.");
        }
        try
        {
            if (state.Completed.Contains(OptimizationStage.Analyze)) CheckAnalysis();
            if (state.Completed.Contains(OptimizationStage.Select))
            {
                var selected = analysis!.Candidates.SingleOrDefault(c => c.Id == state.Selection?.Candidate);
                if (selected == null || selected.Sha256 != state.Selection!.PlanSha256) throw new InvalidDataException("Selected plan no longer matches saved decision.");
                if (options.Candidate != null || options.DecisionFile != null) throw new InvalidOperationException("Selection is already committed. Start a new workspace to change it.");
            }
            if (state.Completed.Contains(OptimizationStage.Publish))
            {
                if (!Directory.Exists(destination) || state.CandidateTreeSha256 != TreeIdentity(destination)) throw new InvalidDataException("Published output changed or missing.");
                state.Status = "success"; Save(); return state;
            }
            if (state.Completed.Contains(OptimizationStage.Materialize) && Directory.Exists(candidateRepository)) CheckCandidate();
            Stage(OptimizationStage.Analyze, () =>
            {
                analysis = _analysis.Analyze(context);
                // Durable artifacts are the interoperability boundary for custom stages.
                if (!SamePath(analysis.Directory, analysisDirectory)) throw new InvalidDataException("Analyzer must write workspace/analysis artifacts.");
                analysis = DefaultLayoutAnalysis.Load(analysisDirectory);
                OptimizationArtifacts.Write(Path.Combine(workspace, "analysis-artifacts.json"), AnalysisHashes(analysisDirectory));
            });
            if (Pause(OptimizationStage.Analyze)) return state;
            Stage(OptimizationStage.Select, () =>
            {
                CheckAnalysis();
                if (options.Candidate != null && options.DecisionFile != null) throw new ArgumentException("Use either candidate or decision file, not both.");
                if (options.DecisionFile != null)
                {
                    string path = Path.GetFullPath(options.DecisionFile);
                    var decision = OptimizationArtifacts.Read<LayoutSelection>(path);
                    var candidate = analysis!.Candidates.SingleOrDefault(c => c.Id == decision.Candidate)
                        ?? throw new InvalidDataException("Decision names an unknown candidate.");
                    if (!candidate.Sha256.Equals(decision.PlanSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Decision plan hash mismatch.");
                    state.Selection = decision with { PlanSha256 = candidate.Sha256, Selector = "external-decision" };
                }
                else if (options.Candidate != null)
                {
                    var candidate = analysis!.Candidates.SingleOrDefault(c => c.Id == options.Candidate) ?? throw new ArgumentException("Unknown candidate.");
                    state.Selection = new(candidate.Id, candidate.Sha256, "manual", "Explicit reviewed candidate; automatic scoring safeguards bypassed.", Array.Empty<CandidateScore>());
                }
                else state.Selection = _selectors[settings.Selector].Select(analysis!, settings.Selection);
                var actual = analysis!.Candidates.SingleOrDefault(c => c.Id == state.Selection.Candidate);
                if (actual == null || actual.Sha256 != state.Selection.PlanSha256) throw new InvalidDataException("Selector returned an unknown or stale plan.");
                OptimizationArtifacts.Write(Path.Combine(workspace, "selection.json"), state.Selection);
            });
            if (Pause(OptimizationStage.Select)) return state;
            Stage(OptimizationStage.Materialize, () =>
            {
                CheckAnalysis();
                using (var summary = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(analysisDirectory, "summary.json"))))
                {
                    long payload = summary.RootElement.GetProperty("PayloadBytes").GetInt64();
                    long count = summary.RootElement.GetProperty("UniqueChunks").GetInt64();
                    long required = checked(payload + count * 32 + 1024L * 1024 * 1024);
                    var drive = new DriveInfo(Path.GetPathRoot(workspace)!);
                    if (drive.IsReady && drive.AvailableFreeSpace < required)
                        throw new IOException($"Insufficient destination space; estimated minimum {required} bytes including 1 GiB reserve. No materialization started.");
                }
                if (Directory.Exists(candidateRepository)) throw new IOException("Uncommitted candidate exists. Inspect it; use a new workspace rather than overwrite/reuse partial work.");
                var candidate = analysis!.Candidates.Single(c => c.Id == state.Selection!.Candidate);
                _materialization.Materialize(context, candidate, candidateRepository);
                PackRepositoryMigration.ValidateMarker(candidateRepository);
                state.CandidateTreeSha256 = TreeIdentity(candidateRepository);
            });
            if (Pause(OptimizationStage.Materialize)) return state;
            Stage(OptimizationStage.Verify, () =>
            {
                CheckCandidate();
                state.Validation = _validation.Verify(context, candidateRepository);
                if (state.Validation.VersionCount <= 0) throw new InvalidDataException("Validator did not verify any versions.");
                CheckCandidate();
                OptimizationArtifacts.Write(Path.Combine(workspace, "verification.json"), state.Validation);
            });
            if (Pause(OptimizationStage.Verify)) return state;
            Stage(OptimizationStage.Publish, () =>
            {
                // Recover an interruption after successful rename but before state save.
                if (Directory.Exists(destination))
                {
                    if (Directory.Exists(candidateRepository) || state.CandidateTreeSha256 != TreeIdentity(destination))
                        throw new IOException("Destination already exists and is not this job's verified output.");
                    return;
                }
                CheckCandidate(); CheckSource();
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                // Cross-volume copies are deliberately not silently substituted for publication.
                Directory.Move(candidateRepository, destination);
            });
            state.Status = "success"; state.Error = null; Save(); return state;
        }
        catch (Exception exception)
        {
            state.Status = "failed"; state.Error = exception.ToString(); Save(); throw;
        }
    }

    private static bool SamePath(string a, string b) => Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar)
        .Equals(Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    private static bool SameSnapshot(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var value) && value == p.Value);
    private static Dictionary<string, string> AnalysisHashes(string directory) => Directory.GetFiles(directory)
        .Where(p => Path.GetExtension(p) is ".json" or ".tsv").Order(StringComparer.Ordinal)
        .ToDictionary(path => Path.GetFileName(path)!, DefaultLayoutAnalysis.HashFile);
    private static string TreeIdentity(string directory)
    {
        foreach (string path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Output contains a reparse point.");
        var snapshot = PackRepositoryMigration.Snapshot(directory);
        return OptimizationArtifacts.Hash(snapshot.OrderBy(p => p.Key).ToArray());
    }
}