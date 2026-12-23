using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

/// <summary>歌词编辑页当前展示原词的来源类型。</summary>
public enum LyricsOriginalSourceKind
{
    None,
    LocalFile,
    Database,
    Embedded,
    OnlineCache,
    FeiNiuCache,
    Cli,
    Cleared,
    Instrumental,
    ManualEdit,
    OnlineRefresh,
    EmbeddedRead,
    LegacyRestore
}

/// <summary>歌词编辑页当前展示译文的来源类型。</summary>
public enum LyricsTranslationSourceKind
{
    None,
    LocalFile,
    Database,
    Embedded,
    OnlineCache,
    FeiNiuCache,
    Cli,
    LlmCache,
    ManualEdit,
    LlmManual,
    OnlineRefresh,
    EmbeddedRead,
    LegacyRestore
}

/// <summary>歌词编辑页当前展示发音的来源类型。</summary>
public enum LyricsPronunciationSourceKind
{
    None,
    LocalFile,
    Database,
    Embedded,
    OnlineCache,
    FeiNiuCache,
    Cli,
    LocalGenerated,
    ManualEdit,
    OnlineRefresh,
    EmbeddedRead,
    LegacyRestore
}

/// <summary>Editor owns its draft, commands, and UI notification; parsing and matching live in LyricsEditorCoordinator.</summary>
public sealed class LyricsEditorViewModel : ObservableObject, IDisposable
{
    private readonly Music _music;
    private readonly MusicDatabaseService _database;
    private readonly LyricsParser _parser;
    private readonly LyricsOnlineSearch _online;
    private readonly ApplicationTasks _tasks;
    private readonly ILlmTranslationService? _llm;
    private readonly Func<LyricsDocument, double, CancellationToken, Task<string?>>? _generatePronunciation;
    private readonly SynchronizationContext? _syncContext = SynchronizationContext.Current;
    private readonly CancellationTokenSource _closed = new();
    private LyricsEditDraft _draft = new();
    private LyricsDocument _persistedDocument { get => _draft.PersistedDocument; set => _draft.PersistedDocument = value; }
    private LyricsDocument _baselineDocument { get => _draft.BaselineDocument; set => _draft.BaselineDocument = value; }
    private long _revision { get => _draft.Revision; set => _draft.Revision = value; }
    private int _ownerId { get => _draft.OwnerId; set => _draft.OwnerId = value; }
    internal int DocumentOwnerId => _ownerId;
    private long _draftVersion { get => _draft.Version; set => _draft.Version = value; }
    private bool _loaded { get => _draft.Loaded; set => _draft.Loaded = value; }
    private bool _disposed;
    private Task _operationTask = Task.CompletedTask;

    public string OriginalText { get => _draft.OriginalText; set => _draft.OriginalText = value; }
    public string TranslationText { get => _draft.TranslationText; set => _draft.TranslationText = value; }
    public string PronunciationText { get => _draft.PronunciationText; set => _draft.PronunciationText = value; }
    /// <summary>获取文本是否包含未提交修改。</summary>
    public bool HasChanges => _loaded && HasTextChanges(_baselineDocument, OriginalText, TranslationText, PronunciationText);
    /// <summary>获取当前原词文本框显示的来源类型。</summary>
    public LyricsOriginalSourceKind OriginalSourceKind => _draft.ResolveOriginalSourceKind();
    /// <summary>获取当前原词来源说明文本。</summary>
    public string OriginalSourceNotice => FormatOriginalSourceNotice();
    /// <summary>获取当前译文文本框显示的译文来源类型。</summary>
    public LyricsTranslationSourceKind TranslationSourceKind => _draft.ResolveTranslationSourceKind();
    /// <summary>获取当前译文来源说明文本。</summary>
    public string TranslationSourceNotice => FormatTranslationSourceNotice();
    /// <summary>获取当前发音文本框显示的来源类型。</summary>
    public LyricsPronunciationSourceKind PronunciationSourceKind => _draft.ResolvePronunciationSourceKind();
    /// <summary>获取当前发音来源说明文本。</summary>
    public string PronunciationSourceNotice => FormatPronunciationSourceNotice();

    private static bool HasTextChanges(LyricsDocument saved, string original, string translation, string pronunciation) =>
        !LyricsEditDraft.TextEquals(original, saved.Original.Content) ||
        !LyricsEditDraft.TextEquals(translation, saved.TranslationLrc ?? "") ||
        !LyricsEditDraft.TextEquals(pronunciation, saved.PronunciationLrc ?? "");

    public string Status { get => field; private set => SetProperty(ref field, value); } = "";
    public string Error { get => field; private set => SetProperty(ref field, value); } = "";
    public bool IsBusy
    {
        get => _draft.IsBusy;
        private set => _draft.IsBusy = value;
    }

