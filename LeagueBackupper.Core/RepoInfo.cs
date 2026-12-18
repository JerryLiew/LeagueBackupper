namespace LeagueBackupper.Core;

public class RepoInfo
{
    public const string CurrentFormatVersion = "2.0.0.0";

    public string Version { get; set; }

    public List<string>? PatchVersions { get; set; }

    public Dictionary<string, List<string>>? PatchDependencies { get; set; }

    // Optional display metadata. Never used for ordering imports or resolving chunks.
    public Dictionary<string, DateTimeOffset>? BackupTimesUtc { get; set; }

    public Pack.RepositoryStorageStatistics? StorageStatistics { get; set; }
}