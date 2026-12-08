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

[Verb("backup", HelpText = "back up a league client patch.")]
public partial class BackupOptions : BaseOptions
{
    [Option('g', "game-folder", Required = false,
        HelpText = "The game folder which contains game client you want to backup.")]
    public required string GameFolder { get; set; }

    // [Option("patch-folder", Required = false, HelpText = "The folder for storing patch.")]
    // public required string PatchFolder { get; set; }

    [Option('z', "zip-file", Required = false,
        HelpText = "The zip file which contains game client you want to backup.")]
    public string? ZipFile { get; set; }

    [Option("temp-folder", Required = false, HelpText = "The zip file which contains game client you want to backup.")]

    public string? TempFolder { get; set; }

    [Option('r', "repo-folder", Required = true, HelpText = "The folder for storing all backup data.")]
    public required string RepoFolder { get; set; }
}

[Verb("extract", HelpText = "extract a league client patch.")]
public class ExtractOptions : BaseOptions
{
    [Option("experimental-pack", HelpText = "Explicitly enable experimental, read-only Pack storage. Disabled by default; ordinary extraction uses ZIP.")]
    public bool ExperimentalPack { get; set; }

    [Option("pack-gap-kib", Default = 256, HelpText = "Pack merge gap limit in KiB (0-4096); experimental tuning, ZIP unaffected.")]
    public int PackGapKiB { get; set; }

    [Option("cache-gib", Default = 4, HelpText = "Batch payload cache budget in GiB (e.g. 2, 4, 8). 0 disables batch prefetch. Process memory includes additional metadata.")]
    public int CacheGiB { get; set; }

    [Option("no-read-cache", HelpText = "Disable the bounded ZIP read window cache for comparison.")]
    public bool NoReadCache { get; set; }

    [Option('v', "patch-version", Required = true, HelpText = "Give a patch version to extract.")]
    public required string PatchVersion { get; set; }

    // [Option("patch-folder", Required = false, HelpText = "The folder for storage patch.")]
    // public required string PatchFolder { get; set; }

    [Option('r', "repo-folder", Required = true, HelpText = "Repository root directory.")]
    public required string RepoFolder { get; set; }

    [Option('o', "output-folder", Required = false, HelpText = "The folder for extract to.")]
    public required string OutputFolder { get; set; }

    // [Option( "multidb-file", Required = false, HelpText = "The multi-data block files description file. ")]
    // public required string MultiDbFile { get; set; }

    [Option("validate-only", HelpText = "Indicate that current extraction operation is for validating patch.")]
    public bool ValidateOnly { get; set; } = false;

    // [Option('z', longName: "zip-file", Required = false,
    //     HelpText = "Specify the zip file/folder to provide data block read stream.")]
    // public required IEnumerable<string> DataBlockZipFiles { get; set; }
}

[Verb("migrate-pack", HelpText = "Copy a ZIP repository to a NEW verified Pack repository. Never modifies the source.")]
public class MigratePackOptions : BaseOptions
{
    [Option("source", Required = true)]
    public required string Source { get; set; }
    [Option("destination", Required = true, HelpText = "New non-existing directory, separate from source.")]
    public required string Destination { get; set; }
}

[Verb("benchmark-pack", HelpText = "Read-only, hash-verified representative ZIP/Pack policy comparison (two reverse-order rounds).")]
public class BenchmarkPackOptions
{
    [Option("zip-repo", Required = true)] public required string ZipRepository { get; set; }
    [Option("pack-repo", Required = true)] public required string PackRepository { get; set; }
    [Option("version", Required = true)] public required string Version { get; set; }
    [Option("reports", Required = true)] public required string Reports { get; set; }
}

[Verb("analyze-layout", HelpText = "Read-only ZIP repository layout and restore-batch simulation; writes plans outside source.")]
public class AnalyzeLayoutOptions
{
    [Option("repository", Required = true)] public required string Repository { get; set; }
    [Option("reports", Required = true)] public required string Reports { get; set; }
}

[Verb("materialize-layout", HelpText = "Create a NEW verified reordered Pack repository from a ZIP source and layout plan; source is read-only.")]
public class MaterializeLayoutOptions : BaseOptions
{
    [Option("source", Required = true)] public required string Source { get; set; }
    [Option("plan", Required = true)] public required string Plan { get; set; }
    [Option("destination", Required = true)] public required string Destination { get; set; }
}

[Verb("optimize-repository", HelpText = "Automatic copy-only ZIP repository optimization: analyze, select, materialize, verify ALL versions, publish NEW Pack repository.")]
public class OptimizeRepositoryOptions
{
    [Option("source", Required = true)] public required string Source { get; set; }
    [Option("destination", Required = true)] public required string Destination { get; set; }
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