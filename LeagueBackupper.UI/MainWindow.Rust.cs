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

        RustFunction.ItemsSource = Symbols;
        RustFunction.SelectionChanged += (_, _) =>
        {
            RustNumbers.IsVisible = SelectedFunction == Function.SavedBytes;
            RustHost.IsVisible = SelectedFunction is Function.Report or Function.Legacy;
            RustText.IsVisible = SelectedFunction == Function.Report;
            UpdateRustHint();
        };
        RustFunction.SelectedIndex = 0;
        RustHistory.SelectionChanged += (_, _) => ShowRustCall();
        ShowRustCall();
    }

    private void UpdateRustHint()
    {
        RustModule.Text = T("内嵌 DLL", "Embedded DLL") + $" · {RuntimeInformation.ProcessArchitecture} · PID {Environment.ProcessId}";
        RustHint.Text = SelectedFunction switch
            {
                Function.SavedBytes => T("计算节省字节数：original − stored。无需仓库，负数参数会触发 Rust 错误码 1。", "Calculate original minus stored. Negative inputs trigger Rust error 1."),
                Function.Abi => T("查询接口版本，无需参数。当前宿主支持 ABI 1。", "Query the interface version. This host supports ABI 1."),
                Function.Report => T("测试中文报告与双向回调：统计 → 版本号 → UTF-8 报告。真实仓库会只读扫描元数据。", "Test callbacks: statistics → version → UTF-8 report. Real repositories are scanned read-only."),
                _ => T("兼容入口：仅请求统计回调，不生成报告。", "Legacy statistics callback without a report.")
            };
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
            Function.Abi => T("无参数", "No parameters"),
            _ => (UsesRepository ? $"{_settings.Current}" : T("模拟宿主", "Mock host")) + (function == Function.Report ? $" · title={RustTitle.Text}" : "")
        };
        var clock = new Stopwatch();
        var trace = new StringBuilder();
        void Trace(string message)
        {
            if (trace.Length < 16384) trace.AppendLine($"+{clock.Elapsed.TotalMilliseconds:F2} ms  {message}");
        }
        string state = T("成功", "Success"), color = "#6DE5C6", output = "";
        try
        {
            long original = 0, stored = 0;
            if (function == Function.SavedBytes && (!long.TryParse(RustOriginal.Text, out original) || !long.TryParse(RustStored.Text, out stored)))
                throw new ArgumentException(T("请输入 64 位有符号整数。", "Enter signed 64-bit integers."));
            string title = RustTitle.Text ?? "";
            if (function == Function.Report && Encoding.UTF8.GetByteCount(title) is 0 or > 4096)
                throw new ArgumentException(T("报告标题须为 1–4096 个 UTF-8 字节。", "The title must be 1–4096 UTF-8 bytes."));
            var request = new PaidExtension.Probe(function, original, stored, title, !UsesRepository, Trace);
            var repository = UsesRepository ? RepositoryActions.Absolute(_settings.Current) : "";
            output = await PaidExtension.DebugAsync(repository, async terms =>
            {
                bool agreed = await Confirm(T($"将调用 {symbol}，原生代码拥有当前进程权限。", $"Call {symbol} with full process permissions.") + $"\n{input}\n\n{terms}", true);
                if (agreed) clock.Start();
                return agreed;
            }, request);
        }
        catch (OperationCanceledException)
        {
            state = T("取消", "Cancelled"); color = "#FFD58B"; output = T("已取消调用。", "Call cancelled.");
            throw;
        }
        catch (Exception error)
        {
            state = T("失败", "Failed"); color = "#FFAAA3"; output = error.ToString();
            throw;
        }
        finally
        {
            clock.Stop();
            var label = $"{DateTime.Now:HH:mm:ss}  {state} · {symbol} · {clock.Elapsed.TotalMilliseconds:F2} ms";
            _calls.Insert(0, (label, $"{output}\n\n{T("请求", "Request")}  {symbol} · {input}\n{trace}", color));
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
        RustStatus.Text = available ? _calls[index].Label : T("等待调用", "Waiting for a call");
        RustStatus.Foreground = Brush.Parse(available ? _calls[index].Color : "#A4BDCF");
        RustOutput.Text = available ? _calls[index].Details : T("选择接口并运行。这里会显示返回值、参数和调用轨迹。", "Run a function to see the result, parameters and trace.");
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
            if (Clipboard == null) throw new InvalidOperationException(T("剪贴板不可用。", "Clipboard unavailable."));
            await Clipboard.SetTextAsync($"{RustStatus.Text}\n{RustOutput.Text}");
            Status.Text = T("已复制调用详情", "Call details copied");
        }
        catch (Exception error) { Log(error.Message); Flush(); }
    }
}