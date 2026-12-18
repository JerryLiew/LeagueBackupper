using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace LeagueBackupper.UI;

internal sealed class ConfirmationDialog : Window
{
    public ConfirmationDialog(string title, string message, string confirm, string cancel)
    {
        Title = title;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var accept = new Button { Content = confirm, Classes = { "primary" } };
        var back = new Button { Content = cancel, IsCancel = true };
        accept.Click += (_, _) => Close(true);
        back.Click += (_, _) => Close(false);
        Content = new StackPanel { Margin = new Thickness(24), Spacing = 18, Children =
        {
            new TextBlock { Text = title, Classes = { "title" } },
            new ScrollViewer { MaxHeight = 320, Content = new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap } },
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 10, Children = { back, accept } }
        }};
    }
}