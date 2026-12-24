using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LeagueBackupper.Core;
using LeagueBackupper.Core.Pack;
using static LeagueBackupper.UI.RepositoryActions;

namespace LeagueBackupper.UI;

public partial class MainWindow : Window
{
    private readonly Queue<string> _lines = new();
    private readonly Stopwatch _elapsed = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly RepositoryActions _actions;
    private bool _running;
    private bool _checkingRepository;
    private string _operation = "";
    private readonly Dictionary<object, (Control Page, string Key)> _pages = new();

    public MainWindow() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LeagueBackupper", "settings.xml")) { }

    internal MainWindow(string configFile) : this(configFile, UpdateChecker.Default) { }

    internal MainWindow(string configFile, UpdateChecker updates)
    {
        _defaultConfig = _configFile = configFile;
        InitializeComponent();
        _actions = new RepositoryActions(Log);
        LeagueBackupper.Core.Core.SetLogger(Log, s => Log(T("警告 · ", "Warning · ") + s), s => Log(T("错误 · ", "Error · ") + s));
        var assembly = typeof(App).Assembly;
        Product.Text = $"Windows  ·  {ProductVersion}" +
            $"\n{assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright}    /    JerryLiew";
        _pages.Add(Nav.Items[0]!, (Overview, "LHistory"));
        _pages.Add(Nav.Items[1]!, (BackupPage, "LBackup"));
        _pages.Add(Nav.Items[2]!, (RestorePage, "LRestore"));
        _pages.Add(Nav.Items[3]!, (OptimizePage, "LOptimize"));
        _pages.Add(Nav.Items[4]!, (About, "LAbout"));
        _pages.Add(ManageNav, (Manager, "LManage"));
        _pages.Add(SettingsNav, (SettingsPage, "LSettings"));
        _pages.Add(ExpertNav, (ToolsPage, "LExpert"));
        _pages.Add(RustNav, (RustPage, "LRust"));
        _updates = updates;
        InitializeSettings();
        InitializeUpdates();
        if (PaidExtension.DebugEnabled) InitializeRust();
        else { Nav.Items.Remove(RustNav); Body.Children.Remove(RustPage); }
        Nav.SelectionChanged += (_, _) => Navigate();
        Tool.SelectionChanged += (_, _) => { if (!_binding) { Target.Text = PlanFile.Text = ""; UpdateTool(); } };
        Translate();
        Nav.SelectedItem = PaidExtension.DebugEnabled ? RustNav : _settings.Current.Length == 0 ? ManageNav : Nav.Items[0];
        _timer.Tick += (_, _) => UpdateProgress();
        Closing += (_, e) => { if (_running) e.Cancel = true; };
    }

    private void Navigate()
    {
        if (Nav.SelectedItem == null || !_pages.TryGetValue(Nav.SelectedItem, out var selected)) return;
        Heading.Text = Resources[selected.Key] as string;
        foreach (var item in _pages.Values) item.Page.IsVisible = item.Page == selected.Page;
        if (selected.Page == Manager) RefreshRepositoryList();
        else _listing?.Cancel();
        Scroll.Offset = default;
    }

