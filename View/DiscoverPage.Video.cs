using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View;

public sealed partial class DiscoverPage
{
    private async Task ShowVideoInfoAsync(DiscoverItemViewModel row)
    {
        if (!_active || XamlRoot == null || !ViewModel.IsCurrentItem(row)) return;
        var body = new StackPanel { Spacing = 10, MaxWidth = 360 };
        var cover = new MusicCoverControl
        {
            Music = row.PreviewMusic,
            Height = 200,
            CornerRadius = new CornerRadius(8),
            EnableFadeTransition = true
        };
        if (row.Item.CoverId.Length > 0) body.Children.Add(cover);
        body.Children.Add(new TextBlock { Text = row.Title, IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        body.Children.Add(new TextBlock { Text = row.Subtitle, TextWrapping = TextWrapping.Wrap });
        if (row.DurationText.Length > 0) body.Children.Add(new TextBlock { Text = row.DurationText });
        var dialog = new ContentDialog { Title = "MV", Content = body, CloseButtonText = ToolUtils.GetString("DialogClose") };
        try
        {
            if (cover.Parent != null) cover.SetRealized(true);
            await dialog.ShowThemedAsync(XamlRoot);
        }
        finally { cover.SetRealized(false); }
    }
}
