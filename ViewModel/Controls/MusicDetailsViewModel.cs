using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows.Input;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

/// <summary>拥有歌曲详情及按版本保留的编辑会话，不复制播放和收藏状态。</summary>
public sealed class MusicDetailsViewModel : ObservableObject
{
    private sealed record VersionSession(MusicDetailsEditorViewModel Editor, SpectrogramViewModel Spectrogram);
    private readonly AppViewModel _app;
    private readonly MusicDatabaseService _database;
    private readonly EditorSessions _sessions;
    private readonly ILogger _logger;
    private readonly IMusicDetailsEditorFactory? _factory;
    private readonly MusicVersionDialogs? _dialogs;
    private readonly Dictionary<int, VersionSession> _versionSessions = [];
    private IDisposable? _session;
    private Task _versionsTask = Task.CompletedTask, _mutationTask = Task.CompletedTask;
    private Task? _stopTask;
    private bool _started, _closing, _reloadRequested;
    private MusicVersionItem? _selectedVersion;
    private readonly List<MusicVersionItem> _allVersions = [];
    private bool _showUnavailableVersions;
    private bool _allUnavailable;
    private MusicDetailsRequest? _playbackRequest;
    /// <summary>获取当前版本编辑器，其他版本草稿仍由会话保留。</summary>
    public MusicDetailsEditorViewModel Editor { get; private set => SetProperty(ref field, value); }
    /// <summary>获取当前版本频谱。</summary>
    public SpectrogramViewModel Spectrogram { get; private set => SetProperty(ref field, value); }
    /// <summary>获取当前查看文件。</summary>
    public Music Music => Editor.Music;
    /// <summary>获取推荐原因。</summary>
    public string Reason { get; }
    /// <summary>曲库详情可以查看和管理同组版本；文件详情始终使用打开的文件。</summary>
    public bool ShowVersions { get; }
    /// <summary>获取播放当前版本命令。</summary>
    public ICommand PlayCommand { get; }
    /// <summary>获取加入当前队列的命令。</summary>
    public ICommand QueueCommand { get; }
    /// <summary>获取包含原出现项上下文的精确版本请求。</summary>
    public object? PlayParameter { get; private set => SetProperty(ref field, value); }
    /// <summary>获取可查看版本。</summary>
    public ObservableCollection<MusicVersionItem> Versions { get; } = [];
    /// <summary>获取或设置查看版本，不改变实际播放和首选。</summary>
    public bool HasUnavailableVersions { get; private set => SetProperty(ref field, value); }
    public bool ShowUnavailableVersions
    {
        get => _showUnavailableVersions;
        set
        {
            if (_closing || !SetProperty(ref _showUnavailableVersions, value) || _allVersions.Count == 0) return;
            ApplyVersionFilter(_selectedVersion);
            RefreshVersionStatus();
        }
    }

