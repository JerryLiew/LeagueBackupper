using CommandLine;

namespace LeagueBackupper.CommandLine.Command;

public abstract class BaseOptions
{
    [Option("no-stats", HelpText = "Disable performance statistics for a baseline run.")]
    public bool NoStats { get; set; }

    [Option("stats-file", HelpText = "Write detailed performance statistics to this JSON file (default: logs/stats_<operation>_<timestamp>_<pid>.json).")]
    public string? StatsFile { get; set; }

    // [Option('c', Required = false, HelpText = "Specify a cfg file.")]
    // public string? ConfigFile { get; set; }
}

[Verb("backup", HelpText = "Back up a League of Legends client to a new or existing repository.")]
public partial class BackupOptions : BaseOptions
{
    [Option('g', "game-folder", Required = false,
        HelpText = "Required: Game directory containing League of Legends.exe.")]
    public required string GameFolder { get; set; }

    // [Option("patch-folder", Required = false, HelpText = "The folder for storing patch.")]
    // public required string PatchFolder { get; set; }

    [Option('z', "zip-file", Required = false,
        HelpText = "Legacy option; not used by the current backup pipeline. Use --game-folder.")]
    public string? ZipFile { get; set; }

    [Option("temp-folder", Required = false, HelpText = "Legacy option; not used by the current backup pipeline. Use --game-folder.")]

    public string? TempFolder { get; set; }

    [Option('r', "repo-folder", Required = true, HelpText = "Destination repository directory.")]
    public required string RepoFolder { get; set; }
}

[Verb("extract", HelpText = "Restore a client version or validate it without writing files.")]
public class ExtractOptions : BaseOptions
{
    [Option("pack-gap-kib", Default = 256, HelpText = "Pack merge gap limit in KiB (0-4096).")]
    public int PackGapKiB { get; set; }

    [Option("cache-gib", Default = 4, HelpText = "Batch payload cache budget in GiB (e.g. 2, 4, 8). 0 disables batch prefetch. Process memory includes additional metadata.")]
    public int CacheGiB { get; set; }

    [Option('v', "patch-version", Required = true, HelpText = "Exact client version registered in the repository.")]
    public required string PatchVersion { get; set; }

    // [Option("patch-folder", Required = false, HelpText = "The folder for storage patch.")]
    // public required string PatchFolder { get; set; }

    [Option('r', "repo-folder", Required = true, HelpText = "Repository root directory.")]
    public required string RepoFolder { get; set; }

    [Option('o', "output-folder", Required = false, HelpText = "Destination directory. Required unless --validate-only is set.")]
    public required string OutputFolder { get; set; }

    // [Option( "multidb-file", Required = false, HelpText = "The multi-data block files description file. ")]
    // public required string MultiDbFile { get; set; }

    [Option("validate-only", HelpText = "Reconstruct and check all files without writing them to disk.")]
    public bool ValidateOnly { get; set; } = false;

    // [Option('z', longName: "zip-file", Required = false,
    //     HelpText = "Specify the zip file/folder to provide data block read stream.")]
    // public required IEnumerable<string> DataBlockZipFiles { get; set; }
}

[Verb("convert-repository", HelpText = "Convert a read-only 1.x ZIP repository to a NEW fully verified 2.0 Pack repository; optionally reorder during conversion.")]
public class ConvertRepositoryOptions
{
    [Option("source", Required = true, HelpText = "Existing 1.x ZIP repository. Never modified.")]
    public required string Source { get; set; }
    [Option("destination", Required = true, HelpText = "New, previously unused 2.0 Pack repository, separate from source.")]
    public required string Destination { get; set; }
    [Option("optimize", HelpText = "Analyze and reorder directly from ZIP into Pack (additional analysis, no intermediate Pack copy).")]
    public bool Optimize { get; set; }
    [Option("workspace", HelpText = "New report/work directory; default: <destination>.conversion. No automatic resume.")]
    public string? Workspace { get; set; }
    [Option("cache-gib", Default = 4, HelpText = "Payload budget 1-64 GiB for materialization and full-version validation; not total process memory.")]
    public int CacheGiB { get; set; }
    [Option("no-stats", HelpText = "Disable optional per-version statistics, not integrity validation or conversion reports.")]
    public bool NoStats { get; set; }
}

[Verb("migrate-pack", HelpText = "Copy a ZIP repository to a NEW verified Pack repository. Never modifies the source.")]
public class MigratePackOptions : BaseOptions
{
    [Option("source", Required = true, HelpText = "Source repository directory (read-only).")]
    public required string Source { get; set; }
    [Option("destination", Required = true, HelpText = "New, previously unused directory, separate from source.")]
    public required string Destination { get; set; }
}

