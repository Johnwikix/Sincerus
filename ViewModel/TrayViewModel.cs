using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.ComponentModel;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View;

namespace WinUIMusicPlayer.ViewModel;

public sealed class TrayViewModel : ObservableObject, IDisposable
{
    private readonly AppLifecycle _lifecycle;
    private Music? _trackedMusic;
    public AppViewModel State { get; }
    public DesktopLyricsViewModel DesktopLyrics { get; }
    public PlaybackCommands Playback { get; }
    public bool IsReady => _lifecycle.IsReady;
    public bool IsCurrentFavorite => State.DisplayedPlaybackMusic?.IsFavorite == true;
    public IRelayCommand ShowWindowCommand { get; }
    public IAsyncRelayCommand ExitCommand { get; }
    public IRelayCommand OpenSettingsCommand { get; }
    public IRelayCommand ShowPlayingDetailCommand { get; }
    public IRelayCommand ToggleFavoriteCommand { get; }
    public IRelayCommand ToggleDesktopLyricsCommand { get; }
    public IRelayCommand ToggleDesktopLyricsKaraokeCommand { get; }
    public IRelayCommand ToggleDesktopLyricsLockCommand { get; }
    public IRelayCommand ResetDesktopLyricsBoundsCommand { get; }
    public IRelayCommand<string> SetDesktopLyricsModeCommand { get; }

    public TrayViewModel(AppLifecycle lifecycle, AppViewModel state, DesktopLyricsViewModel lyrics, PlaybackCommands playback, ShellService shell)
    {
        _lifecycle = lifecycle; State = state; DesktopLyrics = lyrics; Playback = playback;
        ShowWindowCommand = new RelayCommand(shell.ShowMainWindow);
        ExitCommand = new AsyncRelayCommand(App.Current_Exit);
        OpenSettingsCommand = ReadyCommand(() => { shell.ShowMainWindow(); App.Services.GetRequiredService<MainPage>().NavigateToSettingsPage(); });
        ShowPlayingDetailCommand = ReadyCommand(() => { shell.ShowMainWindow(); App.Services.GetRequiredService<MainPage>().NavigateToPlayingDetailPage(); });
        ToggleFavoriteCommand = new RelayCommand(ToggleFavorite, CanToggleFavorite);
        ToggleDesktopLyricsCommand = ReadyCommand(() => lyrics.IsEnabled = !lyrics.IsEnabled);
        ToggleDesktopLyricsKaraokeCommand = ReadyCommand(() => lyrics.IsKaraokeEnabled = !lyrics.IsKaraokeEnabled);
        ToggleDesktopLyricsLockCommand = ReadyCommand(() => lyrics.IsLocked = !lyrics.IsLocked);
        ResetDesktopLyricsBoundsCommand = ReadyCommand(DesktopLyricsManager.ResetWindowBounds);
        SetDesktopLyricsModeCommand = new RelayCommand<string>(SetDesktopLyricsMode, mode => IsReady);
        State.PropertyChanged += StatePropertyChanged;
        TrackDisplayedMusic(State.DisplayedPlaybackMusic);
        lifecycle.Changed += LifecycleChanged;
    }

    private bool CanToggleFavorite()
        => IsReady && State.DisplayedPlaybackMusic is { } music && !(music.IsMissing && music.Id <= 0)
            && music.UpdateFavouriteCommand.CanExecute(music);

    private void ToggleFavorite()
    {
        if (!CanToggleFavorite() || State.DisplayedPlaybackMusic is not { } music) return;
        music.UpdateFavouriteCommand.Execute(music);
    }

    private void StatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(AppViewModel.DisplayedPlaybackMusic))
        {
            TrackDisplayedMusic(State.DisplayedPlaybackMusic);
            OnPropertyChanged(nameof(IsCurrentFavorite));
            ToggleFavoriteCommand.NotifyCanExecuteChanged();
        }
    }

    private void TrackDisplayedMusic(Music? music)
    {
        if (ReferenceEquals(_trackedMusic, music)) return;
        if (_trackedMusic is not null) _trackedMusic.PropertyChanged -= TrackedMusicPropertyChanged;
        _trackedMusic = music;
        if (_trackedMusic is not null) _trackedMusic.PropertyChanged += TrackedMusicPropertyChanged;
    }

    private void TrackedMusicPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(Music.IsFavorite))
            OnPropertyChanged(nameof(IsCurrentFavorite));
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(Music.IsMissing))
            ToggleFavoriteCommand.NotifyCanExecuteChanged();
    }

    private void SetDesktopLyricsMode(string? mode)
    {
        if (!IsReady || !Enum.TryParse(mode, ignoreCase: true, out DesktopLyricsMode parsed) ||
            parsed is not (DesktopLyricsMode.Floating or DesktopLyricsMode.Taskbar)) return;
        DesktopLyrics.Mode = parsed;
    }
    private RelayCommand ReadyCommand(Action action) => new(() => { if (IsReady) action(); }, () => IsReady);
    private void LifecycleChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(IsReady));
        OpenSettingsCommand.NotifyCanExecuteChanged(); ShowPlayingDetailCommand.NotifyCanExecuteChanged();
        ToggleFavoriteCommand.NotifyCanExecuteChanged();
        ToggleDesktopLyricsCommand.NotifyCanExecuteChanged(); ToggleDesktopLyricsKaraokeCommand.NotifyCanExecuteChanged();
        ToggleDesktopLyricsLockCommand.NotifyCanExecuteChanged(); ResetDesktopLyricsBoundsCommand.NotifyCanExecuteChanged();
        SetDesktopLyricsModeCommand.NotifyCanExecuteChanged();
    }
    public void Dispose()
    {
        _lifecycle.Changed -= LifecycleChanged;
        State.PropertyChanged -= StatePropertyChanged;
        TrackDisplayedMusic(null);
    }
}
