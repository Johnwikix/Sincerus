#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Windows.Foundation;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Pages;
using LayoutSearch = WinUIMusicPlayer.Services.SourcePlugins.DiscoverSearchBox;

namespace WinUIMusicPlayer.View;

public sealed partial class DiscoverPage
{
    private DiscoverLayoutView? _layoutView;
    private DiscoverLayoutPage? _presentedPage;
    private DiscoverSourceOption? _layoutSource;

    public static Visibility SearchHeadingVisibility(bool start, bool custom) =>
        start && !custom ? Visibility.Visible : Visibility.Collapsed;

    private IEnumerable<DiscoverScopeOption> OrderedScopes()
    {
        if (ViewModel.ActiveLayout is not { SearchOrder.IsDefaultOrEmpty: false } page)
            return ViewModel.ScopeOptions;
        return ViewModel.ScopeOptions.OrderBy(option =>
        {
            int index = page.SearchOrder.IndexOf(option.Kind);
            return index >= 0 ? index : int.MaxValue;
        });
    }

    private void UpdateLayoutSurface()
    {
        if (!_active) return;
        if (_layoutSource != null && !ReferenceEquals(_layoutSource, ViewModel.SelectedSource))
            ReleaseLayout();
        var page = ViewModel.ActiveLayout;
        string language = CultureInfo.CurrentUICulture.Name;
        if (!ReferenceEquals(page, _presentedPage))
        {
            _presentedPage = page;
            UpdateScopeTabs();
            SearchPrelude.Children.Clear();
            SetInlineSearch(false);
            if (page != null && page.Blocks.Any(static block => block is LayoutSearch))
            {
                foreach (var block in page.Blocks)
                {
                    if (block is LayoutSearch search)
                    {
                        if (search.Variant == "inline") SetInlineSearch(true);
                        break;
                    }
                    if (block is DiscoverHeading heading)
                        SearchPrelude.Children.Add(new TextBlock
                        {
                            Text = heading.Localize(language), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            FontSize = 20, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
                        });
                }
            }
            SearchPrelude.Visibility = SearchPrelude.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        if (page == null)
        {
            ReleaseLayout();
            return;
        }

        try
        {
            _layoutSource = ViewModel.SelectedSource;
            // The visit publishes its route before the authorized browse response arrives.
            // Retire the previous rows now, but build the home blocks and move the pins only once.
            if (page.Id == "home" && ViewModel.IsLoading && ViewModel.BrowseSections.Count == 0)
            {
                SuspendLayoutHost();
                return;
            }
            _layoutView = ActivateLayoutHost(ViewModel.IsInDetailMode ? CustomDetailLayout : CustomLayout);
            // Parent can already be null during native unload. Use the owning collections
            // and only move the panel while the page is active.
            _layoutView.RemovePrefix(PinnedSection);
            if (!_layoutView.Render(page, ViewModel, language, true))
            {
                ViewModel.RejectLayout(page, null);
                return;
            }
            if (page.Id == "home")
            {
                DefaultBrowseContent.Children.Remove(PinnedSection);
                _layoutView.Prepend(PinnedSection);
            }
            else RestorePins();
        }
        catch (Exception error)
        {
            ViewModel.RejectLayout(page, error);
        }
    }

    private void SuspendLayoutHost()
    {
        if (_layoutView == null) return;
        _layoutView.Suspend();
        if (_layoutView.Parent is Grid host) host.Visibility = Visibility.Collapsed;
        _layoutView = null;
    }

    // Match the native page's two fixed viewports. A move between XAML parents
    // unloads the ScrollViewer and delays realization until another layout pass.
    private DiscoverLayoutView ActivateLayoutHost(Grid host)
    {
        if (_layoutView != null && !ReferenceEquals(_layoutView.Parent, host)) SuspendLayoutHost();
        host.Visibility = Visibility.Visible;
        if (host.Children.Count > 0) return (DiscoverLayoutView)host.Children[0];

        var view = new DiscoverLayoutView();
        view.RowPrepared += ItemPrepared;
        view.RowClearing += ItemClearing;
        view.RowsDetached += RecycleRows;
        host.Children.Add(view);
        return view;
    }

    private void SetInlineSearch(bool inline)
    {
        // Keep the editor stretched within a left-aligned column even when its text is short.
        SearchColumn.MaxWidth = inline ? 400 : double.PositiveInfinity;
    }

    private void RestorePins()
    {
        if (!DefaultBrowseContent.Children.Contains(PinnedSection))
            DefaultBrowseContent.Children.Insert(0, PinnedSection);
    }

    private void ReleaseLayout()
    {
        SearchPrelude.Children.Clear();
        SearchPrelude.Visibility = Visibility.Collapsed;
        SetInlineSearch(false);
        ReleaseHost(CustomLayout);
        ReleaseHost(CustomDetailLayout);
        LibraryCoverScope.Find(this)?.ClearBitmaps();
        if (_active) RestorePins();
        _layoutView = null;
        _layoutSource = null;
        _presentedPage = null;
    }

    private void ReleaseHost(Grid host)
    {
        if (host.Children.Count == 0) return;
        var view = (DiscoverLayoutView)host.Children[0];
        view.Clear();
        view.RowPrepared -= ItemPrepared;
        view.RowClearing -= ItemClearing;
        view.RowsDetached -= RecycleRows;
        host.Children.Clear();
        host.Visibility = Visibility.Collapsed;
    }
}

// MaxWidth is the normal slot width. Measuring the selected label must never move a neighbour.
// Shrink the source first, then the quality, and wrap the entire group at their minimums.
public sealed partial class DiscoverHeaderPanel : Panel
{
    private const double Gap = 8;
    private bool _stacked;
    private double _sourceWidth;
    private double _qualityWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count != 4 || Children[1] is not ComboBox source || Children[2] is not ComboBox quality)
            return base.MeasureOverride(availableSize);
        var title = Children[0];
        var actions = Children[3];
        title.Measure(availableSize);
        actions.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        if (source.Visibility == Visibility.Collapsed)
        {
            _stacked = false;
            _sourceWidth = _qualityWidth = 0;
            return title.DesiredSize;
        }

