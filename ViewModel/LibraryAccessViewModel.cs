using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public sealed partial class LibraryAccessViewModel(MusicDatabaseService database, AppState state, LlmTranslationService llm,
    EditorSessions editors, LyricsLoader loader, SettingsAutomationService settingsAutomation,
    PlaylistAutomationService playlistAutomation, PlaybackAutomationService playbackAutomation, ControlAutomationService controlAutomation,
    FavoritesAutomationService favoritesAutomation,
    VersionsAutomationService versionsAutomation, ShadersAutomationService shadersAutomation,
    MaintenanceAutomationService maintenanceAutomation, ArtistImageService artistImages, ILogger<LibraryAccessViewModel> logger) : ObservableObject
{
    private LibraryAutomationHost? _host;
    private DispatcherQueue? _dispatcher;
    private DispatcherQueueTimer? _expiration;
    private Task _pending = Task.CompletedTask;
    private CancellationToken _lifetime;
    private bool _stopping;
    private int _access;
    private int _queued;
    private ReadPolicy? _configuredPolicy;
    private int _refreshQueued;

    public bool CanChange
    {
        get;
        private set => SetProperty(ref field, value);
    }
    public bool HasError => Error.Length != 0;
    public string Error
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(HasError));
        }
    } = "";
    public int Access
    {
        get => _access;
        set
        {
            if (!CanChange || value is < 0 or > 3 || value == _access) return;
            Queue(value);
        }
    }
    public int AccessIndex
    {
        get => _access is >= 1 and <= 3 ? _access - 1 : -1;
        set
        {
            if (!CanChange || value is < 0 or > 2) return;
            int next = value + 1;
            if (next != _access) Queue(next);
        }
    }

    internal void Start(CancellationToken lifetime)
    {
        _lifetime = lifetime;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        state.Preferences.Lyrics.PropertyChanged += LyricsChanged;
        state.Preferences.General.PropertyChanged += GeneralChanged;
        llm.SettingsChanged += TargetChanged;
        Queue(null);
    }

    private void LyricsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LyricsPreferencesState.LyricsSourceOrder) or
            nameof(LyricsPreferencesState.IsAutoLyricsEnabled) or
            nameof(LyricsPreferencesState.LocalLyricsFormatOrder) or
            nameof(LyricsPreferencesState.AutoSeparateLyricTranslation) or
            nameof(LyricsPreferencesState.IsLyricsPronunciationEnabled) or
            nameof(LyricsPreferencesState.IsMandarinPronunciationEnabled) or
            nameof(LyricsPreferencesState.IsCantonesePronunciationEnabled) or
            nameof(LyricsPreferencesState.IsJapanesePronunciationEnabled) or
            nameof(LyricsPreferencesState.IsKoreanPronunciationEnabled))
            TargetChanged(sender, e);
    }

    private void GeneralChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GeneralPreferencesState.MusicCoverCache) or
            nameof(GeneralPreferencesState.ArtistSplitSymbols) or nameof(GeneralPreferencesState.IsAutoArtistImageEnabled))
            TargetChanged(sender, e);
    }

    private ReadPolicy CurrentPolicy()
    {
        var lyrics = state.Preferences.Lyrics;
        return new(lyrics.LyricsSourceOrder, lyrics.LocalLyricsFormatOrder, lyrics.AutoSeparateLyricTranslation,
            AppData.SystemLanguage, llm.CurrentTargetLanguage ?? "简体中文",
            CacheRoot: state.Preferences.MusicCoverCache ?? "",
            PronunciationEnabled: lyrics.IsLyricsPronunciationEnabled,
            PronunciationLanguages: WinUIMusicPlayer.Services.Lyrics.LyricsLanguagePolicy.FormatEnabledLanguages(
                lyrics.IsMandarinPronunciationEnabled, lyrics.IsCantonesePronunciationEnabled,
                lyrics.IsJapanesePronunciationEnabled, lyrics.IsKoreanPronunciationEnabled),
            ArtistSplitSymbols: state.Preferences.ArtistSplitSymbols, AutoArtistImage: state.Preferences.IsAutoArtistImageEnabled,
            AutoLyrics: lyrics.IsAutoLyricsEnabled);
    }

    private void TargetChanged(object? sender, EventArgs e)
    {
        // 额度和连接测试也会广播 SettingsChanged。仅在读取策略真正变化时切换管道。
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        if (_dispatcher?.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (!_stopping && (_access != 0 || _queued != 0) &&
                (_queued != 0 || _configuredPolicy != CurrentPolicy())) Queue(null);
        }) != true) Interlocked.Exchange(ref _refreshQueued, 0);
    }

    private void Queue(int? requested)
    {
        CanChange = false;
        _queued++;
        _pending = UpdateAsync(_pending, requested);
    }

    private async Task UpdateAsync(Task previous, int? requested)
    {
        await previous;
        try
        {
            var policy = CurrentPolicy();
            if (requested == null && policy == _configuredPolicy &&
                (_access < 2 || _host!.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds())) return;
            if (requested == null && !_stopping && _host != null)
                await _host.WaitForSettingsMutationsAsync(_lifetime);
            _host ??= new(database.GetDbConnection(), LibraryLocation.ForUser(AutomationIdentity.Local), database, editors, PublishAsync, _lifetime,
                (query, _, token) => settingsAutomation.ExecuteAsync(query.Settings!, token),
                playlistAutomation,
                (query, _, token) => query.Playback!.Launch && query.Playback.ExpectedStart != Program.Session?.Start
                    ? Task.FromResult(new Reply("state_conflict"))
                    : playbackAutomation.ExecuteAsync(query.Playback, token),
                favoritesAutomation,
                versionsAutomation,
                (query, grant, token) => shadersAutomation.ExecuteAsync(query.Shaders!, grant, token),
                (query, _, token) => maintenanceAutomation.ExecuteAsync(query.Maintenance!, token), artistImages, maintenanceAutomation,
                runControl: controlAutomation.ExecuteAsync, quitAccepted: controlAutomation.QuitAccepted);
            _access = await Task.Run(() => _host.ConfigureAsync(requested, policy));
            _configuredPolicy = policy;
            _expiration?.Stop();
            if (_access >= 2 && !_stopping)
            {
                long remaining = _host.WriteUntil - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (remaining > 0 && remaining <= 7 * 86400)
                {
                    if (_expiration == null)
                    {
                        _expiration = _dispatcher!.CreateTimer();
                        _expiration.IsRepeating = false;
                        _expiration.Tick += GrantExpired;
                    }
                    _expiration.Interval = TimeSpan.FromSeconds(Math.Max(1, remaining));
                    _expiration.Start();
                }
            }
            Error = "";
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "更新曲库自动化授权失败");
            _access = 0;
            _configuredPolicy = null;
            Error = ToolUtils.GetString("LibraryAccessError");
        }
        finally
        {
            _queued--;
            OnPropertyChanged(nameof(Access));
            OnPropertyChanged(nameof(AccessIndex));
            NotifyMcpChanged();
            CanChange = !_stopping && _queued == 0;
        }
    }

    private void GrantExpired(DispatcherQueueTimer sender, object args)
    {
        if (!_stopping && _access >= 2) Queue(null);
    }

    private async Task PublishAsync(BatchEngine engine)
    {
        await database.PublishLibraryChangesAsync(refreshAllViews: true).ConfigureAwait(false);
        if (engine.ChangedLyrics.Count != 0)
            await _dispatcher!.EnqueueAsync(() =>
            {
                if (!_stopping && state.Playback.DisplayedPlaybackMusic is { } playing && engine.ChangedLyrics.Contains(playing.Id))
                    loader.Load(playing);
            }).ConfigureAwait(false);
    }

    internal async Task StopAsync()
    {
        _stopping = true;
        CanChange = false;
        if (_expiration != null)
        {
            _expiration.Stop();
            _expiration.Tick -= GrantExpired;
        }
        state.Preferences.Lyrics.PropertyChanged -= LyricsChanged;
        state.Preferences.General.PropertyChanged -= GeneralChanged;
        llm.SettingsChanged -= TargetChanged;
        try { await _pending; }
        finally
        {
            // 只排空实际发出的读写，停止管道。
            await (_host?.StopAsync() ?? Task.CompletedTask);
        }
    }
}
