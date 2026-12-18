using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LeagueBackupper.Core;
using LeagueBackupper.Core.Pack;

namespace LeagueBackupper.UI;

public partial class MainWindow
{
    private readonly string _configFile;
    private DesktopSettings _settings = new();
    private bool _configFailed, _binding, _loaded, _legacy, _empty, _scan;
    private VersionRow[] _rows = [];
    private string T(string zh, string en) => _settings.Language == "en-US" ? en : zh;

    private void InitializeSettings()
    {
        ConfigPath.Text = _configFile;
        try { _settings = DesktopSettings.Load(_configFile); }
        catch (Exception error)
        {
            _configFailed = true;
            Log(error.GetBaseException().Message);
        }
        Languages.SelectedIndex = _settings.Language == "en-US" ? 1 : 0;
        Expert.IsChecked = _settings.Expert;
        Cache.Value = _settings.CacheGiB;
        Game.Text = _settings.Game;
        Nav.Items.Remove(ExpertNav);
        if (_settings.Expert) Nav.Items.Add(ExpertNav);
        Languages.SelectionChanged += (_, _) =>
        {
            _settings.Language = Languages.SelectedIndex == 1 ? "en-US" : "zh-CN";
            Translate();
            SaveSettings();
        };
        Expert.IsCheckedChanged += async (_, _) =>
        {
            if (_binding) return;
            bool enable = Expert.IsChecked == true;
            _operation = T("专家模式", "Expert mode");
            if (enable && !await Confirm(T("高级操作可能长时间占用磁盘和内存。请保留独立备份，确认了解风险后继续。",
                "Advanced operations may use considerable disk space and memory for a long time. Keep an independent backup. Continue?")))
            {
                _binding = true;
                Expert.IsChecked = false;
                _binding = false;
                return;
            }
            _settings.Expert = enable;
            if (enable) Nav.Items.Add(ExpertNav); else Nav.Items.Remove(ExpertNav);
            SaveSettings();
        };
        Cache.ValueChanged += (_, _) =>
        {
            if (Cache.Value is decimal n && n == decimal.Truncate(n) && n is >= 0 and <= 64)
            {
                _settings.CacheGiB = (int)n;
                SaveSettings();
            }
        };
        SortBy.SelectionChanged += (_, _) =>
        {
            if (_binding || SortBy.SelectedIndex < 0) return;
            _settings.Sort = SortBy.SelectedIndex;
            SortRows();
            SaveSettings();
        };
        Repositories.SelectionChanged += (_, _) =>
        {
            if (!_binding && !_running && Repositories.SelectedItem is string selected)
            {
                _settings.Current = selected;
                Execute(Reload, new RoutedEventArgs());
            }
        };
        History.SelectionChanged += (_, _) =>
        {
            var row = History.SelectedItem as VersionRow;
            GoRestore.IsEnabled = SetRelease.IsEnabled = row != null;
            ReleaseInput.Text = row?.Release == null ? "" : row.ReleaseText;
        };
        SizeChanged += (_, _) => History.Height = Math.Max(340, Bounds.Height - 480);
        Opened += (_, _) =>
        {
            if (_settings.Current.Length > 0) Execute(Reload, new RoutedEventArgs());
            else ClearRepository();
            if (_configFailed) { Status.Text = T("配置损坏，已停用保存。请检查 settings.xml。", "Settings unreadable. Saving disabled. Check settings.xml."); Flush(); }
        };
        Closing += (_, _) => { if (!_running) SaveSettings(); };
    }

    private bool SaveSettings()
    {
        try
        {
            if (_configFailed) throw new InvalidDataException(_configFile);
            _settings.Game = Game.Text ?? "";
            _settings.Save(_configFile);
            return true;
        }
        catch (Exception error)
        {
            Status.Text = T("无法保存设置", "Could not save settings");
            Log(error.GetBaseException().Message);
            Flush();
            return false;
        }
    }

    private void SaveClicked(object? sender, RoutedEventArgs e)
    {
        if (SaveSettings()) Status.Text = T("设置已保存", "Settings saved");
    }