    private void DraftChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        OnPropertyChanged(args.PropertyName);
        OnPropertyChanged(nameof(HasChanges));
        if (args.PropertyName == nameof(OriginalText))
        {
            OnPropertyChanged(nameof(OriginalSourceKind));
            OnPropertyChanged(nameof(OriginalSourceNotice));
        }
        if (args.PropertyName == nameof(TranslationText))
        {
            OnPropertyChanged(nameof(TranslationSourceKind));
            OnPropertyChanged(nameof(TranslationSourceNotice));
        }
        if (args.PropertyName == nameof(PronunciationText))
        {
            OnPropertyChanged(nameof(PronunciationSourceKind));
            OnPropertyChanged(nameof(PronunciationSourceNotice));
        }
        if (args.PropertyName == nameof(IsBusy))
        {
            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(CanSaveFile));
            RefreshCommand.NotifyCanExecuteChanged();
            ExportCommand.NotifyCanExecuteChanged();
            RestoreLegacyCommand.NotifyCanExecuteChanged();
            TranslateCommand.NotifyCanExecuteChanged();
        }
    }

    private string FormatOriginalSourceNotice()
    {
        if (!_loaded) return "";
        return OriginalSourceKind switch
        {
            LyricsOriginalSourceKind.None => ToolUtils.GetString("LyricsOriginalSourceNone"),
            LyricsOriginalSourceKind.LocalFile => string.Format(CultureInfo.CurrentCulture,
                ToolUtils.GetString("LyricsOriginalSourceLocalFile"), _draft.BaseOriginalFileName ?? ""),
            LyricsOriginalSourceKind.Database => ToolUtils.GetString("LyricsOriginalSourceDatabase"),
            LyricsOriginalSourceKind.Embedded => ToolUtils.GetString("LyricsOriginalSourceEmbedded"),
            LyricsOriginalSourceKind.OnlineCache => ToolUtils.GetString("LyricsOriginalSourceOnlineCache"),
            LyricsOriginalSourceKind.FeiNiuCache => ToolUtils.GetString("LyricsOriginalSourceFeiNiuCache"),
            LyricsOriginalSourceKind.Cli => ToolUtils.GetString("LyricsOriginalSourceCli"),
            LyricsOriginalSourceKind.Cleared => ToolUtils.GetString("LyricsOriginalSourceCleared"),
            LyricsOriginalSourceKind.Instrumental => ToolUtils.GetString("LyricsOriginalSourceInstrumental"),
            LyricsOriginalSourceKind.ManualEdit => ToolUtils.GetString("LyricsOriginalSourceManualEdit"),
            LyricsOriginalSourceKind.OnlineRefresh => ToolUtils.GetString("LyricsOriginalSourceOnlineRefresh"),
            LyricsOriginalSourceKind.EmbeddedRead => ToolUtils.GetString("LyricsOriginalSourceEmbeddedRead"),
            LyricsOriginalSourceKind.LegacyRestore => ToolUtils.GetString("LyricsOriginalSourceLegacyRestore"),
            _ => ""
        };
    }

    private string FormatTranslationSourceNotice()
    {
        if (!_loaded) return "";
        return TranslationSourceKind switch
        {
            LyricsTranslationSourceKind.None => _draft.UnmatchedCliLanguage is { Length: > 0 } unmatched
                ? string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LyricsTranslationSourceCliFileMismatch"), unmatched)
                : ToolUtils.GetString("LyricsTranslationSourceNone"),
            LyricsTranslationSourceKind.LocalFile => string.Format(CultureInfo.CurrentCulture,
                ToolUtils.GetString("LyricsTranslationSourceLocalFile"), _draft.BaseTranslationFileName ?? _draft.BaseOriginalFileName ?? ""),
            LyricsTranslationSourceKind.Database => ToolUtils.GetString("LyricsTranslationSourceDatabase"),
            LyricsTranslationSourceKind.Embedded => ToolUtils.GetString("LyricsTranslationSourceEmbedded"),
            LyricsTranslationSourceKind.OnlineCache => ToolUtils.GetString("LyricsTranslationSourceOnlineCache"),
            LyricsTranslationSourceKind.FeiNiuCache => ToolUtils.GetString("LyricsTranslationSourceFeiNiuCache"),
            LyricsTranslationSourceKind.Cli => string.Format(CultureInfo.CurrentCulture,
                ToolUtils.GetString("LyricsTranslationSourceCli"), _draft.BaseTranslationLanguage ?? ""),
            LyricsTranslationSourceKind.LlmCache => string.Format(CultureInfo.CurrentCulture,
                ToolUtils.GetString("LyricsTranslationSourceLlmCache"), _draft.BaseTranslationLanguage ?? ""),
            LyricsTranslationSourceKind.ManualEdit => ToolUtils.GetString("LyricsTranslationSourceManualEdit"),
            LyricsTranslationSourceKind.LlmManual => ToolUtils.GetString("LyricsTranslationSourceLlmManual"),
            LyricsTranslationSourceKind.OnlineRefresh => ToolUtils.GetString("LyricsTranslationSourceOnlineRefresh"),
            LyricsTranslationSourceKind.EmbeddedRead => ToolUtils.GetString("LyricsTranslationSourceEmbeddedRead"),
            LyricsTranslationSourceKind.LegacyRestore => ToolUtils.GetString("LyricsTranslationSourceLegacyRestore"),
            _ => ""
        };
    }

    private string FormatPronunciationSourceNotice()
    {
        if (!_loaded) return "";
        return PronunciationSourceKind switch
        {
            LyricsPronunciationSourceKind.None => ToolUtils.GetString("LyricsPronunciationSourceNone"),
            LyricsPronunciationSourceKind.LocalFile => string.Format(CultureInfo.CurrentCulture,
                ToolUtils.GetString("LyricsPronunciationSourceLocalFile"), _draft.BasePronunciationFileName ?? _draft.BaseOriginalFileName ?? ""),
            LyricsPronunciationSourceKind.Database => ToolUtils.GetString("LyricsPronunciationSourceDatabase"),
            LyricsPronunciationSourceKind.Embedded => ToolUtils.GetString("LyricsPronunciationSourceEmbedded"),
            LyricsPronunciationSourceKind.OnlineCache => ToolUtils.GetString("LyricsPronunciationSourceOnlineCache"),
            LyricsPronunciationSourceKind.FeiNiuCache => ToolUtils.GetString("LyricsPronunciationSourceFeiNiuCache"),
            LyricsPronunciationSourceKind.Cli => ToolUtils.GetString("LyricsPronunciationSourceCli"),
            LyricsPronunciationSourceKind.LocalGenerated => ToolUtils.GetString("LyricsPronunciationSourceLocalGenerated"),
            LyricsPronunciationSourceKind.ManualEdit => ToolUtils.GetString("LyricsPronunciationSourceManualEdit"),
            LyricsPronunciationSourceKind.OnlineRefresh => ToolUtils.GetString("LyricsPronunciationSourceOnlineRefresh"),
            LyricsPronunciationSourceKind.EmbeddedRead => ToolUtils.GetString("LyricsPronunciationSourceEmbeddedRead"),
            LyricsPronunciationSourceKind.LegacyRestore => ToolUtils.GetString("LyricsPronunciationSourceLegacyRestore"),
            _ => ""
        };
    }

    private void NotifyAllSourcesChanged()
    {
        OnPropertyChanged(nameof(OriginalSourceKind));
        OnPropertyChanged(nameof(OriginalSourceNotice));
        OnPropertyChanged(nameof(TranslationSourceKind));
        OnPropertyChanged(nameof(TranslationSourceNotice));
        OnPropertyChanged(nameof(PronunciationSourceKind));
        OnPropertyChanged(nameof(PronunciationSourceNotice));
    }

    public bool CanSave => _loaded && !IsBusy && !_disposed;
    public bool CanSaveFile => CanSave && !_music.IsRemote;
    public bool HasLegacy { get => field; private set => SetProperty(ref field, value); }
    /// <summary>获取最近一次已提交事务的标签快照；歌词在保存期间继续编辑时也可发布已保存的标签。</summary>
    public Music? LastCommittedMetadata { get; private set; }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand ExportCommand { get; }
    public IAsyncRelayCommand TranslateCommand { get; }
    public IAsyncRelayCommand<string> RestoreLegacyCommand { get; }

    public LyricsEditorViewModel(Music music, MusicDatabaseService database, LyricsParser parser, LyricsOnlineSearch online,
        ApplicationTasks tasks, ILlmTranslationService? llm = null,
        Func<LyricsDocument, double, CancellationToken, Task<string?>>? generatePronunciation = null)
    {
        _music = music;
        _database = database;
        _parser = parser;
        _online = online;
        _tasks = tasks;
        _llm = llm;
        _generatePronunciation = generatePronunciation;
        _draft.PropertyChanged += DraftChanged;
        if (_llm is not null) _llm.SettingsChanged += OnLlmSettingsChanged;
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => _loaded && !IsBusy && !_disposed);
        ExportCommand = new AsyncRelayCommand(ExportAsync, () => _loaded && !IsBusy && !_disposed && !_music.IsRemote);
        TranslateCommand = new AsyncRelayCommand(TranslateAsync, () => _loaded && !IsBusy && !_disposed && _llm is { IsFeatureReady: true });
        RestoreLegacyCommand = new AsyncRelayCommand<string>(RestoreAsync, _ => _loaded && !IsBusy && !_disposed);
    }

    private void OnLlmSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (_syncContext is { } ctx)
        {
            ctx.Post(_ =>
            {
                if (!_disposed) TranslateCommand.NotifyCanExecuteChanged();
            }, null);
        }
        else
        {
            TranslateCommand.NotifyCanExecuteChanged();
        }
    }

    public Task LoadAsync()
    {
        if (_loaded) return _draft.Operation;
        return RunAsync(LoadCoreAsync);
    }

    private async Task LoadCoreAsync(CancellationToken token)
    {
        Func<LyricsDocument, CancellationToken, Task<(string?, string?, bool)>>? llmLookup = _llm is null
            ? null
            : (doc, ct) => _llm.TryGetCachedTranslationEntryAsync(_music, doc, ct);

        // 全部文件探测、解析、哈希与缓存读取在后台执行；此处不加 ConfigureAwait(false)，确保回到 UI 线程提交草稿。
        var loaded = await LyricsEditorCoordinator.ResolveLoadAsync(
            _music, _database, _parser,
            AppSettings.LyricsSourceOrder,
            AppSettings.LocalLyricsFormatOrder,
            AppData.SystemLanguage,
            _llm?.CurrentTargetLanguage ?? "简体中文",
            AppSettings.AutoSeparateLyricTranslation,
            AppSettings.IsLyricsPronunciationEnabled,
            llmLookup,
            _generatePronunciation,
            token);
        token.ThrowIfCancellationRequested();
        CommitLoadedDraft(loaded);
    }

    private static LyricsOriginalSourceKind MapOriginalKind(EditorOriginalOrigin origin) => origin switch
    {
        EditorOriginalOrigin.LocalFile => LyricsOriginalSourceKind.LocalFile,
        EditorOriginalOrigin.Database => LyricsOriginalSourceKind.Database,
        EditorOriginalOrigin.Embedded => LyricsOriginalSourceKind.Embedded,
        EditorOriginalOrigin.OnlineCache => LyricsOriginalSourceKind.OnlineCache,
        EditorOriginalOrigin.FeiNiuCache => LyricsOriginalSourceKind.FeiNiuCache,
        EditorOriginalOrigin.Cli => LyricsOriginalSourceKind.Cli,
        EditorOriginalOrigin.Cleared => LyricsOriginalSourceKind.Cleared,
        EditorOriginalOrigin.Instrumental => LyricsOriginalSourceKind.Instrumental,
        _ => LyricsOriginalSourceKind.None
    };

    private static LyricsTranslationSourceKind MapTranslationKind(EditorTranslationOrigin origin) => origin switch
    {
        EditorTranslationOrigin.LocalFile => LyricsTranslationSourceKind.LocalFile,
        EditorTranslationOrigin.Database => LyricsTranslationSourceKind.Database,
        EditorTranslationOrigin.Embedded => LyricsTranslationSourceKind.Embedded,
        EditorTranslationOrigin.OnlineCache => LyricsTranslationSourceKind.OnlineCache,
        EditorTranslationOrigin.FeiNiuCache => LyricsTranslationSourceKind.FeiNiuCache,
        EditorTranslationOrigin.Cli => LyricsTranslationSourceKind.Cli,
        EditorTranslationOrigin.LlmCache => LyricsTranslationSourceKind.LlmCache,
        _ => LyricsTranslationSourceKind.None
    };

    private static LyricsPronunciationSourceKind MapPronunciationKind(EditorPronunciationOrigin origin) => origin switch
    {
        EditorPronunciationOrigin.LocalFile => LyricsPronunciationSourceKind.LocalFile,
        EditorPronunciationOrigin.Database => LyricsPronunciationSourceKind.Database,
        EditorPronunciationOrigin.Embedded => LyricsPronunciationSourceKind.Embedded,
        EditorPronunciationOrigin.OnlineCache => LyricsPronunciationSourceKind.OnlineCache,
        EditorPronunciationOrigin.FeiNiuCache => LyricsPronunciationSourceKind.FeiNiuCache,
        EditorPronunciationOrigin.Cli => LyricsPronunciationSourceKind.Cli,
        EditorPronunciationOrigin.LocalGenerated => LyricsPronunciationSourceKind.LocalGenerated,
        _ => LyricsPronunciationSourceKind.None
    };

    private static EditorTranslationOrigin ToEditorTranslationOrigin(LyricsTranslationSourceKind kind) => kind switch
    {
        LyricsTranslationSourceKind.LocalFile => EditorTranslationOrigin.LocalFile,
        LyricsTranslationSourceKind.Database => EditorTranslationOrigin.Database,
        LyricsTranslationSourceKind.Embedded => EditorTranslationOrigin.Embedded,
        LyricsTranslationSourceKind.OnlineCache => EditorTranslationOrigin.OnlineCache,
        LyricsTranslationSourceKind.FeiNiuCache => EditorTranslationOrigin.FeiNiuCache,
        LyricsTranslationSourceKind.Cli => EditorTranslationOrigin.Cli,
        LyricsTranslationSourceKind.LlmCache => EditorTranslationOrigin.LlmCache,
        _ => EditorTranslationOrigin.None
    };

    private static EditorPronunciationOrigin ToEditorPronunciationOrigin(LyricsPronunciationSourceKind kind) => kind switch
    {
        LyricsPronunciationSourceKind.LocalFile => EditorPronunciationOrigin.LocalFile,
        LyricsPronunciationSourceKind.Database => EditorPronunciationOrigin.Database,
        LyricsPronunciationSourceKind.Embedded => EditorPronunciationOrigin.Embedded,
        LyricsPronunciationSourceKind.OnlineCache => EditorPronunciationOrigin.OnlineCache,
        LyricsPronunciationSourceKind.FeiNiuCache => EditorPronunciationOrigin.FeiNiuCache,
        LyricsPronunciationSourceKind.Cli => EditorPronunciationOrigin.Cli,
        LyricsPronunciationSourceKind.LocalGenerated => EditorPronunciationOrigin.LocalGenerated,
        _ => EditorPronunciationOrigin.None
    };

    private void CommitLoadedDraft(LyricsEditorLoadResult loaded)
    {
        _revision = loaded.Revision;
        _ownerId = loaded.OwnerId;
        _persistedDocument = loaded.PersistedDocument;
        _baselineDocument = loaded.BaselineDocument;
        _draft.HasPerVersionOverlay = loaded.HasPerVersionOverlay;
        _draft.BaseOriginalSource = MapOriginalKind(loaded.OriginalOrigin);
        _draft.BaseTranslationSource = MapTranslationKind(loaded.TranslationOrigin);
        _draft.BasePronunciationSource = MapPronunciationKind(loaded.PronunciationOrigin);
        _draft.BaseTranslationLanguage = loaded.TranslationLanguage;
        _draft.BaseOriginalFileName = loaded.OriginalFileName;
        _draft.BaseTranslationFileName = loaded.TranslationFileName;
        _draft.BasePronunciationFileName = loaded.PronunciationFileName;
        _draft.UnmatchedCliLanguage = loaded.UnmatchedCliLanguage;
        _draft.TranslationBinding = loaded.Binding;
        _draft.PendingOriginalActionSource = null;
        _draft.PendingActionSource = null;
        _draft.PendingPronunciationActionSource = null;
        if (_draftVersion == 0) SetDocument(loaded.BaselineDocument);
        HasLegacy = loaded.HasLegacy;
        Error = loaded.Diagnostic.Length == 0 ? "" : ToolUtils.GetString("LyricsMigrationDiagnostic");
        _loaded = true;
        OnPropertyChanged(nameof(OriginalText));
        OnPropertyChanged(nameof(TranslationText));
        OnPropertyChanged(nameof(PronunciationText));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanSaveFile));
        NotifyAllSourcesChanged();
        TranslateCommand.NotifyCanExecuteChanged();
    }

    /// <summary>复用同组已加载的默认歌词草稿；未完成本版本来源探测前禁止共享，版本覆盖保持独立。</summary>
    public void ShareDraftWith(LyricsEditorViewModel source)
    {
        if (!_loaded || !source._loaded ||
            ReferenceEquals(_draft, source._draft) || _music.HasVersionLyrics || source._music.HasVersionLyrics ||
            _music.SongId <= 0 || _music.SongId != source._music.SongId || HasChanges ||
            _draft.HasPerVersionOverlay || source._draft.HasPerVersionOverlay ||
            _draft.BaseOriginalSource == LyricsOriginalSourceKind.LocalFile ||
            source._draft.BaseOriginalSource == LyricsOriginalSourceKind.LocalFile) return;
        _draft.PropertyChanged -= DraftChanged;
        _draft = source._draft;
        _draft.PropertyChanged += DraftChanged;
        OnPropertyChanged(nameof(OriginalText));
        OnPropertyChanged(nameof(TranslationText));
        OnPropertyChanged(nameof(PronunciationText));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(HasChanges));
        NotifyAllSourcesChanged();
    }

    /// <summary>归属修改后仅重读没有未保存输入的文档。</summary>
    public async Task ReloadIfUnchangedAsync()
    {
        await WhenIdleAsync();
        if (_disposed) return;
        if (HasChanges)
        {
            var saved = await ReadLibraryDocumentAsync();
            if (saved.OwnerId != _ownerId)
            {
                // 合并／拆分后旧的共享草稿不能再把输入传播到另一个所有者。
                var original = _draft;
                original.PropertyChanged -= DraftChanged;
                _draft = new LyricsEditDraft
                {
                    PersistedDocument = original.PersistedDocument,
                    BaselineDocument = original.BaselineDocument,
                    BaseOriginalSource = original.BaseOriginalSource,
                    BaseTranslationSource = original.BaseTranslationSource,
                    BasePronunciationSource = original.BasePronunciationSource,
                    BaseTranslationLanguage = original.BaseTranslationLanguage,
                    BaseOriginalFileName = original.BaseOriginalFileName,
                    BaseTranslationFileName = original.BaseTranslationFileName,
                    BasePronunciationFileName = original.BasePronunciationFileName,
                    HasPerVersionOverlay = original.HasPerVersionOverlay,
                    UnmatchedCliLanguage = original.UnmatchedCliLanguage,
                    TranslationBinding = original.TranslationBinding,
                    PendingOriginalActionSource = original.PendingOriginalActionSource,
                    PendingActionSource = original.PendingActionSource,
                    PendingPronunciationActionSource = original.PendingPronunciationActionSource,
                    Revision = original.Revision,
                    OwnerId = original.OwnerId,
                    Loaded = original.Loaded,
                    OriginalText = original.OriginalText,
                    TranslationText = original.TranslationText,
                    PronunciationText = original.PronunciationText,
                    Version = original.Version
                };
                _draft.PropertyChanged += DraftChanged;
            }
            if (saved.Document == _persistedDocument) { _revision = saved.Revision; _ownerId = saved.OwnerId; }
            else Error = ToolUtils.GetString("LyricsEditConflict");
            return;
        }
        _draft.PropertyChanged -= DraftChanged;
        _draft = new();
        _draft.PropertyChanged += DraftChanged;
        await LoadAsync();
    }

    private Task<LyricsSnapshot> ReadLibraryDocumentAsync(CancellationToken token = default) =>
        _database.Lyrics.GetForEditingAsync(_music.Id, _music.Path, _music.SourceId,
            AppSettings.LyricsSourceOrder.IndexOf("online", StringComparison.Ordinal) <
            AppSettings.LyricsSourceOrder.IndexOf("feiniu", StringComparison.Ordinal), token);

    public Task ReadEmbeddedAsync() => RunAsync(async token =>
    {
        long draft = _draftVersion;
        string path = _music.Path;
        var result = await Task.Run(async () =>
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var info = await ToolUtils.GetMusicInfo(file);
            string? pronunciation = null;
            string? folder = System.IO.Path.GetDirectoryName(path);
            if (folder is not null)
            {
                string stem = System.IO.Path.GetFileNameWithoutExtension(path);
                string sidecar = System.IO.Path.Combine(folder, stem + "_Pronunciation.lrc");
                if (System.IO.File.Exists(sidecar))
                {
                    try
                    {
                        string content = await LyricsFilePolicy.ReadAsync(sidecar, token);
                        pronunciation = _parser.NormalizeTranslation(content, token);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Xml.XmlException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException)
                    {
                        pronunciation = null;
                    }
                }
            }
            return (Original: info.Item2, Pronunciation: pronunciation);
        }, token);
        token.ThrowIfCancellationRequested();
        if (draft != _draftVersion) { Error = ToolUtils.GetString("LyricsEditConflict"); return; }
        SetDocument(_parser.Import(result.Original, token: token, pronunciation: result.Pronunciation),
            LyricsOriginalSourceKind.EmbeddedRead,
            LyricsTranslationSourceKind.EmbeddedRead,
            LyricsPronunciationSourceKind.EmbeddedRead);
    });

    private sealed record DatabaseSaveSnapshot(Music Metadata, bool MetadataChanged, byte[]? Cover,
        LyricsDocument PersistedDocument, LyricsDocument BaselineDocument, long Revision, int OwnerId,
        string Original, string Translation, string Pronunciation,
        LyricsTranslationSourceKind BaseTranslationSource, LyricsPronunciationSourceKind BasePronunciationSource,
        ResolvedTranslationBinding? Binding, bool AutoSeparateMixed, string SystemLanguage);

    /// <summary>把点击时的完整快照交给应用退出屏障；关闭编辑器只取消读取，不取消此写入。</summary>
    internal bool TrySaveDatabaseInBackground(Music metadata, bool metadataChanged, byte[]? cover,
        Action saved, Action<Exception> failed, out Task operation)
    {
        operation = Task.CompletedTask;
        if (!CanSave) return false;
        if (metadata.Id != _music.Id || metadata.SourceId != _music.SourceId ||
            !string.Equals(metadata.LocalTrackKey, _music.LocalTrackKey, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Metadata draft belongs to a different track.");
        var snapshot = new DatabaseSaveSnapshot(metadata, metadataChanged, cover, _persistedDocument, _baselineDocument,
            _revision, _ownerId, OriginalText, TranslationText, PronunciationText,
            _draft.BaseTranslationSource, _draft.BasePronunciationSource, _draft.TranslationBinding,
            AppSettings.AutoSeparateLyricTranslation, AppData.SystemLanguage);
        var database = _database;
        var parser = _parser;
        var llm = _llm;
        return _tasks.TryRunCommittedAsync(() => SaveDatabaseSnapshotAsync(database, parser, llm, snapshot, saved, failed), out operation);
    }

    private static async Task SaveDatabaseSnapshotAsync(MusicDatabaseService database, LyricsParser parser,
        ILlmTranslationService? llm, DatabaseSaveSnapshot snapshot, Action saved, Action<Exception> failed)
    {
        // 先把任务登记完并发出关闭请求；解析、文件缓存与数据库工作均不延迟点击响应。
        await Task.Yield();
        try
        {
            var plan = await Task.Run(() =>
                LyricsEditorCoordinator.ClassifyDraftChanges(
                    parser, snapshot.PersistedDocument, snapshot.BaselineDocument,
                    snapshot.Original, snapshot.Translation, snapshot.Pronunciation,
                    ToEditorTranslationOrigin(snapshot.BaseTranslationSource), snapshot.Binding,
                    snapshot.OwnerId, snapshot.Metadata.Duration.TotalMilliseconds,
                    snapshot.AutoSeparateMixed, snapshot.SystemLanguage, CancellationToken.None));
            var document = plan.Changes.MutatesOriginalDocument ? await Task.Run(() =>
            {
                var imported = LyricsEditorCoordinator.BuildSaveDocument(
                    parser, snapshot.PersistedDocument, plan,
                    snapshot.Original, snapshot.Translation, snapshot.Pronunciation,
                    ToEditorPronunciationOrigin(snapshot.BasePronunciationSource));
                if (!string.IsNullOrWhiteSpace(snapshot.Original) && !parser.HasLyrics(imported))
                    throw new FormatException("Invalid original lyrics.");
                if (string.IsNullOrWhiteSpace(snapshot.Original) && !string.IsNullOrWhiteSpace(snapshot.Translation))
                    throw new FormatException("Translation requires original lyrics.");
                return imported;
            }) : snapshot.PersistedDocument;
            if (snapshot.Metadata.Id <= 0)
            {
                if (!await Task.Run(() => OneShotLyricsCache.SaveEdited(snapshot.Metadata.LocalTrackKey, document, snapshot.Revision)))
                    throw new InvalidOperationException("LyricsEditConflict");
            }
            else if (snapshot.MetadataChanged)
            {
                var b = plan.EffectiveBinding;
                await database.SaveDetailsFieldsAsync(snapshot.Metadata, document, snapshot.Revision, plan.Changes, CancellationToken.None,
                    expectedOwnerId: snapshot.OwnerId, cover: snapshot.Cover,
                    languageKey: b?.LanguageKey, originalBindingKey: b?.OriginalBindingKey,
                    originalSource: b?.OriginalSource, originalOwnerKind: b?.OriginalOwnerKind,
                    originalOwnerId: b?.OriginalOwnerId ?? 0, originalRevision: b?.OriginalRevision ?? 0,
                    originalHash: b?.OriginalHash, sourceHash: b?.SourceHash, locatorHash: b?.LocatorHash,
                    languageTranslationLrc: plan.NormalizedLanguageTranslation, clearLanguageTranslation: plan.ClearLanguageTranslation,
                    expectedTranslationRevision: plan.ExpectedTranslationRevision);
            }
            else if (plan.Changes.AnyChanged)
            {
                var b = plan.EffectiveBinding;
                if (!await database.Lyrics.SaveFieldsAsync(snapshot.Metadata.Id, document, snapshot.Revision, "User", plan.Changes,
                    expectedOwnerId: snapshot.OwnerId,
                    languageKey: b?.LanguageKey, originalBindingKey: b?.OriginalBindingKey,
                    originalSource: b?.OriginalSource, originalOwnerKind: b?.OriginalOwnerKind,
                    originalOwnerId: b?.OriginalOwnerId ?? 0, originalRevision: b?.OriginalRevision ?? 0,
                    originalHash: b?.OriginalHash, sourceHash: b?.SourceHash, locatorHash: b?.LocatorHash,
                    languageTranslationLrc: plan.NormalizedLanguageTranslation, clearLanguageTranslation: plan.ClearLanguageTranslation,
                    expectedTranslationRevision: plan.ExpectedTranslationRevision))
                    throw new InvalidOperationException("LyricsEditConflict");
            }
            await NotifyTranslationSavedAsync(llm, snapshot.PersistedDocument, document);
        }
        catch (Exception exception)
        {
            failed(exception);
            return;
        }
        // 保留 UI 同步上下文；规范曲目、全库通知与失败提示由宿主在 UI 线程发布。
        saved();
    }

    private static Task NotifyTranslationSavedAsync(ILlmTranslationService? llm, LyricsDocument persisted, LyricsDocument document)
        => llm is null || LyricsEditDraft.TextEquals(persisted.TranslationLrc ?? "", document.TranslationLrc ?? "")
            ? Task.CompletedTask : llm.OnTranslationSavedAsync(document);

    public async Task<bool> SaveAsync(byte[]? cover = null, bool queueMetadata = false, Music? metadataDraft = null)
    {
        bool saved = false;
        if (!_loaded || IsBusy || _disposed) return false;
        if (metadataDraft is not null && (metadataDraft.Id != _music.Id || metadataDraft.SourceId != _music.SourceId ||
            !string.Equals(metadataDraft.LocalTrackKey, _music.LocalTrackKey, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Metadata draft belongs to a different track.");
        await RunAsync(async token =>
        {
            long draft = _draftVersion;
            string original = OriginalText, translation = TranslationText, pronunciation = PronunciationText;
            var binding = _draft.TranslationBinding;
            bool autoSeparate = AppSettings.AutoSeparateLyricTranslation;
            string systemLanguage = AppData.SystemLanguage;
            var plan = await Task.Run(() =>
                LyricsEditorCoordinator.ClassifyDraftChanges(
                    _parser, _persistedDocument, _baselineDocument,
                    original, translation, pronunciation,
                    ToEditorTranslationOrigin(_draft.BaseTranslationSource), binding,
                    _ownerId, _music.Duration.TotalMilliseconds, autoSeparate, systemLanguage, token), token);
            binding = plan.EffectiveBinding;
            // Unknown legacy content remains authoritative when only metadata or language-specific translation is edited.
            var document = plan.Changes.MutatesOriginalDocument
                ? await Task.Run(() => LyricsEditorCoordinator.BuildSaveDocument(
                    _parser, _persistedDocument, plan,
                    original, translation, pronunciation,
                    ToEditorPronunciationOrigin(_draft.BasePronunciationSource), token), token)
                : _persistedDocument;
            token.ThrowIfCancellationRequested();
            if (draft != _draftVersion) throw new InvalidOperationException("LyricsEditConflict");
            if (plan.Changes.MutatesOriginalDocument)
            {
                if (!string.IsNullOrWhiteSpace(original) && !_parser.HasLyrics(document, token)) throw new FormatException("Invalid original lyrics.");
                if (string.IsNullOrWhiteSpace(original) && !string.IsNullOrWhiteSpace(translation)) throw new FormatException("Translation requires original lyrics.");
            }
            if (_music.Id <= 0)
            {
                if (queueMetadata) throw new InvalidOperationException("External tracks must be imported before queuing tag edits.");
                if (!OneShotLyricsCache.SaveEdited(_music.LocalTrackKey, document, _revision)) throw new InvalidOperationException("LyricsEditConflict");
            }
            else if (queueMetadata)
            {
                // 单事务同时提交字段级歌词变更、语言译文重绑与待写回文件队列，防止部分提交或漏写译文。
                await _database.QueueMetadataWriteAsync(metadataDraft ?? _music, cover, document, _revision, token,
                    lyricsChanged: plan.Changes.MutatesOriginalDocument, expectedOwnerId: _ownerId,
                    changes: plan.Changes,
                    languageKey: binding?.LanguageKey, originalBindingKey: binding?.OriginalBindingKey,
                    originalSource: binding?.OriginalSource, originalOwnerKind: binding?.OriginalOwnerKind,
                    originalOwnerId: binding?.OriginalOwnerId ?? 0, originalRevision: binding?.OriginalRevision ?? 0,
                    originalHash: binding?.OriginalHash, sourceHash: binding?.SourceHash, locatorHash: binding?.LocatorHash,
                    languageTranslationLrc: plan.NormalizedLanguageTranslation, clearLanguageTranslation: plan.ClearLanguageTranslation,
                    expectedTranslationRevision: plan.ExpectedTranslationRevision);
            }
            else if (metadataDraft is not null)
                await _database.SaveDetailsFieldsAsync(metadataDraft, document, _revision, plan.Changes, token,
                    expectedOwnerId: _ownerId, cover: cover,
                    languageKey: binding?.LanguageKey, originalBindingKey: binding?.OriginalBindingKey,
                    originalSource: binding?.OriginalSource, originalOwnerKind: binding?.OriginalOwnerKind,
                    originalOwnerId: binding?.OriginalOwnerId ?? 0, originalRevision: binding?.OriginalRevision ?? 0,
                    originalHash: binding?.OriginalHash, sourceHash: binding?.SourceHash, locatorHash: binding?.LocatorHash,
                    languageTranslationLrc: plan.NormalizedLanguageTranslation, clearLanguageTranslation: plan.ClearLanguageTranslation,
                    expectedTranslationRevision: plan.ExpectedTranslationRevision);
            else if (plan.Changes.AnyChanged && !await _database.Lyrics.SaveFieldsAsync(_music.Id, document, _revision, "User", plan.Changes,
                token: token, expectedOwnerId: _ownerId,
                languageKey: binding?.LanguageKey, originalBindingKey: binding?.OriginalBindingKey,
                originalSource: binding?.OriginalSource, originalOwnerKind: binding?.OriginalOwnerKind,
                originalOwnerId: binding?.OriginalOwnerId ?? 0, originalRevision: binding?.OriginalRevision ?? 0,
                originalHash: binding?.OriginalHash, sourceHash: binding?.SourceHash, locatorHash: binding?.LocatorHash,
                languageTranslationLrc: plan.NormalizedLanguageTranslation, clearLanguageTranslation: plan.ClearLanguageTranslation,
                expectedTranslationRevision: plan.ExpectedTranslationRevision))
                throw new InvalidOperationException("LyricsEditConflict");
            await NotifyTranslationSavedAsync(_llm, _persistedDocument, document);
            if (plan.Changes.MutatesOriginalDocument || _music.Id <= 0) _revision++;
            if (plan.Changes.AnyChanged)
            {
                bool originalCommitted = plan.Changes.OriginalChanged || plan.Changes.ExplicitClear || plan.Changes.ExplicitInstrumental;
                bool translationCommitted = plan.Changes.LanguageTranslationChanged || plan.Changes.NativeTranslationChanged || plan.Changes.ExplicitClear;
                bool pronunciationCommitted = plan.Changes.PronunciationChanged || plan.Changes.ExplicitClear;
                if (plan.Changes.MutatesOriginalDocument) _persistedDocument = document;
                // 仅按实际提交字段回写基线与来源，避免覆盖未修改的叠加译文、本地侧车原词或自动发音。
                _baselineDocument = _baselineDocument with
                {
                    Original = originalCommitted ? document.Original : _baselineDocument.Original,
                    TranslationLrc = plan.Changes.LanguageTranslationChanged
                        ? plan.NormalizedLanguageTranslation
                        : (plan.Changes.NativeTranslationChanged || plan.Changes.ExplicitClear)
                            ? document.TranslationLrc
                            : _baselineDocument.TranslationLrc,
                    PronunciationLrc = pronunciationCommitted ? document.PronunciationLrc : _baselineDocument.PronunciationLrc
                };
                if (originalCommitted)
                {
                    _draft.BaseOriginalFileName = null;
                    _draft.PendingOriginalActionSource = null;
                    _draft.BaseOriginalSource = string.IsNullOrWhiteSpace(document.Original.Content)
                        ? LyricsOriginalSourceKind.Cleared : LyricsOriginalSourceKind.Database;
                }
                if (pronunciationCommitted)
                {
                    _draft.BasePronunciationFileName = null;
                    _draft.PendingPronunciationActionSource = null;
                    _draft.BasePronunciationSource = string.IsNullOrWhiteSpace(document.PronunciationLrc)
                        ? LyricsPronunciationSourceKind.None : LyricsPronunciationSourceKind.Database;
                }
                if (plan.Changes.LanguageTranslationChanged)
                    _draft.HasPerVersionOverlay = !plan.ClearLanguageTranslation || _draft.BaseOriginalSource == LyricsOriginalSourceKind.LocalFile;
                else if (plan.Changes.ExplicitClear)
                    _draft.HasPerVersionOverlay = _draft.BaseOriginalSource == LyricsOriginalSourceKind.LocalFile;
                else
                    _draft.HasPerVersionOverlay = _draft.HasPerVersionOverlay || _draft.BaseOriginalSource == LyricsOriginalSourceKind.LocalFile;
                if (translationCommitted)
                {
                    _draft.UnmatchedCliLanguage = null;
                    _draft.BaseTranslationFileName = null;
                    _draft.PendingActionSource = null;
                    if (plan.Changes.LanguageTranslationChanged)
                    {
                        _draft.BaseTranslationSource = plan.ClearLanguageTranslation ? LyricsTranslationSourceKind.None : LyricsTranslationSourceKind.Database;
                        _draft.BaseTranslationLanguage = binding?.LanguageKey;
                    }
                    else
                    {
                        _draft.BaseTranslationSource = string.IsNullOrWhiteSpace(document.TranslationLrc) ? LyricsTranslationSourceKind.None : LyricsTranslationSourceKind.Database;
                        _draft.BaseTranslationLanguage = null;
                    }
                }
                if (binding is not null && plan.Changes.LanguageTranslationChanged)
                {
                    long nextTransRev = plan.ExpectedTranslationRevision is { } expectedRev
                        ? expectedRev + 1
                        : (await _database.Lyrics.GetTranslationAsync(_music.Id, LyricsDocumentPolicy.CanonicalLanguage(binding.LanguageKey), binding.OriginalBindingKey, token))?.Revision ?? 1;
                    _draft.TranslationBinding = binding with
                    {
                        TranslationLrc = plan.NormalizedLanguageTranslation,
                        Suppressed = plan.ClearLanguageTranslation,
                        Override = true,
                        Provenance = LyricsDocumentPolicy.UserKind,
                        ExpectedTranslationRevision = nextTransRev
                    };
                }
                else if (plan.Changes.MutatesOriginalDocument && !plan.Changes.LanguageTranslationChanged &&
                    _draft.TranslationBinding is { OriginalSource: LyricsDocumentPolicy.SourceDatabase } dbBinding)
                {
                    _draft.TranslationBinding = dbBinding with { OriginalRevision = _revision };
                }
                NotifyAllSourcesChanged();
            }
            LastCommittedMetadata = metadataDraft;
            saved = draft == _draftVersion ||
                 (LyricsEditDraft.TextEquals(OriginalText, original) &&
                 LyricsEditDraft.TextEquals(TranslationText, translation) &&
                 LyricsEditDraft.TextEquals(PronunciationText, pronunciation));
            if (!saved && !_disposed) Error = ToolUtils.GetString("LyricsEditConflict");
        });
        return saved;
    }

    private Task RefreshAsync() => RunAsync(async token =>
    {
        long draft = _draftVersion;
        var document = await _online.SearchAsync(_music, true, token);
        token.ThrowIfCancellationRequested();
        if (document is null) { Error = ToolUtils.GetString("FailedObtainLyrics"); return; }
        if (draft != _draftVersion) { Error = ToolUtils.GetString("LyricsEditConflict"); return; }
        SetDocument(document, LyricsOriginalSourceKind.OnlineRefresh,
            LyricsTranslationSourceKind.OnlineRefresh, LyricsPronunciationSourceKind.OnlineRefresh);
    });

    private Task ExportAsync() => RunAsync(async token =>
    {
        string original = OriginalText, translation = TranslationText, pronunciation = PronunciationText;
        var document = await Task.Run(() => _parser.Import(original, translation, token: token, pronunciation: pronunciation), token);
        string path = await LyricsExporter.SaveFilesAsync(LyricsFilePolicy.SidecarBase(_music), document, token);
        await NotifyTranslationSavedAsync(_llm, _persistedDocument, document);
        if (!_disposed) Status = ToolUtils.GetString("LyricsFilesSaved") + " " + path;
    });

    private Task TranslateAsync() => RunAsync(async token =>
    {
        if (_llm is null) return;
        long draft = _draftVersion;
        string original = OriginalText;
        if (string.IsNullOrWhiteSpace(original))
        {
            Error = ToolUtils.GetString("LyricsInvalid");
            return;
        }
        LyricsDocument document = await Task.Run(() => _parser.Import(original, null, token), token);
        token.ThrowIfCancellationRequested();
        if (!_parser.HasLyrics(document, token))
        {
            Error = ToolUtils.GetString("LyricsInvalid");
            return;
        }
        Status = ToolUtils.GetString("LlmTranslationInProgress");
        string? translation = await _llm.TranslateManuallyAsync(_music, document, token);
        if (string.IsNullOrWhiteSpace(translation))
        {
            Status = "";
            string? detail = null;
            if (_llm.LastManualErrorResourceKey is { } resKey)
            {
                string pattern = ToolUtils.GetString(resKey);
                if (!string.IsNullOrWhiteSpace(pattern) && !string.Equals(pattern, resKey, StringComparison.Ordinal))
                {
                    detail = _llm.LastManualErrorArgs is { Length: > 0 } errArgs
                        ? string.Format(System.Globalization.CultureInfo.CurrentCulture, pattern, errArgs)
                        : pattern;
                }
            }
            detail ??= _llm.LastManualError;
            Error = string.IsNullOrWhiteSpace(detail)
                ? ToolUtils.GetString("LlmManualTranslationFailed")
                : $"{ToolUtils.GetString("LlmManualTranslationFailed")} {detail}";
            return;
        }
        if (draft != _draftVersion)
        {
            Status = "";
            Error = ToolUtils.GetString("LyricsEditConflict");
            return;
        }
        _draft.SetProgrammaticTranslation(translation, LyricsTranslationSourceKind.LlmManual);
        Status = ToolUtils.GetString("LlmManualTranslationCompleted");
    });

    private Task RestoreAsync(string? slot) => RunAsync(async token =>
    {
        long draft = _draftVersion;
        var legacy = await _database.GetDbConnection().FindAsync<MusicLyrics>(_music.Id);
        if (legacy is null) return;
        token.ThrowIfCancellationRequested();
        if (draft != _draftVersion) { Error = ToolUtils.GetString("LyricsEditConflict"); return; }
        // Recovery must expose the source pair even when normalization fails.
        string original = slot == "Krc" ? legacy.Krc ?? "" : legacy.Lyrics ?? "";
        string translation = slot == "Krc" ? legacy.TKrc ?? "" : legacy.TranslatedLyrics ?? "";
        _draft.SetProgrammaticOriginal(original, LyricsOriginalSourceKind.LegacyRestore);
        _draft.SetProgrammaticTranslation(translation, LyricsTranslationSourceKind.LegacyRestore);
        draft = _draftVersion;
        var imported = await Task.Run(() =>
        {
            try { return (Document: (LyricsDocument?)_parser.Import(original, translation, token), Error: ""); }
            catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException)
            { return (Document: (LyricsDocument?)null, Error: ex.Message); }
        }, token);
        token.ThrowIfCancellationRequested();
        if (draft != _draftVersion) { Error = ToolUtils.GetString("LyricsEditConflict"); return; }
        if (imported.Document is null)
        {
            Error = ToolUtils.GetString("LyricsInvalid") + " " + imported.Error;
            return;
        }
        SetDocument(imported.Document, LyricsOriginalSourceKind.LegacyRestore,
            LyricsTranslationSourceKind.LegacyRestore, LyricsPronunciationSourceKind.LegacyRestore); // Recovery is a draft until the user saves it.
        if ((!string.IsNullOrWhiteSpace(original) && !_parser.HasLyrics(imported.Document, token)) ||
            (string.IsNullOrWhiteSpace(original) && !string.IsNullOrWhiteSpace(translation)))
            Error = ToolUtils.GetString("LyricsInvalid");
    });

    private void SetDocument(LyricsDocument document,
        LyricsOriginalSourceKind? origActionSource = null,
        LyricsTranslationSourceKind? actionSource = null,
        LyricsPronunciationSourceKind? pronActionSource = null)
    {
        _draft.SetProgrammaticOriginal(document.Original.Content, origActionSource);
        _draft.SetProgrammaticTranslation(document.TranslationLrc ?? "", actionSource);
        _draft.SetProgrammaticPronunciation(document.PronunciationLrc ?? "", pronActionSource);
    }

    /// <summary>等待已经接受的真实操作；被守卫拒绝的重复命令不会替换此任务。</summary>
    public Task WhenIdleAsync() => _draft.Operation;

    private Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_disposed || IsBusy) return Task.CompletedTask;
        _operationTask = RunCoreAsync(action);
        _draft.Operation = _operationTask;
        return _operationTask;
    }

    private async Task RunCoreAsync(Func<CancellationToken, Task> action)
    {
        IsBusy = true;
        Error = "";
        Status = "";
        try
        {
            await _tasks.RunAsync(async stopping =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, _closed.Token);
                await action(linked.Token);
            });
        }
        catch (OperationCanceledException) { if (!_disposed) Status = ""; }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                Status = "";
                Error = ToolUtils.GetString(ex.Message == "LyricsEditConflict" ? "LyricsEditConflict" : "LyricsInvalid") + " " + ex.Message;
            }
        }
        finally
        {
            IsBusy = false;
            if (_disposed) _closed.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closed.Cancel();
        _draft.PropertyChanged -= DraftChanged;
        if (_llm is not null) _llm.SettingsChanged -= OnLlmSettingsChanged;
        if (_operationTask.IsCompleted) _closed.Dispose();
    }
}

