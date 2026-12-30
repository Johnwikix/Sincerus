#nullable enable
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Pages;

public sealed partial class DiscoverViewModel
{
    private readonly HashSet<(int Source, string Route)> _failedLayouts = [];
    private int _pendingLayoutChange;
    private DiscoverLayoutPage? _activeLayout;
    private bool _layoutWarning;

    public DiscoverLayoutSettings LayoutSettings { get; }
    public IRelayCommand ToggleLayoutCommand { get; }
    public IRelayCommand DisableLayoutsCommand { get; }
    public bool CanUseLayout => !_sourcesDirty && SelectedSource is { Source: not null, SchemaVersion: 3, Layout: not null };
    public bool UsesSourceLayout => CanUseLayout && LayoutSettings.IsEnabled(SelectedSource!.Source!);
    public bool IsLayoutActive => _activeLayout != null;
    public bool ShowDefaultResults => HasSources && !IsLayoutActive;
    public object? DefaultSearchGroups => IsLayoutActive ? null : SearchGroups;
    public object? DefaultBrowseSections => IsLayoutActive ? null : BrowseSections;
    public object? DefaultDetailTracks => IsLayoutActive ? null : DetailTracks;
    public bool ShowLayoutWarning => _layoutWarning;
    public string LayoutButtonGlyph => UsesSourceLayout ? "\uE8FD" : "\uE8A9";
    public string LayoutButtonText => ToolUtils.GetString(UsesSourceLayout ? "DiscoverDefaultLayout" : "DiscoverSourceLayout");
    internal DiscoverLayoutPage? ActiveLayout => _activeLayout;
    internal event Action? LayoutChanged;

    private void ToggleLayout()
    {
        if (!_active || _stopped || !CanUseLayout || SelectedSource?.Source is not { } source) return;
        bool enable = !LayoutSettings.IsEnabled(source);
        if (enable) _failedLayouts.RemoveWhere(key => key.Source == source.Id);
        LayoutSettings.SetEnabled(source, enable);
        if (enable && !LayoutSettings.Enabled) LayoutSettings.SetGlobal(true);
    }

    private void OnLayoutSettingsChanged()
    {
        var dispatcher = _dispatcher;
        if (dispatcher == null || Interlocked.Exchange(ref _pendingLayoutChange, 1) != 0) return;
        if (!dispatcher.TryEnqueue(ApplyLayoutSettings))
            Interlocked.Exchange(ref _pendingLayoutChange, 0);
    }

    private void ApplyLayoutSettings()
    {
        Interlocked.Exchange(ref _pendingLayoutChange, 0);
        if (_stopped || !_active || _sourcesDirty) return;
        var previous = _activeLayout;
        UpdateLayoutPlan(settingsChanged: true);
        if (ReferenceEquals(_activeLayout, previous) || _navigator.Current is not { } frame) return;
        _picker?.Cancel();
        ClearSuggestions();
        // The old template may still own a pending gesture. Issue new row identities from
        // the original response, without changing cursors or touching provider/queue state.
        ReissueRows();
        LayoutChanged?.Invoke();
        RestoreRequested?.Invoke(frame);
    }

    private void ReissueRows()
    {
        for (int i = 0; i < BrowseSections.Count; i++)
        {
            var section = BrowseSections[i];
            BrowseSections[i] = new(section.Id, section.Title, section.Style, section.Source, section.MoreNodeId,
                MapItems(section.Source, section.Items.Select(row => row.Item).ToArray()), OpenSectionMoreCommand)
                { FlatRootCursor = section.FlatRootCursor };
        }
        for (int i = 0; i < SearchGroups.Count; i++)
        {
            var group = SearchGroups[i];
            SearchGroups[i] = new(group.Source, MapItems(group.Source, group.Items.Select(row => row.Item).ToArray()),
                group.NextCursor, group.ErrorMessage, group.ShowViewAllButton, ViewAllFromSourceCommand)
                { ShowSourceName = group.ShowSourceName };
        }
        if (DetailTracks.Count > 0 && SelectedSource?.Source is { } source)
        {
            var rows = MapItems(source, DetailTracks.Select(row => row.Item).ToArray());
            DetailTracks.Clear();
            foreach (var row in rows) DetailTracks.Add(row);
        }
    }

    private void UpdateLayoutPlan(bool settingsChanged = false, bool newVisit = false)
    {
        var previous = _activeLayout;
        bool failed = false;
        var next = CanUseLayout
            ? DiscoverPresenter.SelectLayout(SelectedSource, _navigator.Current, LayoutSettings, out failed)
            : null;
        if (next != null && _failedLayouts.Contains((SelectedSource!.SourceId, next.Id)))
        {
            failed = true;
            next = null;
        }
        // Capturing suspends paging until restoration. An unrelated preference
        // change must leave the current scroll owner and any pending input intact.
        if (settingsChanged && !ReferenceEquals(previous, next)) CaptureViewport();
        _activeLayout = next;
        _layoutWarning = failed;
        OnPropertyChanged(nameof(CanUseLayout));
        OnPropertyChanged(nameof(UsesSourceLayout));
        OnPropertyChanged(nameof(LayoutButtonText));
        OnPropertyChanged(nameof(LayoutButtonGlyph));
        OnPropertyChanged(nameof(ShowLayoutWarning));
        OnPropertyChanged(nameof(IsLayoutActive));
        if ((previous == null) != (_activeLayout == null))
        {
            OnPropertyChanged(nameof(DefaultSearchGroups));
            OnPropertyChanged(nameof(DefaultBrowseSections));
            OnPropertyChanged(nameof(DefaultDetailTracks));
            OnPropertyChanged(nameof(DefaultDetailCover));
            OnPropertyChanged(nameof(DefaultDetailInfo));
        }
        OnPropertyChanged(nameof(ShowDefaultResults));
        OnPropertyChanged(nameof(ShowSearchStart));
        ToggleLayoutCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowNoMatches));
        if (!settingsChanged && (!ReferenceEquals(previous, _activeLayout) || newVisit && IsLayoutActive))
            LayoutChanged?.Invoke();
    }

    internal void RejectLayout(DiscoverLayoutPage page, Exception? failure)
    {
        if (!_active || !ReferenceEquals(_activeLayout, page) || SelectedSource?.Source is not { } source) return;
        if (!_failedLayouts.Add((source.Id, page.Id))) return;
        _logger.LogWarning("Discovery layout {Route} unavailable ({Kind})", page.Id,
            failure?.GetType().Name ?? "ItemBudget");
        if (failure == null) CaptureViewport();
        ReissueRows();
        UpdateLayoutPlan();
        if (_navigator.Current is { } frame) RestoreRequested?.Invoke(frame);
    }
}
