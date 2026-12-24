using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace LeagueBackupper.UI;

public partial class MainWindow
{
    private static readonly (string Name, string Repo, string License, string[] Documents)[] Components =
    [
        ("LeagueBackupper", "JerryLiew/LeagueBackupper", "GPL-3.0-only", ["01"]),
        ("LeagueToolkit", "LeagueToolkit/LeagueToolkit", "GPL-3.0", ["02", "01"]),
        ("Avalonia", "AvaloniaUI/Avalonia", "MIT", ["03.MIT"]),
        ("Avalonia.BuildServices", "AvaloniaUI/Avalonia.BuildServices", "MIT", ["03.MIT"]),
        ("ANGLE", "AvaloniaUI/angle", "BSD-3-Clause", ["04"]),
        ("BCnEncoder.NET", "Nominom/BCnEncoder.NET", "MIT", ["03.BCnEncoder"]),
        ("CommunityToolkit.HighPerformance", "CommunityToolkit/dotnet", "MIT", ["05", "06"]),
        ("CommunityToolkit.Diagnostics", "CommunityToolkit/dotnet", "MIT", ["05", "06"]),
        ("HarfBuzzSharp / SkiaSharp", "mono/SkiaSharp", "MIT", ["07", "08"]),
        ("MicroCom.Runtime", "kekekeks/MicroCom", "MIT", ["03.MIT"]),
        ("SubstreamSharp", "connorhaigh/SubstreamSharp", "MIT", ["03.MIT"]),
        ("System.IO.Hashing", "dotnet/dotnet", "MIT", ["03.MIT", "09"]),
        ("ZstdSharp.Port", "oleg-st/ZstdSharp", "MIT", ["03.MIT"])
    ];

    private async void ShowLicenses(object? sender, RoutedEventArgs e)
    {
        var list = new StackPanel { Margin = new Thickness(22, 16), Spacing = 5 };
        var dialog = new Window
        {
            Title = T("许可证与第三方声明", "Licenses and third-party notices"), Icon = Icon,
            Width = 850, Height = 620, MinWidth = 700, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = list }
        };
        foreach (var (name, repo, license, documents) in Components)
        {
            if (name == "LeagueToolkit")
                list.Children.Add(new TextBlock { Text = T("第三方组件", "Third-party components"),
                    Classes = { "title" }, Margin = new Thickness(0, 14, 0, 4) });

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,1.25*,128") };
            var link = new HyperlinkButton { Content = $"github.com/{repo} ↗", NavigateUri = new Uri($"https://github.com/{repo}"),
                Padding = new Thickness(0, 4), FontSize = 13 };
            var terms = new Button { Content = license, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(6) };
            ToolTip.SetTip(terms, T("查看完整条款", "Read full terms"));
            terms.Click += async (_, _) => await ShowTerms(dialog, name, documents);
            Grid.SetColumn(link, 1);
            Grid.SetColumn(terms, 2);
            row.Children.Add(new TextBlock { Text = name, FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            row.Children.Add(link);
            row.Children.Add(terms);
            list.Children.Add(row);
            if (name == "LeagueBackupper")
                list.Children.Add(new TextBlock { Text = (string?)Resources["LLicense"], Classes = { "note" }, TextWrapping = TextWrapping.Wrap });
        }
        dialog.KeyDown += (_, key) => { if (key.Key == Avalonia.Input.Key.Escape) dialog.Close(); };
        await dialog.ShowDialog(this);
    }

    private async Task ShowTerms(Window owner, string component, string[] documents)
    {
        var assembly = typeof(MainWindow).Assembly;
        var text = new StringBuilder();
        foreach (var id in documents)
        {
            string name = assembly.GetManifestResourceNames().Single(n => n == "Licenses." + id ||
                n.StartsWith($"Licenses.{id}.", StringComparison.Ordinal));
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!, Encoding.UTF8);
            if (text.Length > 0) text.AppendLine().AppendLine();
            text.Append(reader.ReadToEnd());
        }

        var viewer = new TextBox
        {
            Text = text.ToString(), IsReadOnly = true, AcceptsReturn = true, CaretIndex = 0,
            TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            Padding = new Avalonia.Thickness(20), BorderThickness = new Avalonia.Thickness(0)
        };
        ScrollViewer.SetVerticalScrollBarVisibility(viewer, ScrollBarVisibility.Auto);
        var dialog = new Window
        {
            Title = component, Icon = Icon,
            Width = Math.Min(850, Bounds.Width - 60), Height = Math.Min(700, Bounds.Height - 60),
            MinWidth = 410, MinHeight = 300, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = viewer
        };
        dialog.KeyDown += (_, key) => { if (key.Key == Avalonia.Input.Key.Escape) dialog.Close(); };
        await dialog.ShowDialog(owner);
    }
}