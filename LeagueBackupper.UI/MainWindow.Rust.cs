using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Function = LeagueBackupper.UI.PaidExtension.Function;

namespace LeagueBackupper.UI;

public partial class MainWindow
{
    private static readonly string[] Symbols = ["me_saved_bytes_v1", "me_abi_version", "me_report_v1", "lb_run_v1"];
    private readonly List<(string Label, string Details, string Color)> _calls = [];
    private Function SelectedFunction => (Function)RustFunction.SelectedIndex;
    private bool UsesRepository => SelectedFunction is Function.Report or Function.Legacy && RustMock.IsChecked != true;

    private void InitializeRust()
    {
        RustNav.IsVisible = true;
        RustModule.Text = $"内嵌 DLL  ·  {RuntimeInformation.ProcessArchitecture}  ·  PID {Environment.ProcessId}";
        RustFunction.ItemsSource = Symbols;
        RustFunction.SelectionChanged += (_, _) =>
        {
            RustNumbers.IsVisible = SelectedFunction == Function.SavedBytes;
            RustHost.IsVisible = SelectedFunction is Function.Report or Function.Legacy;
            RustText.IsVisible = SelectedFunction == Function.Report;
            RustHint.Text = SelectedFunction switch
            {
                Function.SavedBytes => "计算节省字节数：original − stored。无需仓库，负数参数会触发 Rust 错误码 1。",
                Function.Abi => "查询接口版本，无需参数。当前宿主支持 ABI 1。",
                Function.Report => "测试中文报告与双向回调：统计 → 版本号 → UTF-8 报告。真实仓库会只读扫描元数据。",
                _ => "兼容入口：仅请求统计回调，不生成报告。"
            };
            if (Nav.SelectedIndex == 5) Location.IsVisible = UsesRepository;
        };
        RustMock.IsCheckedChanged += (_, _) => { if (Nav.SelectedIndex == 5) Location.IsVisible = UsesRepository; };
        RustFunction.SelectedIndex = 0;
        RustHistory.SelectionChanged += (_, _) => ShowRustCall();
        ShowRustCall();
    }

    private void RustPreset(object? sender, RoutedEventArgs e) =>
        (RustOriginal.Text, RustStored.Text) = ((Button)sender!).Tag switch
        {
            "zero" => ("0", "0"), "overhead" => ("128", "256"),
            "invalid" => ("-1", "1024"), _ => ("4096", "1024")
        };

    private async Task RunRust()
    {
        var function = SelectedFunction;
        string symbol = Symbols[(int)function];
        string input = function switch
        {
            Function.SavedBytes => $"original={RustOriginal.Text}, stored={RustStored.Text}",
            Function.Abi => "无参数",
            _ => (UsesRepository ? $"仓库：{Repo.Text}" : "模拟宿主") + (function == Function.Report ? $" · title={RustTitle.Text}" : "")
        };
        var clock = new Stopwatch();
        var trace = new StringBuilder();
        void Trace(string message)
        {
            if (trace.Length < 16384) trace.AppendLine($"+{clock.Elapsed.TotalMilliseconds:F2} ms  {message}");
        }
        string state = "成功", color = "#6DE5C6", output = "";
        try
        {
            long original = 0, stored = 0;
            if (function == Function.SavedBytes && (!long.TryParse(RustOriginal.Text, out original) || !long.TryParse(RustStored.Text, out stored)))
                throw new ArgumentException("请输入 64 位有符号整数。");
            string title = RustTitle.Text ?? "";
            if (function == Function.Report && Encoding.UTF8.GetByteCount(title) is 0 or > 4096)
                throw new ArgumentException("报告标题须为 1–4096 个 UTF-8 字节。");
            var request = new PaidExtension.Probe(function, original, stored, title, !UsesRepository, Trace);
            var repository = UsesRepository ? RepositoryActions.Absolute(Repo.Text) : "";
            output = await PaidExtension.DebugAsync(repository, async terms =>
            {
                bool agreed = await Confirm($"将调用 {symbol}，原生代码拥有当前进程权限。\n{input}\n\n{terms}", true);
                if (agreed) clock.Start();
                return agreed;
            }, request);
        }
        catch (OperationCanceledException)
        {
            state = "取消"; color = "#FFD58B"; output = "已取消调用。";
            throw;
        }
        catch (Exception error)
        {
            state = "失败"; color = "#FFAAA3"; output = error.ToString();
            throw;
        }
        finally
        {
            clock.Stop();
            var label = $"{DateTime.Now:HH:mm:ss}  {state} · {symbol} · {clock.Elapsed.TotalMilliseconds:F2} ms";
            _calls.Insert(0, (label, $"{output}\n\n请求  {symbol} · {input}\n{trace}", color));
            if (_calls.Count > 20) _calls.RemoveAt(20);
            RustHistory.ItemsSource = _calls.Select(c => c.Label).ToArray();
            RustHistory.SelectedIndex = 0;
            ShowRustCall();
            RustOutput.BringIntoView();
        }
    }

    private void ShowRustCall()
    {
        int index = RustHistory.SelectedIndex;
        bool available = index >= 0 && index < _calls.Count;
        RustCopy.IsEnabled = RustClear.IsEnabled = available;
        RustStatus.Text = available ? _calls[index].Label : "等待调用";
        RustStatus.Foreground = Brush.Parse(available ? _calls[index].Color : "#A4BDCF");
        RustOutput.Text = available ? _calls[index].Details : "选择接口并运行。这里会显示返回值、参数和调用轨迹。";
        RustOutput.CaretIndex = 0;
    }

    private void ClearRust(object? sender, RoutedEventArgs e)
    {
        _calls.Clear();
        RustHistory.ItemsSource = null;
        ShowRustCall();
    }

    private async void CopyRust(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard == null) throw new InvalidOperationException("剪贴板不可用。");
            await Clipboard.SetTextAsync($"{RustStatus.Text}\n{RustOutput.Text}");
            Status.Text = "已复制调用详情";
        }
        catch (Exception error) { Log(error.Message); Flush(); }
    }
}