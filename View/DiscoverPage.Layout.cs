#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
            SetSearchWidth(double.PositiveInfinity);
            if (page != null && page.Blocks.Any(static block => block is LayoutSearch))
            {
                foreach (var block in page.Blocks)
                {
                    if (block is LayoutSearch search)
                    {
                        if (search.Variant == "inline") SetSearchWidth(400);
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

    private void SetSearchWidth(double width)
    {
        // Constrain the column too so the inline editor stays aligned with its heading and source picker.
        SearchFields.ColumnDefinitions[0].MaxWidth = width;
        DiscoverSearchBox.MaxWidth = width;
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
        SetSearchWidth(double.PositiveInfinity);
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
