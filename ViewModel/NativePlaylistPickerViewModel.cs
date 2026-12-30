using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public sealed record NativePlaylistItem(string Id, string Name);

public sealed class NativePlaylistPickerViewModel : ObservableObject
{
    private enum Phase { Ready, Loading, Retry, Saving, Finished }

    private readonly INativePlaylistPicker _picker;
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private CancellationToken _lifetime;
    private Phase _phase;
    private int? _nextOffset = 0;

    internal NativePlaylistPickerViewModel(INativePlaylistPicker picker, string title)
    {
        _picker = picker;
        TrackTitle = title;
        LoadMoreCommand = new AsyncRelayCommand(LoadAsync, CanLoad);
        ConfirmCommand = new AsyncRelayCommand(AddAsync, CanAdd);
    }

    public IAsyncRelayCommand LoadMoreCommand { get; }
    public IAsyncRelayCommand ConfirmCommand { get; }
    public ObservableCollection<NativePlaylistItem> Playlists { get; } = [];
    public string TrackTitle { get; private set => SetProperty(ref field, value); }
    public string TrackArtist { get; private set => SetProperty(ref field, value); } = "";
    public string Status { get; private set => SetProperty(ref field, value); } = "";
    public int SelectedIndex
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) ConfirmCommand.NotifyCanExecuteChanged();
        }
    } = -1;

    public bool CanClose => _phase != Phase.Saving;
    public bool CanSelect => _phase is Phase.Ready or Phase.Retry;
    public bool HasPlaylists => Playlists.Count > 0;
    public bool ShowMore => _nextOffset.HasValue && _phase is not (Phase.Saving or Phase.Finished);
    public string MoreLabel => _phase == Phase.Retry ? ToolUtils.GetString("DiscoverRetry") : ToolUtils.GetString("DiscoverViewMore");
    public string CloseLabel => _phase == Phase.Finished ? ToolUtils.GetString("DialogClose") : ToolUtils.GetString("CloseButton");

    internal void Start(CancellationToken lifetime)
    {
        _lifetime = lifetime;
        LoadMoreCommand.Execute(null);
    }

    internal async Task DrainAsync()
    {
        if (LoadMoreCommand.ExecutionTask is { } load) await load;
        if (ConfirmCommand.ExecutionTask is { } add) await add;
    }

    private bool CanLoad() => CanSelect && ShowMore && !_lifetime.IsCancellationRequested;
    private bool CanAdd() => CanSelect && (uint)SelectedIndex < (uint)Playlists.Count && !_lifetime.IsCancellationRequested;

    private async Task LoadAsync()
    {
        if (!CanLoad() || _nextOffset is not int offset) return;
        SetPhase(Phase.Loading, ToolUtils.GetString("DiscoverLoading"));
        NativePlaylistPage page;
        try
        {
            page = await _picker.LoadAsync(offset, _lifetime);
        }
        catch (Exception)
        {
            if (!_lifetime.IsCancellationRequested) SetPhase(Phase.Retry, ToolUtils.GetString("NativePlaylistLoadFailed"));
            return;
        }

        if (_lifetime.IsCancellationRequested) return;
        if (!string.IsNullOrWhiteSpace(page.Title)) TrackTitle = page.Title;
        if (!string.IsNullOrWhiteSpace(page.Artist)) TrackArtist = page.Artist;
        if (page.State == "failed")
        {
            SetPhase(Phase.Retry, ToolUtils.GetString("NativePlaylistLoadFailed"));
            return;
        }
        if (page.State != "ready")
        {
            Finish(page.State);
            return;
        }

        foreach (var choice in page.Playlists)
            if (_ids.Add(choice.Id)) Playlists.Add(new(choice.Id, choice.Name));
        _nextOffset = page.NextOffset > offset ? page.NextOffset : null;
        if (!HasPlaylists && !_nextOffset.HasValue)
            SetPhase(Phase.Finished, ToolUtils.GetString("NativePlaylistEmpty"));
        else
            SetPhase(Phase.Ready, "");
    }

    private async Task AddAsync()
    {
        if (!CanAdd()) return;
        string id = Playlists[SelectedIndex].Id;
        SetPhase(Phase.Saving, ToolUtils.GetString("NativePlaylistSaving"));
        string state;
        try
        {
            state = await _picker.AddAsync(id, _lifetime);
        }
        catch (Exception)
        {
            // The server may have committed the write before the response was lost.
            state = "unknown";
        }
        if (!_lifetime.IsCancellationRequested) Finish(state);
    }

    private void Finish(string state) => SetPhase(Phase.Finished, state switch
    {
        "added" => ToolUtils.GetString("NativePlaylistAdded"),
        "duplicate" => ToolUtils.GetString("NativePlaylistDuplicate"),
        "expired" => ToolUtils.GetString("NativePlaylistExpired"),
        "blocked" => ToolUtils.GetString("NativePlaylistBlocked"),
        "denied" => ToolUtils.GetString("NativePlaylistDenied"),
        "failed" => ToolUtils.GetString("NativePlaylistFailed"),
        _ => ToolUtils.GetString("NativePlaylistUnknown")
    });

    private void SetPhase(Phase phase, string message)
    {
        _phase = phase;
        Status = message;
        OnPropertyChanged(nameof(CanClose));
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(HasPlaylists));
        OnPropertyChanged(nameof(ShowMore));
        OnPropertyChanged(nameof(MoreLabel));
        OnPropertyChanged(nameof(CloseLabel));
        LoadMoreCommand.NotifyCanExecuteChanged();
        ConfirmCommand.NotifyCanExecuteChanged();
    }
}