/// <summary>同一详情中共享歌词的文本及修订；不持有窗口或文件资源。</summary>
internal sealed class LyricsEditDraft : ObservableObject
{
    internal LyricsDocument PersistedDocument = LyricsDocument.Empty;
    internal LyricsDocument BaselineDocument = LyricsDocument.Empty;
    internal LyricsOriginalSourceKind BaseOriginalSource;
    internal LyricsTranslationSourceKind BaseTranslationSource;
    internal LyricsPronunciationSourceKind BasePronunciationSource;
    internal string? BaseTranslationLanguage;
    internal string? BaseOriginalFileName;
    internal string? BaseTranslationFileName;
    internal string? BasePronunciationFileName;
    internal bool HasPerVersionOverlay;
    internal string? UnmatchedCliLanguage;
    internal ResolvedTranslationBinding? TranslationBinding;
    internal LyricsOriginalSourceKind? PendingOriginalActionSource;
    internal LyricsTranslationSourceKind? PendingActionSource;
    internal LyricsPronunciationSourceKind? PendingPronunciationActionSource;
    private bool _suppressActionReset;
    internal long Revision, Version;
    internal int OwnerId;
    internal bool Loaded;
    internal Task Operation = Task.CompletedTask;
    internal string OriginalText { get => field; set => SetText(ref field, value); } = "";
    internal string TranslationText { get => field; set => SetText(ref field, value); } = "";
    internal string PronunciationText { get => field; set => SetText(ref field, value); } = "";
    internal bool IsBusy { get => field; set => SetProperty(ref field, value); }

