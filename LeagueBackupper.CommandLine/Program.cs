using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using CommandLine;
using LeagueBackupper.CommandLine;
using LeagueBackupper.CommandLine.Command;
using LeagueBackupper.Core;
using LeagueBackupper.Core.Extract;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.Pipeline;
using LeagueBackupper.Core.Verification;
using LeagueBackupper.Core.Pack;
using Serilog;

var english = System.Globalization.CultureInfo.GetCultureInfo("en-US");
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = english;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = english;
System.Globalization.CultureInfo.CurrentCulture = english;
System.Globalization.CultureInfo.CurrentUICulture = english;

LoggerConfiguration logger = new LoggerConfiguration()
        .MinimumLevel.Information()
        .Enrich.FromLogContext()
        .WriteTo.Console()
    ;
// Log.Logger = new LoggerConfiguration()
//     .MinimumLevel.Information()
//     .Enrich.FromLogContext()
//     .WriteTo.Console()
//     // .WriteTo.File("logs/info.log", LogEventLevel.Information)
//     // .WriteTo.File("logs/err.log", LogEventLevel.Error)
//     .CreateLogger();
// Test.MyStreamTest();
// Test.Export();\

if (args.Length == 0 || args.Contains("--help"))
    Console.WriteLine("Usage: LeagueBackupper.CommandLine <command> [options]\nExample: LeagueBackupper.CommandLine backup -g \"C:\\Games\\Game\" -r \"D:\\Backups\\League\"\nUse <command> --help for details.");

// Shared.RepoInfo = new RepoInfo();
// Shared.RepoInfo.Version = "1.0.0.0";
// Shared.RepoInfo.PatcheVersions = new List<string>();
// Shared.RepoInfo.PatcheVersions.Add("12.23.45.456");
// Shared.RepoInfo.PatcheVersions.Add("12.23.15.456");
// Shared.RepoInfo.PatcheVersions.Add("12.23.5t5.456");
// Shared.RepoInfo.PatcheVersions.Add("12.23.467.456");
// Shared.SaveRepoInfo();

int ret = Parser.Default.ParseArguments<BackupOptions, ExtractOptions, MigratePackOptions, BenchmarkPackOptions,
        AnalyzeLayoutOptions, MaterializeLayoutOptions, OptimizeRepositoryOptions, VerifyPackOptions,
        VerifyRepositoryOptions, ConvertRepositoryOptions, RepositoryStatsOptions>(args)
    .MapResult(
        (BackupOptions opts) => Backup(opts),
        (ExtractOptions opts) => Extract(opts),
        (MigratePackOptions opts) => MigratePack(opts),
        (BenchmarkPackOptions opts) => BenchmarkPack(opts),
        (AnalyzeLayoutOptions opts) => AnalyzeLayout(opts),
        (MaterializeLayoutOptions opts) => MaterializeLayout(opts),
        (OptimizeRepositoryOptions opts) => OptimizeRepository(opts),
        (VerifyPackOptions opts) => VerifyPack(opts),
        (VerifyRepositoryOptions opts) => VerifyRepository(opts),
        (ConvertRepositoryOptions opts) => ConvertRepository(opts),
        (RepositoryStatsOptions opts) => RepositoryStats(opts),
        errs => 1);
Log.CloseAndFlush();
return ret;

[DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(BackupOptions))]
[DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ExtractOptions))]
[DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(RepoInfo))]
int Backup(BackupOptions options)
{
    if (string.IsNullOrWhiteSpace(options.GameFolder))
    {
        Console.Error.WriteLine("Backup requires --game-folder <Game directory>.");
        return 1;
    }
    using var statistics = StartStatistics("backup", options, options.GameFolder, options.RepoFolder, null, null);
    try
    {
        PackRepositoryMigration.EnsureSeparatePaths(options.GameFolder, options.RepoFolder);
        if (statistics != null) statistics.Report.Context["storageFormat"] = "pack-v1";
        PatchBackupPipelineBuilder
            builder = new DefaultPatchBackupPipelineBuilder(options.GameFolder, options.RepoFolder);
        var backupPipeline = builder.Build();
        backupPipeline.ClientVersionFetched += s =>
        {
            Log.Logger =
                logger.WriteTo.File($"logs/backup_{s}.log").CreateLogger();
            LeagueBackupper.Core.Core.SetLogger(Log.Information, Log.Warning, Log.Error);
        };
        backupPipeline.Backup();
        statistics?.Complete();
    }
    catch (Exception e)
    {
        statistics?.Fail(e);
        Console.WriteLine(e.Message);
        Log.Error("Backup error:{0}", e);
        return 1;
    }   

    /*//not use cfg file.
        ClientDataProvider clientDataProvider =
            new GameFolderClientDataProvider(options.GameFolder, new LogFilter());
        IPatchManager patchManager = new JsonPatchManager(options.PatchFolder);
        BackupDataStorage backupDataStorage = new MultiChunkFileBackupDataStorage(options.PatchBackupStorageFolder);
        string clientVersion = clientDataProvider.GetClientVersion();
        PatchBackupPipeline pipeline = new PatchBackupPipeline(clientDataProvider, patchManager, backupDataStorage);
        Log.Information(clientVersion);
        pipeline.Backup();
        PatchInfo patchInfo = clientDataProvider.GetPatch();
        patchManager.RecordPatch(patchInfo);*/

    return 0;
}

