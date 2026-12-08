namespace LeagueBackupper.Core;

public class RepoInfo
{
    public const string CurrentFormatVersion = "2.0.0.0";

    public string Version { get; set; }

    public List<string>? PatchVersions { get; set; }

    public Dictionary<string, List<string>>? PatchDependencies { get; set; }
}