    internal void SetProgrammaticOriginal(string value, LyricsOriginalSourceKind? actionSource)
    {
        bool previousSuppress = _suppressActionReset;
        _suppressActionReset = true;
        try
        {
            bool changedSource = PendingOriginalActionSource != actionSource;
            PendingOriginalActionSource = actionSource;
            bool textChanged = !TextEquals(OriginalText, value);
            OriginalText = value;
            if (!textChanged && changedSource) OnPropertyChanged(nameof(OriginalText));
        }
        finally { _suppressActionReset = previousSuppress; }
    }

    internal void SetProgrammaticTranslation(string value, LyricsTranslationSourceKind? actionSource)
    {
        bool previousSuppress = _suppressActionReset;
        _suppressActionReset = true;
        try
        {
            bool changedSource = PendingActionSource != actionSource;
            PendingActionSource = actionSource;
            bool textChanged = !TextEquals(TranslationText, value);
            TranslationText = value;
            if (!textChanged && changedSource) OnPropertyChanged(nameof(TranslationText));
        }
        finally { _suppressActionReset = previousSuppress; }
    }

    internal void SetProgrammaticPronunciation(string value, LyricsPronunciationSourceKind? actionSource)
    {
        bool previousSuppress = _suppressActionReset;
        _suppressActionReset = true;
        try
        {
            bool changedSource = PendingPronunciationActionSource != actionSource;
            PendingPronunciationActionSource = actionSource;
            bool textChanged = !TextEquals(PronunciationText, value);
            PronunciationText = value;
            if (!textChanged && changedSource) OnPropertyChanged(nameof(PronunciationText));
        }
        finally { _suppressActionReset = previousSuppress; }
    }

