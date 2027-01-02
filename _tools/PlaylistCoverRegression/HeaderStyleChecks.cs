using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;
using WinUIMusicPlayer.Helper.Animations;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;

namespace WinUIMusicPlayer;

public sealed partial class App
{
    private async Task CheckHeaderStylesAsync(PlayListPage page, Button play, Button more)
    {
        await CheckRowAnimationsAsync(play, more);
        await CheckSortSizingAsync(page);
        await CheckCustomSortLifetimeAsync(page);
    }

    private async Task CheckCustomSortLifetimeAsync(PlayListPage page)
    {
        var vm = page.ViewModel;
        var shared = vm.AppViewModel.AllPlayList;
        var sample = shared.First(item => item.CoverMusic is not null);
        vm.SetPlaylistSortIndex(1);
        var projection = vm.DisplayedPlayLists!;
        vm.SetListView(false);
        await Until(() => CoverImage(page.TestGrid, sample)?.Source is not null, "grid renders the sorted projection");
        vm.SetListView(true);
        await Until(() => CoverImage(page.TestList, sample)?.Source is not null, "list renders the same projection");
        vm.SetPlaylistSortIndex(3);
        Check(ReferenceEquals(page.TestGrid.ItemsSource, projection) &&
            ReferenceEquals(page.TestList.ItemsSource, projection) && projection.SequenceEqual(shared),
            "custom browsing keeps both views on the same up-to-date projection");
        shared.Move(0, 1);
        await Until(() => projection.SequenceEqual(shared), "custom projection follows external moves");
        shared.Move(1, 0);
        await Until(() => projection.SequenceEqual(shared), "restore original order");
        await Until(() => CoverImage(page.TestList, sample)?.Source is not null, "visible cover restored");
        Check(CoverImage(page.TestGrid, sample)?.Source is null, "hidden cover stays released after sorting");
        vm.SetEditMode(true);
        Check(ReferenceEquals(page.TestList.ItemsSource, shared) && page.TestGrid.ItemsSource is null &&
            page.TestGrid.Items.Count == 0, "manual editing drops the old projection from both views");
        vm.SetEditMode(false);
        await Until(() => CoverImage(page.TestList, sample)?.Source is not null, "return to the editable source");
        File.AppendAllText(_resultPath, "PASS: shared projection across layouts, custom order refresh and retired hidden source.\n");
    }

    private async Task CheckRowAnimationsAsync(Button play, Button more)
    {
        foreach (var button in new[] { play, more })
        {
            Check(FluentAnimation.GetPointerOver(button) is "ContentPresenter" &&
                FluentAnimation.GetPressed(button) is "ContentPresenter" &&
                FluentAnimation.GetPointerOverOffset(button) == -1 &&
                Math.Abs(FluentAnimation.GetPointerDownScale(button) - .85) < .001, "row buttons use the default Fluent motion");
            var presenter = ToolUtils.FindVisualChild<ContentPresenter>(button)!;
            var visual = ElementCompositionPreview.GetElementVisual(presenter);
            VisualStateManager.GoToState(button, "Normal", true);
            VisualStateManager.GoToState(button, "PointerOver", true);
            await Until(() =>
            {
                visual.Properties.TryGetVector3("Translation", out var offset);
                return Math.Abs(offset.Y + 1) < .01;
            }, "hover lifts the row action");
            VisualStateManager.GoToState(button, "Pressed", true);
            await Until(() => Math.Abs(visual.Scale.X - .85) < .01, "press scales the row action");
            VisualStateManager.GoToState(button, "Normal", true);
            await Until(() => Math.Abs(visual.Scale.X - 1) < .01, "release restores the row action");
        }
        File.AppendAllText(_resultPath, "PASS: row play and more move up 1 DIP on hover, scale to 0.85 when pressed and recover on release.\n");
    }

