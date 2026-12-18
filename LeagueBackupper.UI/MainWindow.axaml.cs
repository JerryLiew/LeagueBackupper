using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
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
    private string _operation = "";
    private static readonly string[] Titles = ["仓库概览", "备份客户端", "还原与校验", "仓库维护", "关于与许可", "Rust 调试"];
    private static readonly string[] Tools = ["一键优化", "分析布局", "按计划重排", "1.x 转换为 2.0", "1.x 转换并优化", "2.x ZIP 迁移到 Pack"];

    public MainWindow()
    {
        InitializeComponent();
        _actions = new RepositoryActions(Log);
        LeagueBackupper.Core.Core.SetLogger(Log, s => Log("警告 · " + s), s => Log("错误 · " + s));
        var assembly = typeof(App).Assembly;
        Product.Text = $"Windows  ·  {assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}" +
            $"\n{assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright}    /    作者 JerryLiew";
        Extension.IsVisible = PaidExtension.Included;
        ExtensionInfo.Text = (Extension.IsVisible ? "此构建包含闭源原生模块。" : "标准版未包含闭源模块。") +
            "仅在明确请求并同意协议后加载。免费备份、还原和维护不依赖此模块。";
        Nav.SelectionChanged += (_, _) => Navigate();
        if (PaidExtension.DebugEnabled) InitializeRust();
        else
        {
            Nav.Items.Remove(RustNav);
            Body.Children.Remove(RustPage);
        }
        Nav.SelectedIndex = PaidExtension.DebugEnabled ? 5 : 0;
        Tool.ItemsSource = Tools;
        Tool.SelectionChanged += (_, _) =>
        {
            var action = (Maintenance)Tool.SelectedIndex;
            PlanFile.IsVisible = action == Maintenance.Materialize;
            ToolNote.Text = action switch
            {
                Maintenance.Analyze => "只读模拟布局，结果写入新的报告目录。",
                Maintenance.Materialize => "按选定的布局计划创建新仓库。请使用与源仓库匹配的计划。",
                Maintenance.Convert or Maintenance.ConvertOptimized => "直接填写 1.x ZIP 源路径，无需读取仓库。转换后校验全部版本，保留原仓库。",
                Maintenance.Migrate => "只更换 2.x 仓库的容器，不升级 1.x 元数据。",
                _ => "分析、选择布局、重排、验证并发布到新目录。请为新仓库和工作区预留空间。"
            };
        };
        Tool.SelectedIndex = 0;
        Repo.TextChanged += (_, _) => ClearOverview();
        History.SelectionChanged += (_, _) => GoRestore.IsEnabled = History.SelectedIndex >= 0;
        ClearOverview();
        _timer.Tick += (_, _) => { Status.Text = $"{_operation}  ·  {_elapsed.Elapsed:hh\\:mm\\:ss}  ·  请勿关闭程序"; Flush(); };
        Closing += (_, e) => { if (_running) e.Cancel = true; };
    }

    private void Navigate()
    {
        int page = Nav.SelectedIndex;
        if (page < 0) return;
        Heading.Text = Titles[page];
        Location.IsVisible = page == 5 ? UsesRepository : page != 4 || PaidExtension.Included;
        RepoLabel.Text = page == 1 ? "备份仓库 · 新建或追加" : page == 3 ? "只读源仓库" : "仓库目录";
        Read.IsVisible = page is 0 or 2;
        Control[] pages = [Overview, BackupPage, RestorePage, ToolsPage, About, RustPage];
        for (int i = 0; i < pages.Length; i++) pages[i].IsVisible = page == i;
        Scroll.Offset = default;
    }

    private void ClearOverview()
    {
        Count.Text = Original.Text = Stored.Text = Saving.Text = "—";
        Summary.Text = "选择目录并读取仓库，或从新建备份开始。读取只查看版本元数据。";
        History.ItemsSource = Versions.ItemsSource = null;
        History.IsVisible = GoRestore.IsVisible = false;
        Restore.IsEnabled = Validate.IsEnabled = false;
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

    private void ShowInfo(RepoInfo info, RepositoryStorageStatistics? scan)
    {
        var stats = scan ?? info.StorageStatistics;
        var versions = info.PatchVersions!.AsEnumerable().Reverse().ToArray();
        Count.Text = versions.Length.ToString();
        Original.Text = Size(stats?.OriginalBytes);
        Stored.Text = Size(stats?.PackFileBytes);
        Saving.Text = stats?.SpaceSavingRatio?.ToString("P1") ?? "—";
        Summary.Text = $"格式 {info.Version}  ·  按导入时间倒序  ·  " + (scan != null ? "只读扫描结果" :
            stats == null ? "暂无统计，可重新统计" : "缓存统计，可能过期");
        Versions.ItemsSource = versions;
        History.ItemsSource = versions.Select(v =>
        {
            var s = stats?.Versions.GetValueOrDefault(v);
            var deps = info.PatchDependencies?.GetValueOrDefault(v);
            return $"{v}     原始 {Size(s?.OriginalBytes)}     新增 {Size(s?.NewPayloadBytes)}     依赖 {deps?.Count.ToString() ?? "—"} 版";
        }).ToArray();
        History.IsVisible = GoRestore.IsVisible = Restore.IsEnabled = Validate.IsEnabled = versions.Length > 0;
        History.SelectedIndex = Versions.SelectedIndex = versions.Length > 0 ? 0 : -1;
    }

    private void GoBackup(object? sender, RoutedEventArgs e) => Nav.SelectedIndex = 1;
    private void SelectVersion(object? sender, RoutedEventArgs e)
    {
        Versions.SelectedIndex = History.SelectedIndex;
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
                default: Repo.Text = path; break;
            }
        }
        catch (Exception error) { Log(error.Message); Flush(); }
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

    private Task<bool> Confirm(string message, bool paid = false)
    {
        var dialog = new Window { Title = _operation, Width = 560, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var accept = new Button { Content = paid ? "同意协议并仅运行本次" : "确认执行", Classes = { "primary" } };
        var cancel = new Button { Content = "取消", IsCancel = true };
        accept.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 18, Children =
        {
            new TextBlock { Text = _operation, Classes = { "title" } },
            new ScrollViewer { MaxHeight = 320, Content = new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap } },
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { cancel, accept } }
        }};
        return dialog.ShowDialog<bool>(this);
    }

    private async void Execute(object? sender, RoutedEventArgs e)
    {
        if (_running || sender is not Button button) return;
        _running = Busy.IsVisible = Busy.IsIndeterminate = true;
        Nav.IsEnabled = Body.IsEnabled = false;
        _operation = button == Maintain ? Tools[Tool.SelectedIndex] : button.Content!.ToString()!;
        _elapsed.Restart();
        _timer.Start();
        Log(_operation);
        try
        {
            string repo = button == RustRun ? "" : Absolute(Repo.Text);
            if (button == RustRun) await RunRust();
            else if (button == Read || button == Stats || button == Backup)
            {
                if (button == Backup)
                {
                    string game = Absolute(Game.Text);
                    if (!await Confirm($"客户端：{game}\n\n将创建或追加到：{repo}\n\n请确认仓库路径并保留独立备份。")) throw new OperationCanceledException();
                    ClearOverview();
                    await Task.Run(() => RepositoryActions.Backup(game, repo));
                    Log("备份管线已完成，正在刷新仓库。");
                }
                else ClearOverview();
                var info = await Task.Run(() => Open(repo));
                var stats = button == Stats ? await Task.Run(() => RepositoryStorageAnalyzer.Analyze(repo)) : null;
                ShowInfo(info, stats);
                if (button == Backup) Nav.SelectedIndex = 0;
            }
            else if (button == Verify)
            {
                bool payload = Payload.IsChecked == true;
                await Task.Run(() => _actions.Verify(repo, payload));
            }
            else if (button == Maintain)
            {
                var action = (Maintenance)Tool.SelectedIndex;
                string target = Absolute(Target.Text);
                string? plan = PlanFile.Text;
                if (!await Confirm($"只读源：{repo}\n\n新目标：{target}\n\n可能创建同级工作目录。")) throw new OperationCanceledException();
                await Task.Run(() => _actions.Maintain(action, repo, target, plan));
            }
            else if (button == Extension)
                Log(await PaidExtension.RequestAsync(repo, terms => Confirm($"闭源原生代码具有当前进程权限，并可请求仓库统计和版本号：{repo}\n\n{terms}", true)));
            else if (button == Restore || button == Validate)
            {
                string version = Versions.SelectedItem as string ?? throw new InvalidOperationException("请先读取仓库并选择版本。");
                if (Cache.Value is not decimal n || n != decimal.Truncate(n) || n < 0 || n > 64) throw new ArgumentException("缓存请输入 0 到 64 的整数。");
                string? output = button == Restore ? Absolute(Output.Text) : null;
                if (output != null && !await Confirm($"版本：{version}\n仓库：{repo}\n\n新目录：{output}")) throw new OperationCanceledException();
                await Task.Run(() => Extract(repo, version, (int)n, output));
            }
            Status.Text = button == RustRun ? "调试完成 · 结果区耗时不含协议确认" : $"{_operation}完成  ·  {_elapsed.Elapsed.TotalSeconds:N1} 秒";
        }
        catch (OperationCanceledException) { Status.Text = "已取消"; }
        catch (Exception error) { Status.Text = _operation + "失败"; Log(error.GetBaseException().Message); }
        finally
        {
            _timer.Stop();
            Log(Status.Text!);
            Flush();
            Nav.IsEnabled = Body.IsEnabled = true;
            _running = Busy.IsVisible = Busy.IsIndeterminate = false;
        }
    }
}