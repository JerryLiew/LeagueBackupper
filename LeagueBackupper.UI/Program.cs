using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace LeagueBackupper.UI;

public sealed class App : Application
{
    [STAThread]
    public static int Main(string[] args) => AppBuilder.Configure<App>()
        .UseWin32().UseSkia().UseHarfBuzz().StartWithClassicDesktopLifetime(args);

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}