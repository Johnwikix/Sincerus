#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Windows.Foundation;
using WinUIMusicPlayer.Services.SourcePlugins;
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

    // Match the native page's two fixed viewports. A move between XAML parents
    // unloads the ScrollViewer and delays realization until another layout pass.
    private DiscoverLayoutView ActivateLayoutHost(Grid host)
    {
        if (_layoutView?.Parent is Grid previous && !ReferenceEquals(previous, host))
        {
            _layoutView.Suspend();
            previous.Visibility = Visibility.Collapsed;
        }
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

// The source may shrink to its minimum before the entire action group wraps.
// Both rows stay right aligned on the action side, including at larger text scales.
public sealed partial class DiscoverHeaderPanel : Panel
{
    private const double Gap = 8;
    private bool _stacked;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count != 3 || Children[1] is not ComboBox source) return base.MeasureOverride(availableSize);
        var title = Children[0];
        var actions = Children[2];
        title.Measure(availableSize);
        actions.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        if (source.Visibility == Visibility.Collapsed)
        {
            _stacked = false;
            return title.DesiredSize;
        }

        double actionsWidth = actions.DesiredSize.Width + Gap;
        double inlineSpace = availableSize.Width - title.DesiredSize.Width - Gap - actionsWidth;
        _stacked = inlineSpace < source.MinWidth;
        double sourceSpace = _stacked ? availableSize.Width - actionsWidth : inlineSpace;
        source.Measure(new Size(Math.Max(source.MinWidth, sourceSpace), availableSize.Height));
        double groupWidth = source.DesiredSize.Width + actionsWidth;
        double groupHeight = Math.Max(source.DesiredSize.Height, actions.DesiredSize.Height);
        return _stacked
            ? new Size(Math.Max(title.DesiredSize.Width, groupWidth), title.DesiredSize.Height + Gap + groupHeight)
            : new Size(title.DesiredSize.Width + Gap + groupWidth, Math.Max(title.DesiredSize.Height, groupHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 3) return base.ArrangeOverride(finalSize);
        var title = Children[0];
        var source = Children[1];
        var actions = Children[2];
        double titleHeight = _stacked ? title.DesiredSize.Height : finalSize.Height;
        title.Arrange(new Rect(0, 0, title.DesiredSize.Width, titleHeight));
        double top = _stacked ? titleHeight + Gap : 0;
        double height = Math.Max(0, finalSize.Height - top);
        double left = finalSize.Width - actions.DesiredSize.Width;
        actions.Arrange(new Rect(left, top, actions.DesiredSize.Width, height));
        source.Arrange(new Rect(left - Gap - source.DesiredSize.Width, top, source.DesiredSize.Width, height));
        return finalSize;
    }
}