    private static string Size(long? bytes)
    {
        if (bytes == null) return "—";
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double n = bytes.Value;
        int i = 0;
        while (n >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
        return $"{n:0.#} {units[i]}";
    }

    private void GoBackup(object? sender, RoutedEventArgs e) => Nav.SelectedIndex = 1;
    private void SelectVersion(object? sender, RoutedEventArgs e)
    {
        if (_running || sender is not Control { DataContext: VersionRow row }) return;
        History.SelectedItem = row;
        Versions.SelectedItem = row.Id;
        Output.Text = "";
        Nav.SelectedIndex = 2;
    }

    private async void Browse(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folder = (await StorageProvider.OpenFolderPickerAsync(new() { AllowMultiple = false })).FirstOrDefault();
            if (folder?.TryGetLocalPath() is not { } path) return;
            switch (((Button)sender!).Tag)
            {
                case "game": Game.Text = path; break;
                case "output": Output.Text = Path.Combine(path, "Restored-" + Versions.SelectedItem); break;
                case "target": Target.Text = Path.Combine(path, Tool.SelectedIndex == 1 ? "LayoutReports" : "NewRepository"); break;
                case "optimize": Optimized.Text = Path.Combine(path, "OptimizedRepository"); break;
                default:
                    path = Absolute(path);
                    if (!_settings.Repositories.Contains(path, StringComparer.OrdinalIgnoreCase)) _settings.Repositories.Add(path);
                    _settings.Current = _settings.Repositories.First(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
                    Execute(Reload, e);
                    break;
            }
        }
        catch (Exception error) { Status.Text = error.Message; Log(error.Message); Flush(); }
    }

    private void Log(string text)
    {
        lock (_lines)
        {
            if (_lines.Count == 120) _lines.Dequeue();
            _lines.Enqueue($"{DateTime.Now:HH:mm:ss}  {text[..Math.Min(1024, text.Length)]}");
        }
    }

    private void Flush()
    {
        string text;
        lock (_lines) text = string.Join(Environment.NewLine, _lines);
        if (LogView.Text == text) return;
        LogView.Text = text;
        LogView.CaretIndex = text.Length;
    }

    private async Task<bool> Confirm(string message, bool paid = false)
    {
        bool accepted = await new ConfirmationDialog(_operation, message,
            paid ? T("同意协议并仅运行本次", "Agree and run once") : T("确认执行", "Confirm"), T("取消", "Cancel"))
            .ShowDialog<bool>(this);
        // Settings confirmations are not timed tasks.
        if (accepted && _running) StartOperation();
        return accepted;
    }

    private void StartOperation()
    {
        _elapsed.Restart();
        Busy.IsVisible = Busy.IsIndeterminate = true;
        Log(_operation);
        UpdateProgress();
        _timer.Start();
    }

    private async void Execute(object? sender, RoutedEventArgs e)
    {
        if (_running || sender is not Button button) return;
        _running = true;
        Nav.IsEnabled = Body.IsEnabled = false;
        _operation = (button == Maintain ? Tool.SelectedItem : button.Content)?.ToString() ?? T("加载仓库", "Load repository");
        _elapsed.Reset();
        try
        {
            string repo = _settings.Current;
            if (button == RustRun) await RunRust();
            else if (button == Reload || button == RemoveRepo || button == Stats)
            {
                if (button == Reload) StartOperation();
                if (button == Stats && !await Confirm(T($"将扫描整个仓库的元数据，大型仓库可能需要较长时间。\n{repo}", $"Scanning all repository metadata can take a long time.\n{repo}"))) throw new OperationCanceledException();
                if (button == RemoveRepo)
                {
                    if (!await Confirm(T("仅从本机列表移除，不删除文件：", "Remove from this list only. Files will not be deleted: ") + repo)) throw new OperationCanceledException();
                    _settings.Repositories.Remove(repo);
                    _settings.Current = _settings.Repositories.FirstOrDefault() ?? "";
                }
                SaveSettings();
                await LoadCurrent(button == Stats);
            }
            else if (repo.Length == 0) throw new InvalidOperationException(T("请先选择仓库。", "Select a repository first."));
            else if (button == Backup)
            {
                string game = Absolute(Game.Text);
                if (!await Confirm(T($"客户端：{game}\n将创建或追加到：{repo}", $"Client: {game}\nCreate or append to: {repo}"))) throw new OperationCanceledException();
                SaveSettings();
                await Transfer(session => RepositoryActions.Backup(game, repo, session));
                Log(T("备份已完成，正在刷新。", "Backup completed. Refreshing."));
                await LoadCurrent();
                Nav.SelectedIndex = 0;
            }
            else if (button == Verify)
            {
                _checkingRepository = true;
                bool payload = Payload.IsChecked == true;
                string scope = T("检查范围是整个仓库，不是选中的单个版本。", "This checks the entire repository, not just the selected version.");
                string depth = payload ? T("将读取并校验全部备份数据，可能需要数小时。", "Reading all backup data may take hours.")
                    : T("将快速检查备份结构，不逐项读取文件内容。", "A quick check examines the backup structure, not every file's contents.");
                if (!await Confirm($"{scope}\n{depth}\n\n{repo}")) throw new OperationCanceledException();
                await Transfer(session => _actions.Verify(repo, payload, session));
            }
            else if (button == Maintain || button == Optimize)
            {
                if (button == Maintain && !_settings.Expert) throw new InvalidOperationException();
                var action = button == Optimize ? Maintenance.Optimize : (Maintenance)Tool.SelectedIndex;
                string target = Absolute(button == Optimize ? Optimized.Text : Target.Text);
                string? plan = PlanFile.Text;
                if (!await Confirm(T($"只读源：{repo}\n新目标：{target}\n可能耗时数小时，请为副本和临时文件留足空间。", $"Read-only source: {repo}\nNew destination: {target}\nAllow hours and sufficient space for the copy and temporary files."))) throw new OperationCanceledException();
                await Task.Run(() => _actions.Maintain(action, repo, target, plan));
            }
            else if (button == Restore || button == Validate)
            {
                string version = Versions.SelectedItem as string ?? throw new InvalidOperationException(T("请选择版本。", "Select a version."));
                int n = _settings.Expert ? _settings.CacheGiB : 4;
                string? output = button == Restore ? Absolute(Output.Text) : null;
                if (output != null && !await Confirm(T($"版本：{version}\n仓库：{repo}\n新目录：{output}", $"Version: {version}\nRepository: {repo}\nDestination: {output}"))) throw new OperationCanceledException();
                if (output == null && !await Confirm(T($"只检查版本 {version}，不写入文件。可能耗时较长。\n{repo}", $"Check version {version} without writing files. This may take a while.\n{repo}"))) throw new OperationCanceledException();
                await Transfer(session => Extract(repo, version, n, output, session));
            }
            Status.Text = T($"{_operation}完成 · {_elapsed.Elapsed.TotalSeconds:N1} 秒", $"{_operation} completed · {_elapsed.Elapsed.TotalSeconds:N1} s");
        }
        catch (OperationCanceledException) { Status.Text = T("已取消", "Cancelled"); }
        catch (Exception error)
        {
            Status.Text = _operation + T("失败，请查看详细日志。", " failed. See the log for details.");
            Details.IsChecked = true;
            if (error.InnerException is AggregateException) Log(error.Message);
            Log(error.GetBaseException().Message);
        }
        finally
        {
            Busy.IsIndeterminate = false;
            _timer.Stop();
            _checkingRepository = false;
            _elapsed.Stop();
            Log(Status.Text!);
            Flush();
            Nav.IsEnabled = Body.IsEnabled = true;
            _running = Busy.IsVisible = false;
        }
    }
}