static int test()
{
    return 1;
}

int Extract(ExtractOptions options)
{
    if (!options.ValidateOnly && string.IsNullOrWhiteSpace(options.OutputFolder))
    {
        Console.Error.WriteLine("Specify --output-folder <directory> or use --validate-only.");
        return 1;
    }
    using var statistics = StartStatistics(options.ValidateOnly ? "validate" : "extract", options,
        null, options.RepoFolder, options.OutputFolder, options.PatchVersion);
    try
    {
        Shared.EnsureSupportedVersion(options.RepoFolder);
        if (options.CacheGiB < 0 || options.CacheGiB > 64)
            throw new ArgumentOutOfRangeException(nameof(options.CacheGiB), "cache-gib must be between 0 and 64.");
        if (options.PackGapKiB < 0 || options.PackGapKiB > 4096)
            throw new ArgumentOutOfRangeException(nameof(options.PackGapKiB));
        bool isPack = PackRepositoryMigration.IsPack(options.RepoFolder);
        if (!options.ValidateOnly)
            PackRepositoryMigration.EnsureSeparatePaths(options.RepoFolder, options.OutputFolder);
        PatchExtractPipelineBuilder builder = new DefaultPatchExtractPipelineBuilder(
            options.RepoFolder,
            options.OutputFolder,
            options.ValidateOnly,
            options.CacheGiB * 1024L * 1024 * 1024,
            options.PackGapKiB
        );
        PatchExtractPipeline pipeline = builder.Build();
        if (statistics != null)
        {
            statistics.Report.Context["batchCacheGiB"] = options.CacheGiB.ToString();
            statistics.Report.Context["storageFormat"] = isPack ? "pack-v1" : "zip";
            statistics.Report.Context["packMergeGapKiB"] = options.PackGapKiB.ToString();
            statistics.Report.Context["batchReadOrder"] = isPack ? "pack-then-exact-offset" : "archive-then-central-directory-ordinal";
        }
        var logPrefix = options.ValidateOnly ? "validate" : "extract";
        Log.Logger =
            logger.WriteTo.File($"logs/{logPrefix}_{options.PatchVersion}.log")
                .CreateLogger();
        LeagueBackupper.Core.Core.SetLogger(Log.Information, Log.Warning, Log.Error);
        pipeline.Extract(options.PatchVersion);
        if (options.ValidateOnly)
        {
            var validator = (ExtractedDataValidator)pipeline.ExtractedPatchDataProcessor;
            if (validator.Identical) statistics?.Complete();
            else statistics?.Fail(new InvalidDataException("One or more reconstructed files failed validation."));
            return validator.Identical ? 0 : 1;
        }

        statistics?.Complete();
        return 0;
    }
    catch (Exception e)
    {
        statistics?.Fail(e);
        Log.Error(e.ToString());
        return 1;
    }
}

[DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ConvertRepositoryOptions))]
static int ConvertRepository(ConvertRepositoryOptions options)
{
    try
    {
        RepositoryConverter.Convert(options.Source, options.Destination, options.Optimize,
            options.Workspace, options.CacheGiB, !options.NoStats, Console.WriteLine);
        return 0;
    }
    catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
}

int MigratePack(MigratePackOptions options)
{
    Shared.EnsureSupportedVersion(options.Source);
    // Validate BEFORE creating diagnostics: a stats path inside source must never write there.
    PackRepositoryMigration.EnsureSeparatePaths(options.Source, options.Destination);
    string report = Path.GetFullPath(options.StatsFile ?? Path.Combine("logs", $"migration_{DateTime.UtcNow:yyyyMMdd_HHmmss_fffffff}.json"));
    PackRepositoryMigration.EnsureSeparatePaths(options.Source, report);
    PackRepositoryMigration.EnsureSeparatePaths(options.Destination, report);
    options.StatsFile = report;
    using var statistics = StartStatistics("migrate-pack", options, options.Source, options.Source, options.Destination, null);
    try
    {
        PackRepositoryMigration.Migrate(options.Source, options.Destination, Console.WriteLine);
        statistics?.Complete();
        return 0;
    }
    catch (Exception exception)
    {
        statistics?.Fail(exception);
        Console.Error.WriteLine(exception);
        return 1;
    }
}

