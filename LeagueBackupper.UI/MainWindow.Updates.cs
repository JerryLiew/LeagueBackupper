using System.Diagnostics;
using System.Reflection;
using Avalonia.Interactivity;

namespace LeagueBackupper.UI;

public partial class MainWindow
{
    private readonly UpdateChecker _updates;
    private readonly CancellationTokenSource _updateLifetime = new();
    private static readonly string ProductVersion = typeof(MainWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    private string? _availableTag;
    private enum CheckState { Idle, Checking, Current, Available, Failed }
    private CheckState _checkState;

    private void InitializeUpdates()
    {
        AutoUpdates.IsChecked = !_configFailed && _settings.CheckUpdatesOnStartup;
        AutoUpdates.IsCheckedChanged += (_, _) =>
        {
            _settings.CheckUpdatesOnStartup = AutoUpdates.IsChecked == true;
            SaveSettings();
        };
        Opened += async (_, _) =>
        {
            if (AutoUpdates.IsChecked == true) await CheckUpdatesAsync(true);
        };
        Closed += (_, _) => { _updateLifetime.Cancel(); _updateLifetime.Dispose(); };
    }

    private async void CheckNow(object? sender, RoutedEventArgs e) => await CheckUpdatesAsync(false);

    private async Task CheckUpdatesAsync(bool automatic)
    {
        if (_checkState == CheckState.Checking) return;
        _checkState = CheckState.Checking;
        RenderUpdateStatus();
        var token = _updateLifetime.Token;
        try
        {
            var tag = await _updates.CheckAsync(ProductVersion, token);
            if (token.IsCancellationRequested) return;
            _availableTag = tag;
            _checkState = tag == null ? CheckState.Current : CheckState.Available;
            UpdateBanner.IsVisible = tag != null && (!automatic || AutoUpdates.IsChecked == true);
        }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return;
            _checkState = CheckState.Failed;
            if (!automatic) { Log(error.Message); Flush(); }
        }
        finally { if (!token.IsCancellationRequested) RenderUpdateStatus(); }
    }

    private void RenderUpdateStatus()
    {
        CheckUpdates.IsEnabled = _checkState != CheckState.Checking;
        UpdateMessage.Text = T($"发现新版本 {_availableTag}，当前版本 {ProductVersion}", $"Update available: {_availableTag} · Installed: {ProductVersion}");
        UpdateStatus.Text = _checkState switch
        {
            CheckState.Checking => T("正在检查…", "Checking…"),
            CheckState.Current => T("未发现更新的正式版。", "No newer stable release found."),
            CheckState.Available => UpdateMessage.Text,
            CheckState.Failed => T("无法检查更新，请稍后重试。", "Could not check for updates. Try again later."),
            _ => ""
        };
        UpdateStatus.IsVisible = _checkState != CheckState.Idle;
    }

    private void ViewUpdate(object? sender, RoutedEventArgs e)
    {
        if (_availableTag != null) OpenBrowser($"{UpdateChecker.Repository}/releases/tag/{_availableTag}");
    }

    private void DismissUpdate(object? sender, RoutedEventArgs e) => UpdateBanner.IsVisible = false;

    private void OpenBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception error) { Status.Text = error.Message; Log(error.Message); Flush(); }
    }
}