    internal LyricsOriginalSourceKind ResolveOriginalSourceKind()
    {
        if (!Loaded) return LyricsOriginalSourceKind.None;
        if (string.IsNullOrWhiteSpace(OriginalText))
        {
            if (TextEquals(OriginalText, BaselineDocument.Original.Content) &&
                BaseOriginalSource is LyricsOriginalSourceKind.Cleared or LyricsOriginalSourceKind.Instrumental)
                return BaseOriginalSource;
            return LyricsOriginalSourceKind.None;
        }
        if (TextEquals(OriginalText, BaselineDocument.Original.Content)) return BaseOriginalSource;
        if (PendingOriginalActionSource is { } pending) return pending;
        return LyricsOriginalSourceKind.ManualEdit;
    }

    internal LyricsTranslationSourceKind ResolveTranslationSourceKind()
    {
        if (!Loaded || string.IsNullOrWhiteSpace(TranslationText)) return LyricsTranslationSourceKind.None;
        if (TextEquals(TranslationText, BaselineDocument.TranslationLrc ?? "")) return BaseTranslationSource;
        if (PendingActionSource is { } pending) return pending;
        return LyricsTranslationSourceKind.ManualEdit;
    }

    internal LyricsPronunciationSourceKind ResolvePronunciationSourceKind()
    {
        if (!Loaded || string.IsNullOrWhiteSpace(PronunciationText)) return LyricsPronunciationSourceKind.None;
        if (TextEquals(PronunciationText, BaselineDocument.PronunciationLrc ?? "")) return BasePronunciationSource;
        if (PendingPronunciationActionSource is { } pending) return pending;
        return LyricsPronunciationSourceKind.ManualEdit;
    }

    private void SetText(ref string current, string value, [CallerMemberName] string? propertyName = null)
    {
        if (!TextEquals(current, value))
        {
            if (!_suppressActionReset)
            {
                if (propertyName == nameof(OriginalText)) PendingOriginalActionSource = null;
                else if (propertyName == nameof(TranslationText)) PendingActionSource = null;
                else if (propertyName == nameof(PronunciationText)) PendingPronunciationActionSource = null;
            }
            if (SetProperty(ref current, value, propertyName)) Version++;
        }
    }

    internal static bool TextEquals(string left, string right) => LyricsEditorCoordinator.TextEquals(left, right);
}