    public MusicVersionItem? SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (!ShowVersions || value is null || _closing || value == _selectedVersion) return;
            ShowVersion(value);
        }
    }
    /// <summary>获取是否正在执行版本操作。</summary>
    public bool IsVersionBusy { get; private set { if (SetProperty(ref field, value)) NotifyVersionCommands(); } }
    /// <summary>获取选版模式说明。</summary>
    public string VersionSummary { get; private set => SetProperty(ref field, value); } = "";
    /// <summary>获取版本操作反馈。</summary>
    public string VersionMessage { get; private set => SetProperty(ref field, value); } = "";
    /// <summary>解释有草稿时暂不能合并、拆分或撤销。</summary>
    public string VersionDraftHint
    {
        get
        {
            foreach (var session in _versionSessions.Values)
                if (session.Editor.HasChanges) return ToolUtils.GetString("SongVersionsDraftHint");
            return "";
        }
    }
    /// <summary>获取手动首选命令。</summary>
    public IAsyncRelayCommand SetPreferredCommand { get; }
    /// <summary>获取自动选版命令。</summary>
    public IAsyncRelayCommand UseAutomaticCommand { get; }
    /// <summary>获取关联候选命令。</summary>
    public IAsyncRelayCommand LinkVersionCommand { get; }
    /// <summary>获取拆出命令。</summary>
    public IAsyncRelayCommand SplitVersionCommand { get; }
    /// <summary>获取移除当前缺失版本的命令。</summary>
    public IAsyncRelayCommand RemoveMissingVersionCommand { get; }
    /// <summary>获取有条件撤销命令。</summary>
    public IAsyncRelayCommand UndoVersionCommand { get; }
    /// <summary>获取恢复共享歌词命令。</summary>
    public IAsyncRelayCommand UseSharedLyricsCommand { get; }
    /// <summary>将当前查看的版本交给宿主选择器。</summary>
    public IAsyncRelayCommand<Music> SavePlaylistCommand { get; }
    /// <summary>获取歌单命令错误。</summary>
    public string ErrorMessage { get; private set => SetProperty(ref field, value); } = "";
    /// <summary>在当前版本已接受后台保存、文件保存成功或歌曲已不存在时请求宿主结束详情。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>初始化详情，Start 后才读取文件及注册退出屏障。</summary>
    public MusicDetailsViewModel(MusicDetailsEditorViewModel editor, AppViewModel app,
        MusicDatabaseService database, EditorSessions sessions, ILogger logger,
        ICommand playCommand, object? playParameter, SpectrogramViewModel spectrogram, string reason = "",
        IMusicDetailsEditorFactory? factory = null, MusicVersionDialogs? dialogs = null)
    {
        Editor = editor;
        Spectrogram = spectrogram;
        _app = app;
        _database = database;
        _sessions = sessions;
        _logger = logger;
        _factory = factory;
        _dialogs = dialogs;
        PlayCommand = playCommand;
        _playbackRequest = playParameter as MusicDetailsRequest;
        ShowVersions = _playbackRequest?.IsFileDetails != true;
        PlayParameter = ShowVersions ? playParameter : _playbackRequest! with { ExactVersion = true };
        QueueCommand = ShowVersions ? editor.Music.AddMusicToCurrentPlayListCommand : new RelayCommand<Music>(music =>
        {
            if (!_closing && _app.CanPublishState && ReferenceEquals(music, Music))
                _app.AddMusicToCurrentPlayList(Music, exactFiles: true, sourceScope: Music.SourceId);
        });
        Reason = reason;
        _versionSessions.Add(editor.Music.Id, new(editor, spectrogram));
        SavePlaylistCommand = new AsyncRelayCommand<Music>((music, token) =>
            CanSave(music) ? MusicCommands.SaveToPlaylistAsync(new[] { music! }, !ShowVersions, token) : Task.CompletedTask, CanSave);
        SetPreferredCommand = new AsyncRelayCommand(() => SetPreferenceAsync(automatic: false), CanManage);
        UseAutomaticCommand = new AsyncRelayCommand(() => SetPreferenceAsync(automatic: true), CanManage);
        LinkVersionCommand = new AsyncRelayCommand(() => MutateAsync(LinkAsync), () => CanRestructure() && _dialogs is not null);
        SplitVersionCommand = new AsyncRelayCommand(() => MutateAsync(SplitAsync), () => CanRestructure() && _allVersions.Count > 1);
        RemoveMissingVersionCommand = new AsyncRelayCommand(RemoveMissingAsync, CanRemoveMissing);
        UndoVersionCommand = new AsyncRelayCommand(() => MutateAsync(UndoAsync), CanRestructure);
        UseSharedLyricsCommand = new AsyncRelayCommand(() => MutateAsync(() => _database.Versions.UseSharedLyricsAsync(Music.Id)),
            () => CanManage() && Music.HasVersionLyrics && !Editor.Lyrics.HasChanges);
    }

    /// <summary>开始当前编辑器和版本列表读取。</summary>
    public void Start()
    {
        if (_started || _closing) return;
        _started = true;
        _session = _sessions.Attach(StopAsync);
        Editor.Saved += EditorSaved;
        ObserveEditor(Editor);
        _app.SongsSourceChanged += LibraryChanged;
        _app.VersionAvailabilityChanged += LibraryChanged;
        _app.SharedFavoriteChanged += SharedFavoriteChanged;
        _app.PropertyChanged += AppChanged;
        Editor.Start();
        if (ShowVersions) LibraryChanged();
    }
    private bool CanManage() => ShowVersions && !_closing && !IsVersionBusy && Music.Id > 0 && _database.Versions is not null;
    private bool CanRestructure()
    {
        if (!CanManage()) return false;
        foreach (var session in _versionSessions.Values)
            if (session.Editor.HasChanges || session.Editor.IsBusy) return false;
        return true;
    }
    private void ObserveEditor(MusicDetailsEditorViewModel editor)
    {
        editor.CloseRequested += EditorCloseRequested;
        if (!ShowVersions) return;
        editor.PropertyChanged += DraftChanged;
        editor.Metadata.Draft.PropertyChanged += DraftChanged;
        editor.Lyrics.PropertyChanged += DraftChanged;
    }
    private void DraftChanged(object? sender, PropertyChangedEventArgs args)
    {
        // A newly selected editor must finish resolving its lyric source before sharing a draft.
        if (!_closing && args.PropertyName == nameof(MusicDetailsEditorViewModel.IsLoading) &&
            sender is MusicDetailsEditorViewModel { IsLoading: false, LoadFailed: false } loaded)
        {
            foreach (var session in _versionSessions.Values)
            {
                var sibling = session.Editor;
                if (sibling == loaded || sibling.IsBusy || sibling.LoadFailed ||
                    sibling.Lyrics.DocumentOwnerId != loaded.Lyrics.DocumentOwnerId) continue;
                loaded.Lyrics.ShareDraftWith(sibling.Lyrics);
                if (loaded.Lyrics.HasChanges) break;
            }
        }
        NotifyVersionCommands();
    }
    private void NotifyVersionCommands()
    {
        OnPropertyChanged(nameof(VersionDraftHint));
        SetPreferredCommand.NotifyCanExecuteChanged();
        UseAutomaticCommand.NotifyCanExecuteChanged();
        LinkVersionCommand.NotifyCanExecuteChanged();
        SplitVersionCommand.NotifyCanExecuteChanged();
        RemoveMissingVersionCommand.NotifyCanExecuteChanged();
        UndoVersionCommand.NotifyCanExecuteChanged();
        UseSharedLyricsCommand.NotifyCanExecuteChanged();
    }
    private void ShowVersion(MusicVersionItem row)
    {
        if (!SetProperty(ref _selectedVersion, row, nameof(SelectedVersion))) return;
        Music music = row.Music;
        if (!_versionSessions.TryGetValue(music.Id, out var session))
        {
            if (_factory is null) return;
            var editor = _factory.Create(music);
            session = new(editor, _factory.CreateSpectrogram(music));
            _versionSessions.Add(music.Id, session);
            editor.Saved += EditorSaved;
            ObserveEditor(editor);
        }
        if (!ReferenceEquals(Editor, session.Editor))
        {
            Spectrogram.SetActive(false);
            session.Editor.Lyrics.ShareDraftWith(Editor.Lyrics);
            Editor = session.Editor;
            Spectrogram = session.Spectrogram;
            OnPropertyChanged(nameof(Music));
            session.Editor.Start();
        }
        if (_playbackRequest is not null) PlayParameter = _playbackRequest with { Music = Music, ExactVersion = true };
        NotifyVersionCommands();
    }
    private async Task ReloadVersionsAsync(bool chooseAutomatic = false)
    {
        try
        {
            int selected = Music.Id;
            var versions = selected > 0 && _database.Versions is not null
                ? await _database.Versions.GetVersionsAsync(selected) : new List<Music> { Music };
            if (_closing) return;
            selected = Music.Id;
            _allVersions.Clear();
            if (versions.Count == 0)
            {
                Versions.Clear();
                CloseRequested?.Invoke(this, EventArgs.Empty);
                return;
            }
            MusicVersionItem? choice = null;
            List<LyricsEditorViewModel> documentsToReload = [];
            foreach (var version in versions)
            {
                Music item = _app.FindById(version.Id) ?? version;
                version.IsRemoteCached = item.IsRemoteCached;
                version.IsRemoteOffline = item.IsRemoteOffline;
                version.IsSourceDisabled = item.IsSourceDisabled;
                if (_versionSessions.TryGetValue(version.Id, out var existing))
                {
                    ApplyRefreshedFile(existing.Editor, version);
                    item = existing.Editor.Music;
                    int expectedOwner = version.HasVersionLyrics ? -version.Id : version.SongId;
                    if (existing.Editor.Lyrics.DocumentOwnerId != 0 &&
                        (existing.Editor.Lyrics.DocumentOwnerId != expectedOwner || !existing.Editor.Lyrics.HasChanges))
                        documentsToReload.Add(existing.Editor.Lyrics);
                }
                else item.IsMissing = version.IsMissing;
                var row = new MusicVersionItem(item);
                _allVersions.Add(row);
                if (version.Id == selected) choice = row;
            }
            bool unavailable = _allVersions.Exists(static row => !row.Music.IsPlayable);
            _allUnavailable = unavailable && !_allVersions.Exists(static row => row.Music.IsPlayable);
            HasUnavailableVersions = unavailable && (!_allUnavailable || _allVersions.Count > 1);
            bool inspect = choice?.Music.IsPlayable == false && _selectedVersion is null && _playbackRequest?.ExactVersion == true;
            SetProperty(ref _showUnavailableVersions, HasUnavailableVersions && (inspect || _showUnavailableVersions), nameof(ShowUnavailableVersions));
            ApplyVersionFilter(chooseAutomatic ? null : choice);
            foreach (var lyrics in documentsToReload)
            {
                if (_closing) return;
                await lyrics.ReloadIfUnchangedAsync();
            }
            RefreshVersionStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!_closing) ReportVersionError(exception); }
    }
    private void ApplyVersionFilter(MusicVersionItem? choice)
    {
        if (choice == null || !choice.Music.IsPlayable && !ShowUnavailableVersions && !_allUnavailable)
        {
            var candidates = new List<Music>(_allVersions.Count);
            foreach (var row in _allVersions)
                if (_allUnavailable || row.Music.IsPlayable) candidates.Add(row.Music);
            var best = SongVersionPolicy.Order(candidates, candidates[0].SongPreferredMusicId)[0];
            foreach (var row in _allVersions)
                if (row.Music == best) { choice = row; break; }
        }

        // Keep drafts and the user's preferred version even when only a fallback can be displayed.
        Versions.Clear();
        foreach (var row in _allVersions)
            if (ShowUnavailableVersions || row.Music.IsPlayable || row == choice) Versions.Add(row);
        if (choice == _selectedVersion) OnPropertyChanged(nameof(SelectedVersion));
        else ShowVersion(choice!);
    }

    private static void ApplyRefreshedFile(MusicDetailsEditorViewModel editor, Music latest)
    {
        editor.Metadata.ApplyReloaded(latest);
        var music = editor.Music;
        music.SongId = latest.SongId;
        music.SongPreferredMusicId = latest.SongPreferredMusicId;
        music.HasVersionLyrics = latest.HasVersionLyrics;
        music.IsFavorite = latest.IsFavorite;
        music.IsRemoteCached = latest.IsRemoteCached;
        music.IsRemoteOffline = latest.IsRemoteOffline;
        music.IsSourceDisabled = latest.IsSourceDisabled;
        music.IsMissing = latest.IsMissing;
    }
    private void RefreshVersionStatus()
    {
        foreach (var row in Versions) row.Refresh(Music.SongPreferredMusicId, _app.CurrentPlayingMusic?.Id ?? 0);
        VersionSummary = ToolUtils.GetString(_allUnavailable ? "SongVersionsNoneAvailable" :
            Music.SongPreferredMusicId is null ? "SongVersionsAuto" : "SongVersionsManual");
        NotifyVersionCommands();
    }
    private Task SetPreferenceAsync(bool automatic)
    {
        int id = Music.Id;
        return MutateAsync(() => _database.Versions.SetPreferredAsync(id, automatic ? null : id), id, automatic);
    }
    private Task MutateAsync(Func<Task> action, int? versionStateId = null, bool chooseAutomatic = false)
        => !CanManage() ? Task.CompletedTask : _mutationTask = MutateCoreAsync(action, versionStateId, chooseAutomatic);
    private async Task MutateCoreAsync(Func<Task> action, int? versionStateId, bool chooseAutomatic)
    {
        IsVersionBusy = true;
        VersionMessage = "";
        try
        {
            await action();
            await _versionsTask;
            if (versionStateId is int id)
                await _database.PublishVersionStateAsync(id);
            else
                await _app.RefreshLibraryChangesAsync();
            if (_closing) return;
            _reloadRequested = false;
            await ReloadVersionsAsync(chooseAutomatic);
            if (_closing || Versions.Count == 0) return;
            await Editor.Lyrics.ReloadIfUnchangedAsync();
            if (!_closing) VersionMessage = ToolUtils.GetString("SongVersionsSaved");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!_closing) ReportVersionError(exception); }
        finally
        {
            IsVersionBusy = false;
            if (_reloadRequested) LibraryChanged();
        }
    }
    private async Task LinkAsync()
    {
        var candidates = await _database.Versions.GetCandidatesAsync(Music);
        if (candidates.Count == 0) throw new InvalidOperationException("SongVersionsNoCandidates");
        var selected = await _dialogs!.ChooseAsync(candidates);
        if (selected is null || _closing) throw new OperationCanceledException();
        var preview = await _database.Versions.PreviewMergeAsync(Music.Id, selected.Id, _database.Lyrics);
        var versions = await _database.Versions.GetVersionsAsync(Music.Id);
        versions.AddRange(await _database.Versions.GetVersionsAsync(selected.Id));
        var decision = await _dialogs.ConfirmAsync(preview, versions);
        if (decision is null || _closing) throw new OperationCanceledException();
        using var lease = await LibraryOperationGate.EnterAsync();
        await _database.Versions.MergeAsync(preview, decision.LyricsSongId, decision.CollapseDuplicates);
    }
    private async Task UndoAsync()
    {
        int songId = Music.SongId;
        using var lease = await LibraryOperationGate.EnterAsync();
        int operationId = await _database.Versions.GetLastOperationIdAsync(songId);
        if (operationId == 0) throw new InvalidOperationException("SongVersionsNoOperation");
        await _database.Versions.UndoAsync(operationId);
    }
    private bool CanRemoveMissing() => SelectedVersion?.Music.IsMissing == true && CanRestructure();
    private Task RemoveMissingAsync()
    {
        if (!CanRemoveMissing()) return Task.CompletedTask;
        int musicId = SelectedVersion!.Music.Id;
        return MutateAsync(async () =>
        {
            using var lease = await LibraryOperationGate.EnterAsync();
            await _database.Versions.RemoveMissingVersionAsync(musicId);
        }, musicId);
    }
    private async Task SplitAsync()
    {
        using var lease = await LibraryOperationGate.EnterAsync();
        await _database.Versions.SplitAsync(Music.Id, _database.Lyrics);
    }
    private void ReportVersionError(Exception exception)
    {
        _logger.LogError(exception, "歌曲版本操作失败");
        VersionMessage = exception.Message.StartsWith("SongVersions", StringComparison.Ordinal)
            ? ToolUtils.GetString(exception.Message) : ToolUtils.GetString("SongVersionsConflict");
    }
    private void EditorSaved(object? sender, EventArgs args)
    {
        if (_closing) return;
        if (ShowVersions) VersionMessage = ToolUtils.GetString("SongVersionsSaved");
        if (_app.DisplayedPlaybackMusic is { } displayed && displayed.SongId == Music.SongId) _app.LoadLyricsToUI(displayed);
        EditorCloseRequested(sender, args);
    }
    private void EditorCloseRequested(object? sender, EventArgs args)
    {
        if (!_closing && ReferenceEquals(sender, Editor)) CloseRequested?.Invoke(this, EventArgs.Empty);
    }
    private void LibraryChanged()
    {
        if (_closing) return;
        _reloadRequested = true;
        if (!IsVersionBusy && _versionsTask.IsCompleted) _versionsTask = ReloadPendingVersionsAsync();
    }
    private async Task ReloadPendingVersionsAsync()
    {
        while (_reloadRequested && !_closing && !IsVersionBusy)
        {
            _reloadRequested = false;
            if (ShowVersions) await ReloadVersionsAsync();
            else await RefreshFileDetailsAsync();
        }
    }
    private async Task RefreshFileDetailsAsync()
    {
        try
        {
            if (Music.Id <= 0) return;
            if (_app.FindById(Music.Id) is not { IsDetached: false } latest)
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            ApplyRefreshedFile(Editor, latest);
            var lyrics = Editor.Lyrics;
            int expectedOwner = latest.HasVersionLyrics ? -latest.Id : latest.SongId;
            if (lyrics.DocumentOwnerId != 0 && lyrics.DocumentOwnerId != expectedOwner)
                await lyrics.ReloadIfUnchangedAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!_closing) _logger.LogError(exception, "刷新文件详情失败"); }
    }
    private void SharedFavoriteChanged()
    {
        if (_closing) return;
        foreach (var session in _versionSessions.Values)
            if (_app.FindById(session.Editor.Music.Id) is { } current)
            {
                session.Editor.Music.IsFavorite = current.IsFavorite;
                session.Editor.Music.Order = current.Order;
            }
    }
    private void AppChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_closing) return;
        if (args.PropertyName is nameof(AppViewModel.IsPlaybackEngineReady) or nameof(AppViewModel.IsInitialized))
            (PlayCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        if (args.PropertyName == nameof(AppViewModel.IsInitialized)) SavePlaylistCommand.NotifyCanExecuteChanged();
        if (ShowVersions && args.PropertyName == nameof(AppViewModel.CurrentPlayingMusic)) RefreshVersionStatus();
    }
    private bool CanSave(Music? music)
        => !_closing && _app.CanPublishState && ReferenceEquals(music, Music) && MusicCommands.CanSaveToPlaylist(music);

    public void SetPlaybackParameter(MusicDetailsRequest request)
    {
        if (_closing) return;
        _playbackRequest = request;
        if (ShowVersions)
            foreach (var row in _allVersions)
            {
                if (row.Music.Id != request.Music.Id) continue;
                if (!row.Music.IsPlayable && HasUnavailableVersions) ShowUnavailableVersions = true;
                SelectedVersion = row;
                break;
            }
        PlayParameter = request with { Music = Music, ExactVersion = true };
    }
    /// <summary>停止所有版本订阅，已接受写入仍由 StopAsync 等待。</summary>
    public void BeginClose()
    {
        if (_closing) return;
        _closing = true;
        _dialogs?.Cancel();
        _app.SongsSourceChanged -= LibraryChanged;
        _app.VersionAvailabilityChanged -= LibraryChanged;
        _app.SharedFavoriteChanged -= SharedFavoriteChanged;
        _app.PropertyChanged -= AppChanged;
        foreach (var session in _versionSessions.Values)
        {
            session.Editor.Saved -= EditorSaved;
            session.Editor.CloseRequested -= EditorCloseRequested;
            session.Editor.PropertyChanged -= DraftChanged;
            session.Editor.Metadata.Draft.PropertyChanged -= DraftChanged;
            session.Editor.Lyrics.PropertyChanged -= DraftChanged;
            session.Editor.BeginClose();
            session.Spectrogram.BeginClose();
        }
        CloseRequested = null;
        SavePlaylistCommand.Cancel();
        SavePlaylistCommand.NotifyCanExecuteChanged();
        NotifyVersionCommands();
    }
    /// <summary>等待全部在途任务后释放退出屏障。</summary>
    public Task StopAsync() => _stopTask ??= StopCoreAsync();
    private async Task StopCoreAsync()
    {
        BeginClose();
        List<Task> pending = [_versionsTask, _mutationTask];
        if (SavePlaylistCommand.ExecutionTask is { } save) pending.Add(save);
        foreach (var session in _versionSessions.Values)
        {
            pending.Add(session.Editor.StopAsync());
            pending.Add(session.Spectrogram.StopAsync());
        }
        try { await Task.WhenAll(pending); }
        catch (Exception exception) { _logger.LogError(exception, "结束歌曲详情会话失败"); }
        finally
        {
            PlayParameter = null;
            _allVersions.Clear();
            Versions.Clear();
            _versionSessions.Clear();
            _session?.Dispose();
            _session = null;
        }
    }
}
