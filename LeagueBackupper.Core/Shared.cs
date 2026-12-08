using System.Text.Json;

namespace LeagueBackupper.Core;

public static class Shared
{
    public static RepoInfo RepoInfo;
    private static string _repoFolder;

    public static string RepoInfoFileName => Path.Join(_repoFolder, "info.json");

    public static void EnsureSupportedVersion(string repoPath)
    {
        string path = Path.Join(repoPath, "info.json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("info.json does not exist.", path);
        }

        RepoInfo? info;
        try
        {
            info = JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(path));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Invalid info.json.", exception);
        }

        if (info == null || !System.Version.TryParse(info.Version, out var version))
        {
            throw new InvalidDataException("info.json has an invalid repository version.");
        }

        if (version.Major != 2)
        {
            throw new InvalidDataException(
                $"Unsupported repository format version '{info.Version}'. " +
                "LeagueBackupper 2.0 requires a version 2 repository; 1.x repositories are not supported.");
        }
    }

    public static void LoadRepoInfo(string repoPath)
    {
        _repoFolder = repoPath;
        EnsureSupportedVersion(repoPath);
        if (!File.Exists(RepoInfoFileName))
        {
            throw new FileNotFoundException("InfoFilename: The given file doest not exist.");
        }

        string readAllText = File.ReadAllText(RepoInfoFileName);
        RepoInfo? repoInfo = JsonSerializer.Deserialize<RepoInfo>(readAllText);
        RepoInfo = repoInfo!;
        if (RepoInfo.PatchVersions == null)
        {
            RepoInfo.PatchVersions = new List<string>();
        }
        if (RepoInfo.PatchDependencies == null)
        {
            RepoInfo.PatchDependencies = new Dictionary<string, List<string>>();
        }
    }

    public static void SaveRepoInfo()
    {
        string serialize = JsonSerializer.Serialize(RepoInfo,new JsonSerializerOptions()
        {
            WriteIndented = true
        });
        File.WriteAllText(RepoInfoFileName, serialize);
    }
}