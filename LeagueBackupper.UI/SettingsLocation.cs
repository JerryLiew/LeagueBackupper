using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using LeagueBackupper.Core.Pack;

namespace LeagueBackupper.UI;

internal static class SettingsLocation
{
    // The small locator stays in LocalAppData; preferences can live on another drive.
    private static string Locator(string original) => Path.ChangeExtension(original, ".location");

    internal static string Resolve(string original)
    {
        string marker = Locator(original);
        if (!File.Exists(marker)) return original;
        string path = File.ReadAllText(marker);
        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) != "settings.xml" || !File.Exists(path))
            throw new FileNotFoundException("Configured settings file unavailable: " + path);
        return path;
    }

    internal static void Change(DesktopSettings settings, string original, string destination)
    {
        foreach (string repository in settings.Repositories)
            PackRepositoryMigration.EnsureSeparatePaths(repository, destination);
        // Only replace a readable LeagueBackupper configuration after explicit confirmation.
        if (File.Exists(destination)) DesktopSettings.Load(destination);
        settings.Save(destination);
        string marker = Locator(original);
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        if (destination.Equals(original, StringComparison.OrdinalIgnoreCase)) File.Delete(marker);
        else
        {
            string temp = marker + "." + Guid.NewGuid().ToString("N");
            try { File.WriteAllText(temp, destination); File.Move(temp, marker, true); }
            finally { File.Delete(temp); }
        }
    }
}

public partial class MainWindow
{
    private async void ChooseSettings(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folder = ((Button)sender!).Tag switch
            {
                "app" => AppContext.BaseDirectory,
                "default" => Path.GetDirectoryName(_defaultConfig),
                _ => (await StorageProvider.OpenFolderPickerAsync(new() { AllowMultiple = false })).FirstOrDefault()?.TryGetLocalPath()
            };
            if (folder == null) return;
            var path = Path.Combine(folder, "settings.xml");
            if (!_configFailed && path.Equals(_configFile, StringComparison.OrdinalIgnoreCase)) return;
            _operation = T("更改配置位置", "Change settings location");
            var notice = T("将当前设置保存到新位置，旧配置保留。", "Save current preferences to this location. The old copy will be retained.");
            if (File.Exists(path)) notice += T("\n目标配置已存在，确认后会覆盖它。", "\nThe existing destination settings will be overwritten.");
            if (!await Confirm($"{notice}\n\n{path}")) return;
            _settings.Game = Game.Text ?? "";
            SettingsLocation.Change(_settings, _defaultConfig, path);
            ConfigPath.Text = _configFile = path;
            _configFailed = false;
            Status.Text = T("已切换配置位置", "Settings location changed");
        }
        catch (Exception error)
        {
            Status.Text = T("无法更改配置位置，请检查写入权限和目标文件。", "Cannot change settings location. Check permissions and destination.");
            Details.IsChecked = true;
            Log(error.GetBaseException().Message);
            Flush();
        }
    }
}