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
    private int _offset;
    internal event Action? Added;

    internal NativePlaylistPickerViewModel(INativePlaylistPicker picker, string title)
    {
        _picker = picker;
        TrackTitle = title;
        LoadCommand = new AsyncRelayCommand(LoadAsync, CanLoad);
        ConfirmCommand = new AsyncRelayCommand(AddAsync, CanAdd);
    }

    public IAsyncRelayCommand LoadCommand { get; }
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
    public bool CanSelect => _phase == Phase.Ready && Playlists.Count > 0;
    public bool CanRetry => _phase == Phase.Retry;
    public string CloseLabel => _phase == Phase.Finished ? ToolUtils.GetString("DialogClose") : ToolUtils.GetString("CloseButton");

    internal void Start(CancellationToken lifetime)
    {
        _lifetime = lifetime;
        LoadCommand.Execute(null);
    }

    internal async Task DrainAsync()
    {
        if (LoadCommand.ExecutionTask is { } load) await load;
        if (ConfirmCommand.ExecutionTask is { } add) await add;
    }

    private bool CanLoad() => (CanRetry || (_phase == Phase.Ready && Playlists.Count == 0)) && !_lifetime.IsCancellationRequested;
    private bool CanAdd() => CanSelect && (uint)SelectedIndex < (uint)Playlists.Count && !_lifetime.IsCancellationRequested;

    private async Task LoadAsync()
    {
        if (!CanLoad()) return;
        SetPhase(Phase.Loading, ToolUtils.GetString("DiscoverLoading"));
        if (_offset == 0)
        {
            SelectedIndex = -1;
            Playlists.Clear();
            _ids.Clear();
        }
        while (!_lifetime.IsCancellationRequested)
        {
            NativePlaylistPage page;
            try
            {
                page = await _picker.LoadAsync(_offset, _lifetime);
            }
            catch (Exception)
            {
                if (!_lifetime.IsCancellationRequested) SetPhase(Phase.Retry, ToolUtils.GetString("NativePlaylistLoadFailed"));
                return;
            }
            if (_lifetime.IsCancellationRequested) return;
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

            if (!string.IsNullOrWhiteSpace(page.Title)) TrackTitle = page.Title;
            if (!string.IsNullOrWhiteSpace(page.Artist)) TrackArtist = page.Artist;
            foreach (var choice in page.Playlists)
                if (_ids.Add(choice.Id)) Playlists.Add(new(choice.Id, choice.Name));
            if (page.NextOffset is not int next) break;
            // Writable pages may be empty. Follow only a bounded, strictly advancing cursor.
            if (next <= _offset || next > 100000)
            {
                SetPhase(Phase.Finished, ToolUtils.GetString("NativePlaylistLoadFailed"));
                return;
            }
            _offset = next;
        }
        if (_lifetime.IsCancellationRequested) return;
        if (Playlists.Count == 0) SetPhase(Phase.Finished, ToolUtils.GetString("NativePlaylistEmpty"));
        else SetPhase(Phase.Ready, "");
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
        if (_lifetime.IsCancellationRequested) return;
        _offset = 0;
        Finish(state, canRetry: state is "failed" or "blocked" or "expired" or "denied");
        if (state == "added") Added?.Invoke();
    }

    private void Finish(string state, bool canRetry = false) => SetPhase(canRetry ? Phase.Retry : Phase.Finished, state switch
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
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CloseLabel));
        LoadCommand.NotifyCanExecuteChanged();
        ConfirmCommand.NotifyCanExecuteChanged();
    }
}
