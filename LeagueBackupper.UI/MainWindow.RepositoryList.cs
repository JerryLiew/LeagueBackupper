using System.Text.Json;
using LeagueBackupper.Core;

namespace LeagueBackupper.UI;

public partial class MainWindow
{
    private sealed record RepositoryEntry(string Path, string Summary);
    private CancellationTokenSource? _listing;

    // Only inspect folders while the manager is visible. A disconnected drive must not block startup.
    private async void RefreshRepositoryList()
    {
        _listing?.Cancel();
        if (!Manager.IsVisible) return;
        using var listing = _listing = new CancellationTokenSource();
        var paths = _settings.Repositories.ToArray();
        void Bind(RepositoryEntry[] entries)
        {
            _binding = true;
            try
            {
                Repositories.ItemsSource = entries;
                Repositories.SelectedIndex = Array.IndexOf(paths, _settings.Current);
            }
            finally { _binding = false; }
        }
        Bind(paths.Select(path => new RepositoryEntry(path, "…")).ToArray());
        try
        {
            var entries = await Task.Run(() => paths.Select(path => Describe(path, listing.Token)).ToArray());
            if (!listing.IsCancellationRequested) Bind(entries);
        }
        catch (OperationCanceledException) when (listing.IsCancellationRequested) { }
        finally { if (_listing == listing) _listing = null; }
    }

    private RepositoryEntry Describe(string path, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var root = new DirectoryInfo(path);
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            int count = 0;
            var manifest = Path.Combine(path, "info.json");
            if (File.Exists(manifest))
            {
                using var stream = File.OpenRead(manifest);
                count = JsonSerializer.Deserialize<RepoInfo>(stream)?.PatchVersions?.Count ?? 0;
            }
            else if (root.EnumerateFileSystemInfos().Any()) return new(path, T("非仓库", "Not a repository"));
            long size = 0;
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = true, IgnoreInaccessible = false };
            foreach (var file in root.EnumerateFiles("*", options))
            {
                token.ThrowIfCancellationRequested();
                size = checked(size + file.Length);
            }
            return new(path, $"{count} {T("个版本", "versions")}   ·   {Size(size)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or OverflowException)
        {
            return new(path, T("不可用", "Unavailable"));
        }
    }
}