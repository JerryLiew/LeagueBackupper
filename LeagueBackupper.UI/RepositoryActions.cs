using System.Text.Json;
using LeagueBackupper.Core;
using LeagueBackupper.Core.Extract;
using LeagueBackupper.Core.Layout;
using LeagueBackupper.Core.Optimization;
using LeagueBackupper.Core.Pack;
using LeagueBackupper.Core.Pipeline;
using LeagueBackupper.Core.Verification;

namespace LeagueBackupper.UI;

internal enum Maintenance { Optimize, Analyze, Materialize, Convert, ConvertOptimized, Migrate }

internal sealed class RepositoryActions(Action<string> log) : IProgress<string>
{
    private static string Message(string zh, string en) => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? zh : en;

    public void Report(string value) => log(value);

    public static string Absolute(string? input)
    {
        string path = input?.Trim() ?? "";
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\"))
            throw new ArgumentException(Message("请选择文件夹或输入完整的 Windows 路径。", "Choose a folder or enter a full Windows path."));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetPathRoot(full) == full || full.Split('\\').Any(part => part.EndsWith(' ') || part.EndsWith('.')))
            throw new ArgumentException(Message("请指定非根目录，并避免以空格或句点结尾的目录名。", "Select a non-root folder. Do not end folder names with spaces or periods."));
        return full;
    }

    public static RepoInfo Open(string repository)
    {
        Shared.EnsureSupportedVersion(repository);
        using var stream = File.OpenRead(Path.Combine(repository, "info.json"));
        var info = JsonSerializer.Deserialize<RepoInfo>(stream);
        if (info?.PatchVersions == null) throw new InvalidDataException(Message("缺少版本导入顺序。", "Missing version import order."));
        foreach (var version in info.PatchVersions)
            if (string.IsNullOrWhiteSpace(version) || version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                version.EndsWith('.') || version.EndsWith(' ')) throw new InvalidDataException(Message("无效的版本标识。", "Invalid version identifier."));
        return info;
    }

    public static void Backup(string game, string repository)
    {
        PackRepositoryMigration.EnsureSeparatePaths(game, repository);
        if (!File.Exists(Path.Combine(game, "League of Legends.exe")))
            throw new FileNotFoundException(Message("请选择包含 League of Legends.exe 的 Game 目录。", "Select the Game folder containing League of Legends.exe."));
        if (Directory.Exists(repository) && Directory.EnumerateFileSystemEntries(repository).Any())
            Shared.EnsureSupportedVersion(repository);
        new DefaultPatchBackupPipelineBuilder(game, repository).Build().Backup();
    }

    private static void RequireNew(string source, string destination)
    {
        PackRepositoryMigration.EnsureSeparatePaths(source, destination);
        if (Path.Exists(destination)) throw new IOException(Message("为避免覆盖，请指定尚不存在的输出目录。", "Choose a new destination that does not yet exist."));
    }

    public static void Extract(string repository, string version, int cacheGiB, string? output)
    {
        if (!Open(repository).PatchVersions!.Contains(version)) throw new InvalidDataException(Message("版本未登记，请重新读取仓库。", "Version not found. Refresh the repository."));
        if (output != null) RequireNew(repository, output);
        var pipeline = new DefaultPatchExtractPipelineBuilder(repository, output ?? "", output == null,
            cacheGiB * 1024L * 1024 * 1024).Build();
        pipeline.Extract(version);
        if (output == null && !((ExtractedDataValidator)pipeline.ExtractedPatchDataProcessor).Identical)
            throw new InvalidDataException(Message("重建文件与原始清单不一致。", "Reconstructed files differ from the original manifest."));
    }

    public void Verify(string repository, bool payload)
    {
        Shared.EnsureSupportedVersion(repository);
        var verifier = new RepositoryVerifier([new PackRepositoryVerificationCheck(payload)]);
        var report = verifier.Verify(repository, this);
        foreach (var pair in report.Summary) log($"{pair.Key}: {pair.Value}");
        foreach (var issue in report.Issues) log($"{issue.Target}: {issue.Message}");
        if (!report.Success) throw new InvalidDataException(Message("仓库检查未通过。", "The repository check failed."));
    }

    public void Maintain(Maintenance action, string source, string target, string? plan)
    {
        RequireNew(source, target);
        if (action is Maintenance.Convert or Maintenance.ConvertOptimized)
        {
            RepositoryConverter.Convert(source, target, action == Maintenance.ConvertOptimized, progress: log);
            return;
        }
        Shared.EnsureSupportedVersion(source);
        switch (action)
        {
            case Maintenance.Optimize:
                var state = new RepositoryOptimizer().Run(source, target, target + ".optimization", null, new(), log);
                if (state.Status != "success") throw new IOException(state.Status);
                break;
            case Maintenance.Analyze: RepositoryLayoutAnalyzer.Run(source, target, log); break;
            case Maintenance.Materialize: RepositoryLayoutMaterializer.Run(source, Absolute(plan), target, log); break;
            case Maintenance.Migrate: PackRepositoryMigration.Migrate(source, target, log); break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
    }
}