    private void OpenLink(object? sender, RoutedEventArgs e)
    {
        string url = ((Button)sender!).Tag as string == "github" ? "https://github.com/JerryLiew/LeagueBackupper" : "https://www.gnu.org/licenses/gpl-3.0.html";
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception error) { Status.Text = error.Message; Log(error.Message); Flush(); }
    }

    private void Manage(object? sender, RoutedEventArgs e) => Nav.SelectedItem = ManageNav;

    private void ClearRepository()
    {
        _loaded = _legacy = _empty = _scan = false;
        Output.Text = Target.Text = Optimized.Text = PlanFile.Text = ReleaseInput.Text = "";
        Payload.IsChecked = false;
        _rows = [];
        Count.Text = Original.Text = Stored.Text = Saving.Text = "—";
        Restore.IsEnabled = Validate.IsEnabled = false;
        _binding = true;
        Repositories.ItemsSource = _settings.Repositories.ToArray();
        Repositories.SelectedItem = _settings.Current.Length == 0 ? null : _settings.Current;
        _binding = false;
        Tool.SelectedIndex = 1;
        if (PaidExtension.DebugEnabled) ClearRust(null, new RoutedEventArgs());
        SortRows();
        UpdateState();
    }

    private void UpdateState()
    {
        bool selected = _settings.Current.Length != 0;
        CurrentPath.Text = selected ? _settings.Current : T("尚未选择仓库", "No repository selected");
        ToolTip.SetTip(CurrentPath, CurrentPath.Text);
        RemoveRepo.IsEnabled = Reload.IsEnabled = selected;
        Backup.IsEnabled = _loaded || _empty;
        Verify.IsEnabled = Stats.IsEnabled = Optimize.IsEnabled = _loaded;
        Maintain.IsEnabled = _settings.Expert && (_loaded || _legacy);
        RepoState.Text = Summary.Text = _legacy ? T("旧版仓库：请在专家工具中转换为新仓库。", "Legacy repository. Convert it in Expert tools.")
            : _empty ? T("这是空目录。首次备份时将创建仓库。", "Empty folder. The first backup will create the repository.")
            : _loaded ? (_scan ? T("已重新统计。", "Statistics refreshed.") : T("已加载。显示的是上次保存的统计，可重新统计。", "Loaded. Saved totals may be out of date. Refresh to recalculate."))
            : selected ? T("仓库不可用，请检查路径或刷新。", "Repository unavailable. Check the path or refresh.")
            : T("先到仓库管理中添加一个文件夹。", "Add a folder in Repositories first.");
    }

    private async Task LoadCurrent(bool rescan = false)
    {
        string repo = _settings.Current;
        ClearRepository();
        if (repo.Length == 0) return;
        var snapshot = await Task.Run<(bool Empty, bool Legacy, RepoInfo? Info, VersionRow[] Rows)>(() =>
        {
            if (!Directory.Exists(repo)) throw new DirectoryNotFoundException(repo);
            if (!Directory.EnumerateFileSystemEntries(repo).Any()) return (true, false, null, []);
            if (!PackRepositoryMigration.IsPack(repo))
            {
                using var file = File.OpenRead(Path.Combine(repo, "info.json"));
                var metadata = JsonSerializer.Deserialize<RepoInfo>(file);
                if (Version.TryParse(metadata?.Version, out var format) && format.Major == 1)
                    return (false, true, null, Array.Empty<VersionRow>());
            }
            var info = RepositoryActions.Open(repo);
            if (rescan) info.StorageStatistics = RepositoryStorageAnalyzer.Analyze(repo);
            var rows = info.PatchVersions!.Select((id, index) =>
            {
                var data = info.StorageStatistics?.Versions?.GetValueOrDefault(id);
                var time = VersionRow.Time(repo, info, id, out bool estimate);
                return new VersionRow(id, index, time, estimate, null, Size(data?.OriginalBytes), Size(data?.NewPayloadBytes),
                    info.PatchDependencies?.GetValueOrDefault(id)?.Count.ToString() ?? "—");
            }).ToArray();
            return (false, false, info, rows);
        });
        (_empty, _legacy, var info, _rows) = snapshot;
        if (_legacy) Tool.SelectedIndex = (int)Maintenance.Convert;
        if (info != null)
        {
            var stats = info.StorageStatistics;
            Count.Text = _rows.Length.ToString();
            Original.Text = Size(stats?.OriginalBytes);
            Stored.Text = Size(stats?.PackFileBytes);
            Saving.Text = stats?.SpaceSavingRatio?.ToString("P1") ?? "—";
            _loaded = true;
            _scan = rescan;
            Restore.IsEnabled = Validate.IsEnabled = _rows.Length > 0;
            SortRows();
        }
        UpdateState();
    }

    private void SortRows()
    {
        var selected = (History.SelectedItem as VersionRow)?.Id;
        var current = Versions.SelectedItem as string;
        var dates = _settings.Releases.ToLookup(r => r.Version);
        var rows = VersionRow.Sort(_rows.Select(r => r with
        {
            Release = DateOnly.TryParseExact(dates[r.Id].FirstOrDefault()?.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ? date : null
        }), _settings.Sort, _settings.Ascending);
        History.ItemsSource = rows;
        Versions.ItemsSource = rows.Select(r => r.Id).ToArray();
        int Index(string? version) => rows.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(rows, r => r.Id == version));
        History.SelectedIndex = Index(selected);
        Versions.SelectedIndex = Index(current);
        GoRestore.IsEnabled = SetRelease.IsEnabled = rows.Length > 0;
        Direction.Content = _settings.Ascending ? T("升序 ↑", "Ascending ↑") : T("降序 ↓", "Descending ↓");
    }

    private void ReverseSort(object? sender, RoutedEventArgs e)
    {
        _settings.Ascending = !_settings.Ascending;
        SortRows();
        SaveSettings();
    }

    private void SaveRelease(object? sender, RoutedEventArgs e)
    {
        if (History.SelectedItem is not VersionRow row) return;
        string text = ReleaseInput.Text?.Trim() ?? "";
        if (text.Length > 0 && !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            Status.Text = T("请输入有效日期，例如 2025-04-16。", "Enter a valid date, e.g. 2025-04-16.");
            return;
        }
        _settings.Releases.RemoveAll(r => r.Version == row.Id);
        if (text.Length > 0) _settings.Releases.Add(new() { Version = row.Id, Date = text });
        SortRows();
        SaveClicked(sender, e);
    }
}