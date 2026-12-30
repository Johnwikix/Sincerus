#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View.Controls;

// Both renderers use the same host-owned, wrapping row. No plugin markup or external URLs.
public sealed partial class DiscoverDetailBar : UserControl
{
    public static readonly DependencyProperty InfoProperty = DependencyProperty.Register(
        nameof(Info), typeof(DiscoverDetailInfo), typeof(DiscoverDetailBar),
        new PropertyMetadata(null, static (owner, args) => ((DiscoverDetailBar)owner).Render((DiscoverDetailInfo?)args.NewValue)));

    public DiscoverDetailInfo? Info
    {
        get => (DiscoverDetailInfo?)GetValue(InfoProperty);
        set => SetValue(InfoProperty, value);
    }

    public DiscoverDetailBar() => Visibility = Visibility.Collapsed;

    private void Render(DiscoverDetailInfo? info)
    {
        Content = null;
        Visibility = info == null ? Visibility.Collapsed : Visibility.Visible;
        if (info == null) return;
        var stack = new StackPanel { Spacing = 10 };
        if (info.Facts.Length > 0)
            stack.Children.Add(new TextBlock { Text = info.Facts, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        var links = new MusicLibraryFilterPanel();
        foreach (var link in info.Links)
        {
            var button = Action(link.Label, link.Glyph);
            button.Command = link.Command;
            links.Children.Add(button);
        }
        if (info.Description.Length > 0)
        {
            var button = Action(ToolUtils.GetString("DiscoverIntroduction"), "\uE946");
            button.Flyout = new Flyout
            {
                Content = new ScrollViewer
                {
                    MaxWidth = 400, MaxHeight = 320,
                    HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = new TextBlock { Text = info.Description, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
                }
            };
            links.Children.Add(button);
        }
        if (links.Children.Count > 0) stack.Children.Add(links);
        Content = stack;
    }

    private static Button Action(string label, string glyph)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 15 });
        content.Children.Add(new TextBlock { Text = label, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis });
        var button = new Button { Content = content };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }
}