[Verb("benchmark-pack", HelpText = "Read-only, hash-verified representative ZIP/Pack policy comparison (two reverse-order rounds).")]
public class BenchmarkPackOptions
{
    [Option("zip-repo", Required = true, HelpText = "Source ZIP repository directory.")] public required string ZipRepository { get; set; }
    [Option("pack-repo", Required = true, HelpText = "Pack repository to compare.")] public required string PackRepository { get; set; }
    [Option("version", Required = true, HelpText = "Client version present in both repositories.")] public required string Version { get; set; }
    [Option("reports", Required = true, HelpText = "New report directory outside the source repositories.")] public required string Reports { get; set; }
}

[Verb("analyze-layout", HelpText = "Read-only Pack/legacy ZIP layout and restore-batch simulation; writes plans outside source.")]
public class AnalyzeLayoutOptions
{
    [Option("repository", Required = true, HelpText = "Repository root directory.")] public required string Repository { get; set; }
    [Option("reports", Required = true, HelpText = "New report directory outside the source repositories.")] public required string Reports { get; set; }
}

[Verb("materialize-layout", HelpText = "Create a NEW verified reordered Pack repository from a Pack/legacy ZIP source and layout plan; source is read-only.")]
public class MaterializeLayoutOptions : BaseOptions
{
    [Option("source", Required = true, HelpText = "Source repository directory (read-only).")] public required string Source { get; set; }
    [Option("plan", Required = true, HelpText = "Path to a layout plan generated by analyze-layout.")] public required string Plan { get; set; }
    [Option("destination", Required = true, HelpText = "New destination directory outside the source.")] public required string Destination { get; set; }
}

[Verb("optimize-repository", HelpText = "Copy-only Pack/legacy ZIP optimization: analyze, select, materialize, verify ALL versions, publish NEW Pack repository.")]
public class OptimizeRepositoryOptions
{
    [Option("source", Required = true, HelpText = "Source repository directory (read-only).")] public required string Source { get; set; }
    [Option("destination", Required = true, HelpText = "New destination directory outside the source.")] public required string Destination { get; set; }
    [Option("workspace", HelpText = "New durable workspace on destination volume; default: <destination>.optimization.")]
    public string? Workspace { get; set; }
    [Option("config", HelpText = "JSON optimization settings; on resume omit to use saved settings.")]
    public string? Config { get; set; }
    [Option("selector", HelpText = "Selection strategy: balanced or minimum-ranges; configurable/injectable in Core.")]
    public string? Selector { get; set; }
    [Option("stop-after", Default = "publish", HelpText = "Pause after analyze/select/materialize/verify, or publish (default).")]
    public required string StopAfter { get; set; }
    [Option("resume", HelpText = "Continue an existing workspace at a completed stage boundary.")]
    public bool Resume { get; set; }
    [Option("candidate", HelpText = "Explicitly select a generated candidate (bypasses automatic scoring).")]
    public string? Candidate { get; set; }
    [Option("decision-file", HelpText = "External/manual/AI JSON decision naming Candidate and PlanSha256; cannot modify already committed selection.")]
    public string? DecisionFile { get; set; }
    [Option("no-stats", HelpText = "Disable optional performance reports; workflow state, decisions and validation results remain.")]
    public bool NoStats { get; set; }
}

[Verb("verify-pack", HelpText = "Verify one Pack file or all Pack files in a directory: structure and index by default.")]
public class VerifyPackOptions
{
    [Option('p', "path", Required = true, HelpText = "A .lbp file or a directory containing Pack files.")]
    public required string Path { get; set; }

    [Option("recursive", HelpText = "Include nested directories when Path is a directory.")]
    public bool Recursive { get; set; }

    [Option("verify-payload", HelpText = "Also recompute MD5 for every chunk. Much slower.")]
    public bool VerifyPayload { get; set; }
}

[Verb("repository-stats", HelpText = "Read-only Pack storage/deduplication statistics, including per-version new/reused bytes; does not verify payloads.")]
public class RepositoryStatsOptions
{
    [Option('r', "repository", Required = true, HelpText = "Repository root directory.")] public required string Repository { get; set; }
    [Option("output", HelpText = "NEW JSON report outside repository. Never modifies info.json or overwrites a report.")]
    public string? Output { get; set; }
}

[Verb("verify-repository", HelpText = "Verify repository integrity; currently runs all Pack checks and supports additional checks.")]
public class VerifyRepositoryOptions
{
    [Option('r', "repository", Required = true, HelpText = "Repository root directory.")]
    public required string Repository { get; set; }

    [Option("verify-payload", HelpText = "Also recompute MD5 for every Pack chunk. Much slower.")]
    public bool VerifyPayload { get; set; }
}

public class UpdateCheckOption
{
    [Option('r', Required = true, HelpText = "repo-folder for storing all backup data.")]
    public required string RepoFolder { get; set; }
}

public class RepoUpdateOption
{
    [Option('r', Required = true, HelpText = "repo-folder for storing all backup data.")]
    public required string RepoFolder { get; set; }

    [Option('v', HelpText = "The destination version which you want to update to.")]
    public required string DstVersion { get; set; }
}