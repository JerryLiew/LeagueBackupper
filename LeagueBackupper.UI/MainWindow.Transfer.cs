using Avalonia.Interactivity;
using LeagueBackupper.Core;

namespace LeagueBackupper.UI;

public partial class MainWindow
{
    private TransferSession? _transfer;
    private TransferProgress? _latest;
    private ConfirmationDialog? _stopDialog;

    private async Task Transfer(Action<TransferSession> action)
    {
        var session = _transfer = new TransferSession();
        // One slot, not a queue: a busy UI never accumulates progress callbacks.
        session.ProgressChanged += snapshot =>
        {
            Volatile.Write(ref _latest, snapshot);
            // Enable Stop on the first checkpoint rather than waiting for the 350 ms tick.
            if (snapshot.Phase == TransferPhase.Preparing)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_transfer == session) UpdateProgress(); });
        };
        StopTransfer.IsVisible = true;
        StopTransfer.IsEnabled = false;
        try
        {
            await Task.Run(() => action(session));
            if (Volatile.Read(ref _latest) is { } done && done.TotalBytes > 0)
                Log($"{done.Files:N0} {T("个文件", "files")} · {Size(done.Bytes)} · {T("阶段平均", "Phase average")} {Size((long)done.BytesPerSecond)}/s · {done.Elapsed:hh\\:mm\\:ss}");
        }
        finally
        {
            _transfer = null;
            _stopDialog?.Close(false);
            StopTransfer.IsEnabled = false;
            StopTransfer.IsVisible = false;
            _latest = null;
            ProgressInfo.IsVisible = false;
            Busy.IsIndeterminate = true;
        }
    }

    private async void RequestStop(object? sender, RoutedEventArgs e)
    {
        if (_transfer is not { CanStop: true } session || _stopDialog != null) return;
        bool checking = _checkingRepository;
        var dialog = new ConfirmationDialog(T("终止当前任务？", "Stop this task?"),
            checking ? T("整仓检查尚未完成。终止不会修改仓库，下次检查需要重新开始。", "Stopping this incomplete check leaves the repository unchanged. The next check starts from the beginning.") :
            T("未完成的进度将丢失。程序会在安全位置停止并清理本次临时文件，已保存的版本不会被删除。请等待清理完成，不要强制关闭程序。",
              "Unsaved progress will be lost. The task will stop at a safe point and remove its temporary files. Existing versions will stay intact. Keep this window open until cleanup finishes."),
            checking ? T("终止检查", "Stop check") : T("终止并清理", "Stop and clean up"), T("继续任务", "Keep running"));
        _stopDialog = dialog;
        try
        {
            if (await dialog.ShowDialog<bool>(this) && _transfer == session && session.TryStop())
            {
                StopTransfer.IsEnabled = false;
                UpdateProgress();
            }
        }
        finally { _stopDialog = null; }
    }

    private void UpdateProgress()
    {
        var p = Volatile.Read(ref _latest);
        string label = _operation;
        if (_transfer is { } session && p != null)
        {
            StopTransfer.IsEnabled = session.CanStop;
            label = session.StopRequested ? T("正在停止…", "Stopping…") : p.Phase switch
            {
                TransferPhase.Hashing => T("1/2 · 读取并检查文件", "1/2 · Hashing files"),
                TransferPhase.Indexing => T("加载仓库索引", "Loading indexes"),
                TransferPhase.BackingUp => T("2/2 · 备份", "2/2 · Backing up"),
                TransferPhase.Restoring => T("还原", "Restoring"),
                TransferPhase.Validating => T("检查版本", "Checking version"),
                TransferPhase.Verifying => T("检查整个仓库", "Checking entire repository"),
                TransferPhase.Preparing => T("正在准备", "Preparing"),
                _ => T("正在完成，请勿关闭", "Finalizing, keep open")
            };
            bool known = p.TotalFiles > 0;
            Busy.IsIndeterminate = !known;
            ProgressInfo.IsVisible = known;
            if (known)
            {
                Busy.Value = Math.Clamp(100d * (p.TotalBytes == 0 ? (double)p.Files / p.TotalFiles : (double)p.Bytes / p.TotalBytes), 0, 100);
                ProgressInfo.Text = $"{Busy.Value:F1}%   ·   {p.Files:N0} / {p.TotalFiles:N0} {T("个文件", "files")}";
                if (p.TotalBytes > 0) ProgressInfo.Text += $"   ·   {Size(p.Bytes)} / {Size(p.TotalBytes)}   ·   {T("阶段平均", "Phase average")} {Size((long)p.BytesPerSecond)}/s";
            }
        }
        Status.Text = $"{label}  ·  {_elapsed.Elapsed:hh\\:mm\\:ss}";
        Flush();
    }
}