    private async Task CheckSortSizingAsync(PlayListPage page)
    {
        var selector = (SelectorBar)page.FindName("PlaylistViewSelector");
        var sort = (ComboBox)page.FindName("PlaylistSortBox");
        var edit = (Button)page.FindName("EditModeButton");
        var add = (Button)page.FindName("AddPlayListButton");
        var stock = new ComboBox();
        var normal = new Button();
        var accent = new Button { Style = (Style)Resources["AccentButtonStyle"] };
        var overlay = new StackPanel { IsHitTestVisible = false, Opacity = 0 };
        overlay.Children.Add(stock);
        overlay.Children.Add(normal);
        overlay.Children.Add(accent);
        foreach (ComboBoxItem option in sort.Items) stock.Items.Add(new ComboBoxItem { Content = option.Content });
        stock.SelectedIndex = sort.SelectedIndex;
        static StackPanel CopyCaption(Button from)
        {
            var stack = (StackPanel)from.Content;
            var icon = (FontIcon)stack.Children[0];
            var text = (TextBlock)stack.Children[1];
            return new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new FontIcon { Glyph = icon.Glyph, Margin = icon.Margin, VerticalAlignment = icon.VerticalAlignment },
                    new TextBlock { Text = text.Text, Margin = text.Margin, VerticalAlignment = text.VerticalAlignment }
                }
            };
        }
        normal.Content = CopyCaption(edit);
        accent.Content = CopyCaption(add);
        var root = (Grid)page.Content;
        Grid.SetRow(overlay, 1);
        root.Children.Add(overlay);
        await Until(() => accent.ActualHeight > 0, "platform comparison buttons measured");
        foreach (var (actual, sample) in new (Control, Control)[] { (sort, stock), (edit, normal), (add, accent) })
        {
            File.AppendAllText(_resultPath, $"{actual.Name} {actual.ActualWidth}x{actual.ActualHeight}, default {sample.ActualWidth}x{sample.ActualHeight}, minimum={actual.MinHeight}, font={actual.FontSize}, padding={actual.Padding}.\n");
            Check(double.IsNaN(actual.Height) && actual.MinHeight == sample.MinHeight &&
                actual.Padding.Equals(sample.Padding) && Math.Abs(actual.ActualHeight - sample.ActualHeight) < 1 &&
                Math.Abs(actual.FontSize - sample.FontSize) < 0.1, "header uses platform sizing");
        }
        double WidestOption()
        {
            double width = 0;
            for (int i = 0; i < stock.Items.Count; i++)
            {
                stock.SelectedIndex = i;
                stock.UpdateLayout();
                width = Math.Max(width, stock.ActualWidth);
            }
            return width;
        }
        double widest = WidestOption();
        stock.FontSize = sort.FontSize = sort.FontSize * 1.5;
        double enlarged = WidestOption();
        Check(enlarged > widest && sort.ActualWidth >= enlarged - 1, "reserve the widest option after enlarging the font");
        File.AppendAllText(_resultPath, $"Enlarged font {sort.FontSize}, width {sort.ActualWidth}, longest {enlarged}.\n");
        sort.ClearValue(Control.FontSizeProperty);
        root.Children.Remove(overlay);
        Rect Bounds(FrameworkElement element) => element.TransformToVisual(page)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        int original = sort.SelectedIndex;
        double initialWidth = page.Width;
        page.UpdateLayout();
        var panel = ToolUtils.FindVisualChild<MusicLibraryHeaderPanel>(page)!;
        double threshold = Math.Ceiling(panel.Children[0].DesiredSize.Width + panel.Children[1].DesiredSize.Width + 16 + 32);
        foreach (double width in new[] { 1050, threshold, threshold - 2, 330, initialWidth })
        {
            page.Width = width;
            await Until(() => page.ActualWidth == width, "set width for stable sorting");
            var before = Bounds(selector);
            double reserved = sort.ActualWidth;
            File.AppendAllText(_resultPath, $"Width {width}, selector {before}, reserved {reserved}, longest {widest}.\n");
            Check(Math.Abs(reserved - widest) <= 1, "reserve space for the widest translation");
            void VerifyLayout()
            {
                page.UpdateLayout();
                Check(Bounds(selector).Equals(before) && sort.ActualWidth == reserved,
                    $"sort must not shift the selector at {width}: {Bounds(selector)} / {sort.ActualWidth}");
            }
            foreach (int index in new[] { original, 0, 1, 2, original })
            {
                sort.IsDropDownOpen = true;
                await Task.Delay(65);
                Check(sort.IsDropDownOpen, "the native sort popup actually opened");
                VerifyLayout();
                sort.SelectedIndex = index;
                sort.IsDropDownOpen = false;
                await Task.Delay(65);
                VerifyLayout();
            }
        }
        File.AppendAllText(_resultPath, "PASS: default header height and stable selector across popup and sort changes.\n");
    }
}