static int OptimizeRepository(OptimizeRepositoryOptions options)
{
    try
    {
        Shared.EnsureSupportedVersion(options.Source);
        string destination = Path.GetFullPath(options.Destination);
        string workspace = Path.GetFullPath(options.Workspace ?? destination + ".optimization");
        var json = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
        };
        LeagueBackupper.Core.Optimization.RepositoryOptimizationSettings? settings = null;
        if (options.Config != null)
            settings = JsonSerializer.Deserialize<LeagueBackupper.Core.Optimization.RepositoryOptimizationSettings>(File.ReadAllText(Path.GetFullPath(options.Config)), json)
                ?? throw new InvalidDataException("Invalid configuration.");
        if (options.NoStats || options.Selector != null)
        {
            settings ??= options.Resume
                ? JsonSerializer.Deserialize<LeagueBackupper.Core.Optimization.RepositoryOptimizationSettings>(File.ReadAllText(Path.Combine(workspace, "settings.json")), json)!
                : new();
            if (options.NoStats) settings.PerformanceStatistics = false;
            if (options.Selector != null) settings.Selector = options.Selector;
        }
        if (!Enum.TryParse<LeagueBackupper.Core.Optimization.OptimizationStage>(options.StopAfter, true, out var stage) || !Enum.IsDefined(stage))
            throw new ArgumentException("stop-after must be analyze, select, materialize, verify, or publish.");
        var state = new LeagueBackupper.Core.Optimization.RepositoryOptimizer().Run(options.Source, destination, workspace, settings,
            new() { Resume = options.Resume, StopAfter = stage, Candidate = options.Candidate, DecisionFile = options.DecisionFile }, Console.WriteLine);
        Console.WriteLine($"[optimize] Status: {state.Status}; workspace: {workspace}; destination: {destination}");
        return 0;
    }
    catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
}

int MaterializeLayout(MaterializeLayoutOptions options)
{
    try
    {
        Shared.EnsureSupportedVersion(options.Source);
        string report = Path.GetFullPath(options.StatsFile ?? Path.Combine("logs", $"layout_{DateTime.UtcNow:yyyyMMdd_HHmmss_fffffff}.json"));
        PackRepositoryMigration.EnsureSeparatePaths(options.Source, report);
        PackRepositoryMigration.EnsureSeparatePaths(options.Destination, report);
        if (Path.GetFullPath(options.Plan).Equals(report, StringComparison.OrdinalIgnoreCase)) throw new IOException("Report must not overwrite plan.");
        options.StatsFile = report;
        using var statistics = StartStatistics("materialize-layout", options, options.Source, options.Source, options.Destination, null);
        try
        {
            LeagueBackupper.Core.Layout.RepositoryLayoutMaterializer.Run(options.Source, options.Plan, options.Destination, Console.WriteLine);
            statistics?.Complete(); return 0;
        }
        catch (Exception exception) { statistics?.Fail(exception); throw; }
    }
    catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
}

static int AnalyzeLayout(AnalyzeLayoutOptions options)
{
    try
    {
        Shared.EnsureSupportedVersion(options.Repository);
        LeagueBackupper.Core.Layout.RepositoryLayoutAnalyzer.Run(options.Repository, options.Reports, Console.WriteLine);
        return 0;
    }
    catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
}

static int BenchmarkPack(BenchmarkPackOptions options)
{
    try
    {
        Shared.EnsureSupportedVersion(options.ZipRepository);
        Shared.EnsureSupportedVersion(options.PackRepository);
        PackReadBenchmark.Run(options.ZipRepository, options.PackRepository, options.Version, options.Reports);
        return 0;
    }
    catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
}

[DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(VerifyPackOptions))]
static int VerifyPack(VerifyPackOptions options)
{
    try
    {
        var report = PackIntegrityVerifier.VerifyPath(options.Path, options.Recursive, options.VerifyPayload,
            new Progress<string>(Console.WriteLine));
        PrintVerificationReport(report);
        return report.Success ? 0 : 1;
    }
    catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
}

[DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(VerifyRepositoryOptions))]
static int VerifyRepository(VerifyRepositoryOptions options)
{
    try
    {
        Shared.EnsureSupportedVersion(options.Repository);
        var checks = new IRepositoryVerificationCheck[] { new PackRepositoryVerificationCheck(options.VerifyPayload) };
        var report = new RepositoryVerifier(checks).Verify(options.Repository, new Progress<string>(Console.WriteLine));
        PrintVerificationReport(report);
        return report.Success ? 0 : 1;
    }
    catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
}

[DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(RepositoryStatsOptions))]
static int RepositoryStats(RepositoryStatsOptions options)
{
    try
    {
        string? output = options.Output == null ? null : Path.GetFullPath(options.Output);
        if (output != null)
        {
            PackRepositoryMigration.EnsureSeparatePaths(options.Repository, output);
            if (Path.Exists(output)) throw new IOException("Report output must not exist.");
        }
        var stats = RepositoryStorageAnalyzer.Analyze(options.Repository);
        Console.WriteLine($"Versions: {stats.Versions.Count}; files: {stats.FileCount}; original: {stats.OriginalBytes:N0} bytes");
        Console.WriteLine($"Packs: {stats.PackCount}; Pack files: {stats.PackFileBytes:N0} bytes; unique payload: {stats.UniquePayloadBytes:N0} bytes");
        Console.WriteLine($"Storage/original: {stats.StorageRatio:P2}; space saving: {stats.SpaceSavingRatio:P2} (Pack files only, not filesystem allocation)");
        foreach (var pair in stats.Versions)
            Console.WriteLine($"{pair.Key}: original={pair.Value.OriginalBytes:N0}; new={pair.Value.NewPayloadBytes:N0} bytes/{pair.Value.NewChunkCount:N0} chunks; historical-reuse={pair.Value.HistoricalReusedBytes:N0} bytes/{pair.Value.HistoricalReusedReferences:N0} references; within-version-reuse={pair.Value.WithinVersionReusedBytes:N0} bytes/{pair.Value.WithinVersionReusedReferences:N0} references");
        if (output != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(stream, stats, new JsonSerializerOptions { WriteIndented = true });
        }
        return 0;
    }
    catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
}

static void PrintVerificationReport(VerificationReport report)
{
    Console.WriteLine($"[verify] {report.Scope}: {(report.Success ? "OK" : "FAILED")}");
    foreach (var pair in report.Summary.OrderBy(pair => pair.Key, StringComparer.Ordinal))
    {
        Console.WriteLine($"  {pair.Key}: {pair.Value}");
    }
    foreach (var issue in report.Issues)
    {
        Console.WriteLine($"  [{issue.Check}] {issue.Target}: {issue.Message}");
    }
}

static PerformanceStatistics? StartStatistics(string operation, BaseOptions options, string? source,
    string repository, string? output, string? version)
{
    if (options.NoStats) return null;
    try
    {
        string path = options.StatsFile ?? Path.Combine("logs",
            $"stats_{operation}_{DateTime.UtcNow:yyyyMMdd_HHmmss_fffffff}_{Environment.ProcessId}.json");
        return new PerformanceStatistics(operation, path, new Dictionary<string, string?>
        {
            ["source"] = source == null ? null : Path.GetFullPath(source),
            ["repository"] = Path.GetFullPath(repository),
            ["output"] = string.IsNullOrEmpty(output) ? null : Path.GetFullPath(output),
            ["version"] = version,
            ["buildConfiguration"] =
#if DEBUG
                "Debug"
#else
                "Release"
#endif
        });
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"[statistics] Cannot start diagnostics: {exception.Message}");
        return null;
    }
}

static int UpdateCheck(UpdateCheckOption opt)
{
    string outputMsg = string.Empty;
    if (!Path.Exists(opt.RepoFolder))
    {
        throw new DirectoryNotFoundException(opt.RepoFolder);
    }

    RepoUpdater updater = new RepoUpdater(opt.RepoFolder);
    Version repoVersion = updater.GetRepoVersion();
    Version latestVersion = RepoUpdater.GetCurVersion();
    outputMsg = $"repo ver:{repoVersion} latest ver:{latestVersion}";
    Console.WriteLine(outputMsg);
    return 0;
}

static int UpdateRepoVersion(RepoUpdateOption opts)
{
    RepoUpdater updater = new RepoUpdater(opts.RepoFolder);
    Version dst = new Version(opts.DstVersion);
    Version curVer = updater.GetRepoVersion();
    bool updateResult = updater.Update(RepoUpdater.GetCurVersion());
    if (updateResult)
    {
        Console.WriteLine("Repository update success.");
        return 0;
    }

    Console.WriteLine("Repository update failed.");
    return 1;
}

// when backup, extract all client files first if the type of input is zipfile.
static void Unzip(BackupOptions options)
{
    // need temp folder for extract all clintes
    var tempClientFolder = Path.Join(options.TempFolder, "TempClient");
    ZipArchive zipArchive = new ZipArchive(new FileStream(tempClientFolder, FileMode.Open), ZipArchiveMode.Read);
    zipArchive.ExtractToDirectory(tempClientFolder, true);
}