        double actionsWidth = actions.DesiredSize.Width + Gap;
        double minPickers = source.MinWidth + Gap + quality.MinWidth;
        double inlineSpace = availableSize.Width - title.DesiredSize.Width - Gap - actionsWidth;
        _stacked = inlineSpace < minPickers;
        double pickerSpace = Math.Max(minPickers, _stacked ? availableSize.Width - actionsWidth : inlineSpace);
        _qualityWidth = Math.Min(quality.MaxWidth, pickerSpace - Gap - source.MinWidth);
        _sourceWidth = Math.Min(source.MaxWidth, pickerSpace - Gap - _qualityWidth);
        quality.Measure(new Size(_qualityWidth, availableSize.Height));
        source.Measure(new Size(_sourceWidth, availableSize.Height));
        double groupWidth = _sourceWidth + Gap + _qualityWidth + actionsWidth;
        double groupHeight = Math.Max(Math.Max(source.DesiredSize.Height, quality.DesiredSize.Height), actions.DesiredSize.Height);
        return _stacked
            ? new Size(Math.Max(title.DesiredSize.Width, groupWidth), title.DesiredSize.Height + Gap + groupHeight)
            : new Size(title.DesiredSize.Width + Gap + groupWidth, Math.Max(title.DesiredSize.Height, groupHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 4) return base.ArrangeOverride(finalSize);
        var title = Children[0];
        var source = Children[1];
        var quality = Children[2];
        var actions = Children[3];
        double titleHeight = _stacked ? title.DesiredSize.Height : finalSize.Height;
        title.Arrange(new Rect(0, 0, title.DesiredSize.Width, titleHeight));
        double top = _stacked ? titleHeight + Gap : 0;
        double height = Math.Max(0, finalSize.Height - top);
        double actionsLeft = finalSize.Width - actions.DesiredSize.Width;
        actions.Arrange(new Rect(actionsLeft, top, actions.DesiredSize.Width, height));
        double qualityLeft = actionsLeft - Gap - _qualityWidth;
        quality.Arrange(new Rect(qualityLeft, top, _qualityWidth, height));
        source.Arrange(new Rect(qualityLeft - Gap - _sourceWidth, top, _sourceWidth, height));
        return finalSize;
    }
}
