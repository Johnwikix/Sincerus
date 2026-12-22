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
using WinUIMusicPlayer.Services.Llm;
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

internal sealed record ResolvedTranslationBinding(
    string LanguageKey, string OriginalBindingKey, string OriginalSource,
    string OriginalOwnerKind, int OriginalOwnerId, long OriginalRevision,
    string OriginalHash, string SourceHash, string LocatorHash,
    string? TranslationLrc, bool Suppressed, bool Override, string Provenance,
    bool OriginalFromSidecar = false, LyricsDocument? SidecarDocument = null);

/// <summary>Editor owns its draft and revision; network responses never replace a newer draft.</summary>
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
        if (_music.Id <= 0)
        {
            var cached = OneShotLyricsCache.Load(_music.LocalTrackKey);
            var persisted = cached?.Document ?? _parser.Import(_music.EmbeddedLyrics, token: token);
            var baseOrig = string.IsNullOrWhiteSpace(persisted.Original.Content)
                ? LyricsOriginalSourceKind.None
                : cached?.SourceKind == LyricsSnapshot.AutomaticOnlineKind
                    ? LyricsOriginalSourceKind.OnlineCache
                    : cached?.SourceKind == "User"
                        ? LyricsOriginalSourceKind.Database
                        : LyricsOriginalSourceKind.Embedded;
            var baseTrans = string.IsNullOrWhiteSpace(persisted.TranslationLrc)
                ? LyricsTranslationSourceKind.None
                : cached?.SourceKind == LyricsSnapshot.AutomaticOnlineKind
                    ? LyricsTranslationSourceKind.OnlineCache
                    : cached?.SourceKind == "User"
                        ? LyricsTranslationSourceKind.Database
                        : LyricsTranslationSourceKind.Embedded;
            var basePron = string.IsNullOrWhiteSpace(persisted.PronunciationLrc)
                ? LyricsPronunciationSourceKind.None
                : cached?.SourceKind == LyricsSnapshot.AutomaticOnlineKind
                    ? LyricsPronunciationSourceKind.OnlineCache
                    : cached?.SourceKind == "User"
                        ? LyricsPronunciationSourceKind.Database
                        : LyricsPronunciationSourceKind.Embedded;
            var (baseline, finalTrans, finalLanguage) =
                await ApplyLlmCacheOverlayAsync(persisted, persisted, baseTrans, null, token);
            (baseline, basePron) = await ApplyLocalPronunciationPreviewAsync(baseline, basePron, token);
            token.ThrowIfCancellationRequested();
            CommitLoadedDraft(cached?.Revision ?? 0, 0, persisted, baseline,
                baseOrig, finalTrans, basePron, finalLanguage,
                null, null, null,
                hasVersionTranslation: false, unmatchedCliLanguage: null,
                binding: null, hasLegacy: false, diagnostic: "");
            return;
        }
        var snapshot = await ReadLibraryDocumentAsync(token);
        token.ThrowIfCancellationRequested();
        string sourceOrder = AppSettings.LyricsSourceOrder;
        var dbState = LyricsDocumentPolicy.Classify(snapshot);
        bool hasAuthoritativeDb = !snapshot.IsAutomaticCache && dbState == LyricsSemanticState.Present;
        bool hasDbDecision = !snapshot.IsAutomaticCache && LyricsDocumentPolicy.SuppressesAutomaticLyrics(dbState);

        LyricsDocument mergedBaseline = snapshot.Document;
        LyricsDocument llmLookupDoc = snapshot.Document;
        LyricsOriginalSourceKind origSource = LyricsOriginalSourceKind.None;
        LyricsTranslationSourceKind transSource = LyricsTranslationSourceKind.None;
        LyricsPronunciationSourceKind pronSource = LyricsPronunciationSourceKind.None;
        string? mergedLanguage = null;
        string? origFileName = null;
        string? transFileName = null;
        string? pronFileName = null;
        bool hasPerVersionOverlay = false;
        string? unmatchedCliLanguage = null;
        ResolvedTranslationBinding? binding = null;
        bool resolved = false;

        if (!_music.IsRemote)
        {
            for (int priority = 0; priority < LyricsSourcePriority.Count && !resolved; priority++)
            {
                token.ThrowIfCancellationRequested();
                switch (LyricsSourcePriority.GetSource(sourceOrder, priority))
                {
                    case LyricsSource.File:
                    {
                        var sidecar = await LyricsSidecarReader.ReadAsync(
                            LyricsFilePolicy.SidecarBase(_music), _parser, token,
                            AppSettings.LocalLyricsFormatOrder, AppData.SystemLanguage);
                        if (sidecar is null) break;
                        resolved = true;
                        hasPerVersionOverlay = true;
                        mergedBaseline = sidecar.Document;
                        llmLookupDoc = sidecar.Document;
                        origFileName = Path.GetFileName(sidecar.OriginalFilePath);
                        origSource = LyricsOriginalSourceKind.LocalFile;
                        if (!string.IsNullOrWhiteSpace(sidecar.Document.TranslationLrc))
                        {
                            transSource = LyricsTranslationSourceKind.LocalFile;
                            transFileName = sidecar.TranslationFilePath is not null
                                ? Path.GetFileName(sidecar.TranslationFilePath) : origFileName;
                        }
                        if (!string.IsNullOrWhiteSpace(sidecar.Document.PronunciationLrc))
                        {
                            pronSource = LyricsPronunciationSourceKind.LocalFile;
                            pronFileName = sidecar.PronunciationFilePath is not null
                                ? Path.GetFileName(sidecar.PronunciationFilePath) : origFileName;
                        }
                        var sidecarOverlay = await ApplySidecarTranslationAsync(sidecar, token);
                        if (sidecarOverlay.Matched)
                        {
                            mergedBaseline = sidecarOverlay.Baseline;
                            transSource = sidecarOverlay.BaseSource;
                            mergedLanguage = sidecarOverlay.BaseLanguage;
                            binding = sidecarOverlay.Binding;
                            if (transSource != LyricsTranslationSourceKind.LocalFile) transFileName = null;
                        }
                        else
                        {
                            unmatchedCliLanguage = sidecarOverlay.UnmatchedCliLanguage;
                            binding = sidecarOverlay.Binding;
                        }
                        break;
                    }
                    case LyricsSource.Database:
                    {
                        if (!hasAuthoritativeDb && !hasDbDecision) break;
                        resolved = true;
                        (mergedBaseline, llmLookupDoc, origSource, transSource, pronSource, mergedLanguage,
                            hasPerVersionOverlay, unmatchedCliLanguage, binding) =
                            await ApplyAcceptedTranslationAsync(snapshot, token);
                        break;
                    }
                    case LyricsSource.Online:
                    {
                        if (snapshot.SourceKind == LyricsSnapshot.AutomaticOnlineKind && _parser.HasLyrics(snapshot.Document, token))
                        {
                            resolved = true;
                            origSource = LyricsOriginalSourceKind.OnlineCache;
                            transSource = string.IsNullOrWhiteSpace(snapshot.Document.TranslationLrc)
                                ? LyricsTranslationSourceKind.None : LyricsTranslationSourceKind.OnlineCache;
                            pronSource = string.IsNullOrWhiteSpace(snapshot.Document.PronunciationLrc)
                                ? LyricsPronunciationSourceKind.None : LyricsPronunciationSourceKind.OnlineCache;
                        }
                        break;
                    }
                    case LyricsSource.FeiNiu:
                    {
                        if (snapshot.SourceKind == LyricsSnapshot.FeiNiuKind && _parser.HasLyrics(snapshot.Document, token))
                        {
                            resolved = true;
                            origSource = LyricsOriginalSourceKind.FeiNiuCache;
                            transSource = string.IsNullOrWhiteSpace(snapshot.Document.TranslationLrc)
                                ? LyricsTranslationSourceKind.None : LyricsTranslationSourceKind.FeiNiuCache;
                            pronSource = string.IsNullOrWhiteSpace(snapshot.Document.PronunciationLrc)
                                ? LyricsPronunciationSourceKind.None : LyricsPronunciationSourceKind.FeiNiuCache;
                        }
                        break;
                    }
                }
            }
        }

        if (!resolved)
        {
            (mergedBaseline, llmLookupDoc, origSource, transSource, pronSource, mergedLanguage,
                hasPerVersionOverlay, unmatchedCliLanguage, binding) =
                await ApplyAcceptedTranslationAsync(snapshot, token);
            if (binding is { OriginalFromSidecar: true, SidecarDocument: { } matchedSidecar })
            {
                origSource = LyricsOriginalSourceKind.LocalFile;
                hasPerVersionOverlay = true;
                if (!string.IsNullOrWhiteSpace(matchedSidecar.PronunciationLrc))
                    pronSource = LyricsPronunciationSourceKind.LocalFile;
            }
        }

        token.ThrowIfCancellationRequested();
        bool suppressed = binding?.Suppressed == true;
        (mergedBaseline, transSource, mergedLanguage) =
            await ApplyLlmCacheOverlayAsync(mergedBaseline, llmLookupDoc, transSource, mergedLanguage, token, suppressed);
        if (transSource == LyricsTranslationSourceKind.LlmCache) transFileName = null;
        (mergedBaseline, pronSource) = await ApplyLocalPronunciationPreviewAsync(mergedBaseline, pronSource, token);
        if (pronSource != LyricsPronunciationSourceKind.LocalFile) pronFileName = null;
        token.ThrowIfCancellationRequested();
        var legacy = await _database.GetDbConnection().FindAsync<MusicLyrics>(_music.Id);
        token.ThrowIfCancellationRequested();
        CommitLoadedDraft(snapshot.Revision, snapshot.OwnerId, snapshot.Document, mergedBaseline,
            origSource, transSource, pronSource, mergedLanguage,
            origFileName, transFileName, pronFileName,
            hasPerVersionOverlay, unmatchedCliLanguage, binding, legacy is not null, snapshot.Diagnostic);
    }

    private async Task<(LyricsDocument Baseline, LyricsPronunciationSourceKind Source)> ApplyLocalPronunciationPreviewAsync(
        LyricsDocument baseline, LyricsPronunciationSourceKind source, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(baseline.PronunciationLrc) || _generatePronunciation is null ||
            !AppSettings.IsLyricsPronunciationEnabled || !_parser.HasLyrics(baseline, token))
            return (baseline, source);
        if (!LyricsLanguagePolicy.IsEnabledForDocument(baseline))
            return (baseline, source);
        try
        {
            string? generated = await _generatePronunciation(baseline, _music.Duration.TotalMilliseconds, token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(generated))
                return (baseline with { PronunciationLrc = generated }, LyricsPronunciationSourceKind.LocalGenerated);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { }
        return (baseline, source);
    }

    private async Task<(bool Matched, LyricsDocument Baseline, LyricsTranslationSourceKind BaseSource,
        string? BaseLanguage, string? UnmatchedCliLanguage, ResolvedTranslationBinding? Binding)>
        ApplySidecarTranslationAsync(LocalSidecarReadResult sidecar, CancellationToken token)
    {
        LyricsDocument baseline = sidecar.Document;
        LyricsTranslationSourceKind baseSource = string.IsNullOrWhiteSpace(baseline.TranslationLrc)
            ? LyricsTranslationSourceKind.None : LyricsTranslationSourceKind.LocalFile;
        string? baseLanguage = null;
        string? unmatchedCliLanguage = null;
        ResolvedTranslationBinding? resolvedBinding = null;

        string preferred = LyricsDocumentPolicy.CanonicalLanguage(_llm?.CurrentTargetLanguage ?? "简体中文");
        string sourceHash = sidecar.OriginalByteHash;
        string locatorHash = LyricsDocumentPolicy.FileLocatorHash(sidecar.Document.Original.Content);
        var display = PrepareDisplay(sidecar.Document, token);
        double durationMs = _music.Duration.TotalMilliseconds;

        var rows = await _database.Lyrics.GetTranslationsAsync(_music.Id, token).ConfigureAwait(false);
        int preferredIndex = rows.FindIndex(r => string.Equals(r.LanguageKey, preferred, StringComparison.Ordinal));
        if (preferredIndex > 0)
        {
            var first = rows[preferredIndex];
            rows.RemoveAt(preferredIndex);
            rows.Insert(0, first);
        }

        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.OriginalSource != LyricsDocumentPolicy.SourceFile) continue;
            if (!string.Equals(sourceHash, row.SourceHash, StringComparison.Ordinal) ||
                !string.Equals(locatorHash, row.LocatorHash, StringComparison.Ordinal))
            {
                if (row.Suppressed == 0) unmatchedCliLanguage ??= row.LanguageKey;
                continue;
            }
            var prepared = LyricsTranslationPipeline.Prepare(_parser, display, durationMs, row.LanguageKey, false, token);
            if (prepared?.OriginalHash != row.OriginalHash)
            {
                if (row.Suppressed == 0) unmatchedCliLanguage ??= row.LanguageKey;
                continue;
            }
            string? text = row.Suppressed != 0 ? null : row.TranslationLrc;
            if (row.Suppressed == 0 && row.StorageKind == LyricsDocumentPolicy.StorageFile)
                text = await TryReadVerifiedTranslatedFileAsync(row, display, token).ConfigureAwait(false);
            if (row.Suppressed != 0)
            {
                baseline = sidecar.Document with { TranslationLrc = null };
                resolvedBinding = new(row.LanguageKey, row.OriginalBindingKey, row.OriginalSource, row.OriginalOwnerKind,
                    row.OriginalOwnerId, 0, row.OriginalHash, row.SourceHash, row.LocatorHash, null, true, true, row.Provenance,
                    true, sidecar.Document);
                return (true, baseline, LyricsTranslationSourceKind.None, row.LanguageKey, null, resolvedBinding);
            }
            if (!string.IsNullOrWhiteSpace(text) && (string.IsNullOrWhiteSpace(baseline.TranslationLrc) || row.Override != 0))
            {
                baseline = sidecar.Document with { TranslationLrc = text };
                baseSource = row.Provenance == LyricsDocumentPolicy.AutomationKind
                    ? LyricsTranslationSourceKind.Cli
                    : LyricsTranslationSourceKind.Database;
                resolvedBinding = new(row.LanguageKey, row.OriginalBindingKey, row.OriginalSource, row.OriginalOwnerKind,
                    row.OriginalOwnerId, 0, row.OriginalHash, row.SourceHash, row.LocatorHash, text, false, row.Override != 0, row.Provenance,
                    true, sidecar.Document);
                return (true, baseline, baseSource, row.LanguageKey, null, resolvedBinding);
            }
        }

        var defaultPrepared = LyricsTranslationPipeline.Prepare(_parser, display, durationMs, preferred, false, token);
        if (defaultPrepared is not null)
        {
            string bindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                LyricsDocumentPolicy.SourceFile, LyricsDocumentPolicy.OwnerFile, _music.Id,
                sourceHash, locatorHash, defaultPrepared.OriginalHash);
            resolvedBinding = new(preferred, bindingKey, LyricsDocumentPolicy.SourceFile, LyricsDocumentPolicy.OwnerFile,
                _music.Id, 0, defaultPrepared.OriginalHash, sourceHash, locatorHash, null, false, false, LyricsDocumentPolicy.UserKind,
                true, sidecar.Document);
        }
        return (false, baseline, baseSource, baseLanguage, unmatchedCliLanguage, resolvedBinding);
    }

    private static LyricsOriginalSourceKind MapOriginalSource(LyricsSnapshot snapshot, LyricsSemanticState state) => state switch
    {
        LyricsSemanticState.Instrumental => LyricsOriginalSourceKind.Instrumental,
        LyricsSemanticState.Cleared => LyricsOriginalSourceKind.Cleared,
        LyricsSemanticState.Present => snapshot.SourceKind == LyricsSnapshot.AutomaticOnlineKind
            ? LyricsOriginalSourceKind.OnlineCache
            : snapshot.SourceKind == LyricsSnapshot.FeiNiuKind
                ? LyricsOriginalSourceKind.FeiNiuCache
                : snapshot.SourceKind == LyricsDocumentPolicy.AutomationKind
                    ? LyricsOriginalSourceKind.Cli
                    : snapshot.SourceKind == "Embedded"
                        ? LyricsOriginalSourceKind.Embedded
                        : LyricsOriginalSourceKind.Database,
        _ => LyricsOriginalSourceKind.None
    };

    private static LyricsPronunciationSourceKind MapPronunciationSource(LyricsSnapshot snapshot, string? pronunciationLrc)
    {
        if (string.IsNullOrWhiteSpace(pronunciationLrc)) return LyricsPronunciationSourceKind.None;
        return snapshot.SourceKind == LyricsSnapshot.AutomaticOnlineKind
            ? LyricsPronunciationSourceKind.OnlineCache
            : snapshot.SourceKind == LyricsSnapshot.FeiNiuKind
                ? LyricsPronunciationSourceKind.FeiNiuCache
                : snapshot.SourceKind == LyricsDocumentPolicy.AutomationKind
                    ? LyricsPronunciationSourceKind.Cli
                    : snapshot.SourceKind == "Embedded"
                        ? LyricsPronunciationSourceKind.Embedded
                        : LyricsPronunciationSourceKind.Database;
    }

    private async Task<(LyricsDocument Baseline, LyricsDocument LlmLookupDoc, LyricsOriginalSourceKind OrigSource,
        LyricsTranslationSourceKind BaseSource, LyricsPronunciationSourceKind PronSource,
        string? BaseLanguage, bool HasVersionTranslation, string? UnmatchedCliLanguage, ResolvedTranslationBinding? Binding)>
        ApplyAcceptedTranslationAsync(LyricsSnapshot snapshot, CancellationToken token)
    {
        LyricsDocument persisted = snapshot.Document;
        LyricsDocument baseline = persisted;
        LyricsDocument llmLookupDoc = persisted;
        var state = LyricsDocumentPolicy.Classify(snapshot);
        LyricsOriginalSourceKind origSource = MapOriginalSource(snapshot, state);
        LyricsPronunciationSourceKind pronSource = MapPronunciationSource(snapshot, persisted.PronunciationLrc);
        LyricsTranslationSourceKind baseSource = string.IsNullOrWhiteSpace(persisted.TranslationLrc)
            ? LyricsTranslationSourceKind.None
            : snapshot.SourceKind == LyricsSnapshot.FeiNiuKind
                ? LyricsTranslationSourceKind.FeiNiuCache
                : snapshot.IsAutomaticCache
                    ? LyricsTranslationSourceKind.OnlineCache
                    : snapshot.SourceKind == LyricsDocumentPolicy.AutomationKind
                        ? LyricsTranslationSourceKind.Cli
                        : snapshot.SourceKind == "Embedded"
                            ? LyricsTranslationSourceKind.Embedded
                            : LyricsTranslationSourceKind.Database;
        string? baseLanguage = null;
        bool hasVersionTranslation = false;
        string? unmatchedCliLanguage = null;
        ResolvedTranslationBinding? resolvedBinding = null;

        if (_music.IsRemote || _music.Id <= 0)
            return (baseline, llmLookupDoc, origSource, baseSource, pronSource, baseLanguage, hasVersionTranslation, unmatchedCliLanguage, resolvedBinding);

        var rows = await _database.Lyrics.GetTranslationsAsync(_music.Id, token).ConfigureAwait(false);
        if (rows.Count == 0)
            return (baseline, llmLookupDoc, origSource, baseSource, pronSource, baseLanguage, hasVersionTranslation, unmatchedCliLanguage, resolvedBinding);

        string preferred = LyricsDocumentPolicy.CanonicalLanguage(_llm?.CurrentTargetLanguage ?? "简体中文");
        int preferredIndex = rows.FindIndex(r => string.Equals(r.LanguageKey, preferred, StringComparison.Ordinal));
        if (preferredIndex > 0)
        {
            var first = rows[preferredIndex];
            rows.RemoveAt(preferredIndex);
            rows.Insert(0, first);
        }

        bool hasDbOriginal = state == LyricsSemanticState.Present && _parser.HasLyrics(snapshot.Document, token);
        double durationMs = _music.Duration.TotalMilliseconds;
        LyricsDocument? cachedDbDisplayDoc = null;

        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.OriginalSource == LyricsDocumentPolicy.SourceDatabase && hasDbOriginal)
            {
                int expectedOwnerId = row.OriginalOwnerKind == LyricsDocumentPolicy.OwnerVersion ? -row.OriginalOwnerId : row.OriginalOwnerId;
                if (snapshot.OwnerId != expectedOwnerId) continue;
                string sourceHash = LyricsDocumentPolicy.Digest(snapshot.Document.Original.Content);
                string locatorHash = LyricsDocumentPolicy.DatabaseLocatorHash(snapshot.SourceKind, snapshot.SourceKey);
                if (sourceHash != row.SourceHash || locatorHash != row.LocatorHash) continue;
                cachedDbDisplayDoc ??= PrepareDisplay(snapshot.Document, token);
                var prepared = LyricsTranslationPipeline.Prepare(_parser, cachedDbDisplayDoc, durationMs, row.LanguageKey, false, token);
                if (prepared?.OriginalHash != row.OriginalHash) continue;
                string bindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                    row.OriginalSource, row.OriginalOwnerKind, row.OriginalOwnerId, sourceHash, locatorHash, prepared.OriginalHash);
                if (bindingKey != row.OriginalBindingKey) continue;

                string? text = row.Suppressed != 0 ? null : row.TranslationLrc;
                if (row.Suppressed == 0 && row.StorageKind == LyricsDocumentPolicy.StorageFile)
                    text = await TryReadVerifiedTranslatedFileAsync(row, cachedDbDisplayDoc, token).ConfigureAwait(false);
                if (row.Suppressed != 0)
                {
                    baseline = baseline with { TranslationLrc = null };
                    baseSource = LyricsTranslationSourceKind.None;
                    baseLanguage = row.LanguageKey;
                    hasVersionTranslation = true;
                    resolvedBinding = new(row.LanguageKey, bindingKey, row.OriginalSource, row.OriginalOwnerKind, row.OriginalOwnerId,
                        snapshot.Revision, prepared.OriginalHash, sourceHash, locatorHash, null, true, true, row.Provenance);
                    break;
                }
                if (!string.IsNullOrWhiteSpace(text) && (string.IsNullOrWhiteSpace(baseline.TranslationLrc) || row.Override != 0))
                {
                    baseline = baseline with { TranslationLrc = text };
                    baseSource = row.Provenance == LyricsDocumentPolicy.AutomationKind
                        ? LyricsTranslationSourceKind.Cli
                        : LyricsTranslationSourceKind.Database;
                    baseLanguage = row.LanguageKey;
                    hasVersionTranslation = true;
                    resolvedBinding = new(row.LanguageKey, bindingKey, row.OriginalSource, row.OriginalOwnerKind, row.OriginalOwnerId,
                        snapshot.Revision, prepared.OriginalHash, sourceHash, locatorHash, text, false, row.Override != 0, row.Provenance);
                    break;
                }
            }
            else if (row.OriginalSource == LyricsDocumentPolicy.SourceFile && !hasDbOriginal)
            {
                var sidecarDoc = await TryReadMatchingSidecarOriginalAsync(row, token).ConfigureAwait(false);
                if (sidecarDoc is null)
                {
                    if (row.Suppressed == 0) unmatchedCliLanguage ??= row.LanguageKey;
                    continue;
                }
                var display = PrepareDisplay(sidecarDoc, token);
                string? text = row.Suppressed != 0 ? null : row.TranslationLrc;
                if (row.Suppressed == 0 && row.StorageKind == LyricsDocumentPolicy.StorageFile)
                    text = await TryReadVerifiedTranslatedFileAsync(row, display, token).ConfigureAwait(false);
                if (row.Suppressed != 0)
                {
                    baseline = sidecarDoc with { TranslationLrc = null };
                    llmLookupDoc = sidecarDoc;
                    baseSource = LyricsTranslationSourceKind.None;
                    baseLanguage = row.LanguageKey;
                    hasVersionTranslation = true;
                    resolvedBinding = new(row.LanguageKey, row.OriginalBindingKey, row.OriginalSource, row.OriginalOwnerKind, row.OriginalOwnerId,
                        0, row.OriginalHash, row.SourceHash, row.LocatorHash, null, true, true, row.Provenance, true, sidecarDoc);
                    break;
                }
                if (!string.IsNullOrWhiteSpace(text))
                {
                    baseline = sidecarDoc with { TranslationLrc = text };
                    llmLookupDoc = sidecarDoc;
                    baseSource = row.Provenance == LyricsDocumentPolicy.AutomationKind
                        ? LyricsTranslationSourceKind.Cli
                        : LyricsTranslationSourceKind.Database;
                    baseLanguage = row.LanguageKey;
                    hasVersionTranslation = true;
                    resolvedBinding = new(row.LanguageKey, row.OriginalBindingKey, row.OriginalSource, row.OriginalOwnerKind, row.OriginalOwnerId,
                        0, row.OriginalHash, row.SourceHash, row.LocatorHash, text, false, row.Override != 0, row.Provenance, true, sidecarDoc);
                    break;
                }
            }
        }
        if (resolvedBinding is null && hasDbOriginal)
        {
            string sourceHash = LyricsDocumentPolicy.Digest(snapshot.Document.Original.Content);
            string locatorHash = LyricsDocumentPolicy.DatabaseLocatorHash(snapshot.SourceKind, snapshot.SourceKey);
            cachedDbDisplayDoc ??= PrepareDisplay(snapshot.Document, token);
            var prepared = LyricsTranslationPipeline.Prepare(_parser, cachedDbDisplayDoc, durationMs, preferred, false, token);
            if (prepared is not null)
            {
                string origOwnerKind = snapshot.OwnerId < 0 ? LyricsDocumentPolicy.OwnerVersion : LyricsDocumentPolicy.OwnerSong;
                int origOwnerId = Math.Abs(snapshot.OwnerId);
                string bindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                    LyricsDocumentPolicy.SourceDatabase, origOwnerKind, origOwnerId, sourceHash, locatorHash, prepared.OriginalHash);
                resolvedBinding = new(preferred, bindingKey, LyricsDocumentPolicy.SourceDatabase, origOwnerKind, origOwnerId,
                    snapshot.Revision, prepared.OriginalHash, sourceHash, locatorHash, null, false, false, LyricsDocumentPolicy.UserKind);
            }
        }
        return (baseline, llmLookupDoc, origSource, baseSource, pronSource, baseLanguage, hasVersionTranslation, unmatchedCliLanguage, resolvedBinding);
    }

    private LyricsDocument PrepareDisplay(LyricsDocument document, CancellationToken token) =>
        AppSettings.AutoSeparateLyricTranslation
            ? _parser.SeparateMixedTranslation(document, AppData.SystemLanguage, token)
            : document;

    private async Task<string?> TryReadVerifiedTranslatedFileAsync(LyricsTranslationRecord row, LyricsDocument display, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(row.TranslationPathHash) || string.IsNullOrWhiteSpace(row.TranslationFileHash) ||
            string.IsNullOrWhiteSpace(_music.Path)) return null;
        string path = LyricsDocumentPolicy.SidecarTranslatedLrcPath(_music.Path);
        if (!string.Equals(LyricsDocumentPolicy.CanonicalPathHash(path), row.TranslationPathHash, StringComparison.Ordinal) ||
            !File.Exists(path)) return null;
        try
        {
            var (content, byteHash) = await LyricsFilePolicy.ReadSourceAsync(path, token).ConfigureAwait(false);
            if (!string.Equals(byteHash, row.TranslationFileHash, StringComparison.Ordinal)) return null;
            string normalized = _parser.NormalizeTranslation(content, token);
            return LyricsParser.IsReadableTranslationLrc(normalized, token) && _parser.CanAlignTranslation(display, normalized, token)
                ? normalized : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or
            OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private async Task<LyricsDocument?> TryReadMatchingSidecarOriginalAsync(LyricsTranslationRecord row, CancellationToken token)
    {
        string basePath = LyricsFilePolicy.SidecarBase(_music);
        if (string.IsNullOrWhiteSpace(basePath)) return null;
        double durationMs = _music.Duration.TotalMilliseconds;
        foreach (string ext in LyricsFilePolicy.Extensions(AppSettings.LocalLyricsFormatOrder))
        {
            token.ThrowIfCancellationRequested();
            string file = Path.ChangeExtension(basePath, ext);
            if (!File.Exists(file)) continue;
            try
            {
                var (content, byteHash) = await LyricsFilePolicy.ReadSourceAsync(file, token).ConfigureAwait(false);
                if (!string.Equals(byteHash, row.SourceHash, StringComparison.Ordinal)) continue;
                if (!string.Equals(LyricsDocumentPolicy.FileLocatorHash(content), row.LocatorHash, StringComparison.Ordinal)) continue;
                var document = _parser.Import(content, token: token, preferredLanguage: AppData.SystemLanguage);
                if (!_parser.HasLyrics(document, token)) continue;
                var display = PrepareDisplay(document, token);
                var prepared = LyricsTranslationPipeline.Prepare(_parser, display, durationMs, row.LanguageKey, false, token);
                if (prepared?.OriginalHash == row.OriginalHash) return document;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or
                OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException or System.Xml.XmlException) { }
        }
        return null;
    }

    private async Task<(LyricsDocument Baseline, LyricsTranslationSourceKind BaseSource, string? BaseLanguage)>
        ApplyLlmCacheOverlayAsync(LyricsDocument baseline, LyricsDocument llmLookupDoc,
            LyricsTranslationSourceKind baseSource, string? baseLanguage, CancellationToken token, bool suppressed = false)
    {
        if (_llm is null || !_parser.HasLyrics(llmLookupDoc, token))
            return (baseline, baseSource, baseLanguage);
        (string? cachedLrc, string? cachedLang, bool isManualOverride) =
            await _llm.TryGetCachedTranslationEntryAsync(_music, llmLookupDoc, token);
        bool hasAuthoritative = !string.IsNullOrWhiteSpace(baseline.TranslationLrc);
        if (!string.IsNullOrWhiteSpace(cachedLrc) && (isManualOverride || (!hasAuthoritative && !suppressed)))
        {
            baseline = baseline with { TranslationLrc = cachedLrc };
            baseSource = LyricsTranslationSourceKind.LlmCache;
            baseLanguage = cachedLang;
        }
        return (baseline, baseSource, baseLanguage);
    }

    private void CommitLoadedDraft(long revision, int ownerId, LyricsDocument persisted, LyricsDocument baseline,
        LyricsOriginalSourceKind origSource, LyricsTranslationSourceKind baseSource, LyricsPronunciationSourceKind pronSource,
        string? baseLanguage, string? origFileName, string? transFileName, string? pronFileName,
        bool hasVersionTranslation, string? unmatchedCliLanguage, ResolvedTranslationBinding? binding, bool hasLegacy, string diagnostic)
    {
        _revision = revision;
        _ownerId = ownerId;
        _persistedDocument = persisted;
        _baselineDocument = baseline;
        _draft.HasPerVersionOverlay = hasVersionTranslation;
        _draft.BaseOriginalSource = origSource;
        _draft.BaseTranslationSource = baseSource;
        _draft.BasePronunciationSource = pronSource;
        _draft.BaseTranslationLanguage = baseLanguage;
        _draft.BaseOriginalFileName = origFileName;
        _draft.BaseTranslationFileName = transFileName;
        _draft.BasePronunciationFileName = pronFileName;
        _draft.UnmatchedCliLanguage = unmatchedCliLanguage;
        _draft.TranslationBinding = binding;
        _draft.PendingOriginalActionSource = null;
        _draft.PendingActionSource = null;
        _draft.PendingPronunciationActionSource = null;
        if (_draftVersion == 0) SetDocument(baseline);
        HasLegacy = hasLegacy;
        Error = diagnostic.Length == 0 ? "" : ToolUtils.GetString("LyricsMigrationDiagnostic");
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

    /// <summary>复用同组默认歌词草稿；版本覆盖仍保持独立。</summary>
    public void ShareDraftWith(LyricsEditorViewModel source)
    {
        if (ReferenceEquals(_draft, source._draft) || _music.HasVersionLyrics || source._music.HasVersionLyrics ||
            _music.SongId <= 0 || _music.SongId != source._music.SongId || HasChanges ||
            _draft.HasPerVersionOverlay || source._draft.HasPerVersionOverlay) return;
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
        ResolvedTranslationBinding? Binding);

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
            _draft.BaseTranslationSource, _draft.BasePronunciationSource, _draft.TranslationBinding);
        var database = _database;
        var parser = _parser;
        var llm = _llm;
        return _tasks.TryRunCommittedAsync(() => SaveDatabaseSnapshotAsync(database, parser, llm, snapshot, saved, failed), out operation);
    }

    private static (LyricsFieldChanges Changes, bool ClearLanguageTranslation, string? NormalizedLanguageTranslation, ResolvedTranslationBinding? EffectiveBinding)
        ClassifyDraftChanges(LyricsParser parser, LyricsDocument persisted, LyricsDocument baseline,
            string original, string translation, string pronunciation,
            LyricsTranslationSourceKind baseSource, ResolvedTranslationBinding? binding,
            int ownerId, double durationMs, CancellationToken token)
    {
        bool origChanged = !LyricsEditDraft.TextEquals(original, baseline.Original.Content);
        bool transChanged = !LyricsEditDraft.TextEquals(translation, baseline.TranslationLrc ?? "");
        bool pronChanged = !LyricsEditDraft.TextEquals(pronunciation, baseline.PronunciationLrc ?? "");
        if (!origChanged && !transChanged && !pronChanged)
            return (default, false, null, binding);

        bool explicitClear = origChanged && string.IsNullOrWhiteSpace(original);
        bool isLanguageScoped = binding is not null &&
            (binding.TranslationLrc is not null || binding.Suppressed ||
             binding.OriginalSource == LyricsDocumentPolicy.SourceFile ||
             (baseSource is LyricsTranslationSourceKind.Cli or LyricsTranslationSourceKind.LlmCache &&
              string.IsNullOrWhiteSpace(persisted.TranslationLrc)));

        if (!origChanged && !pronChanged && transChanged && isLanguageScoped)
        {
            bool clear = string.IsNullOrWhiteSpace(translation);
            string? normalized = clear ? null : parser.NormalizeTranslation(translation, token);
            return (new LyricsFieldChanges(false, false, true, false), clear, normalized, binding);
        }

        bool nativeTransChanged = transChanged && !isLanguageScoped;
        bool retainLanguageOnOriginalEdit = origChanged && !explicitClear && isLanguageScoped &&
            (!string.IsNullOrWhiteSpace(translation) || transChanged);
        bool langTransChanged = (transChanged && isLanguageScoped) || retainLanguageOnOriginalEdit;
        bool clearLang = langTransChanged && string.IsNullOrWhiteSpace(translation);
        string? normLang = langTransChanged && !clearLang
            ? parser.NormalizeTranslation(translation, token) : null;
        var effectiveBinding = binding;
        if (origChanged && !explicitClear && langTransChanged && binding is not null)
        {
            var newDoc = parser.Import(original, null, token: token);
            string newSourceHash = LyricsDocumentPolicy.Digest(newDoc.Original.Content);
            string newLocatorHash = LyricsDocumentPolicy.DatabaseLocatorHash(LyricsDocumentPolicy.UserKind, "");
            var prepared = LyricsTranslationPipeline.Prepare(parser, newDoc, durationMs, binding.LanguageKey, false, token);
            string newOriginalHash = prepared?.OriginalHash ?? newSourceHash;
            string newOwnerKind = ownerId < 0 ? LyricsDocumentPolicy.OwnerVersion : LyricsDocumentPolicy.OwnerSong;
            int newOwnerId = Math.Abs(ownerId);
            string newBindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                LyricsDocumentPolicy.SourceDatabase, newOwnerKind, newOwnerId, newSourceHash, newLocatorHash, newOriginalHash);
            effectiveBinding = binding with
            {
                OriginalBindingKey = newBindingKey,
                OriginalSource = LyricsDocumentPolicy.SourceDatabase,
                OriginalOwnerKind = newOwnerKind,
                OriginalOwnerId = newOwnerId,
                OriginalRevision = binding.OriginalRevision + 1,
                OriginalHash = newOriginalHash,
                SourceHash = newSourceHash,
                LocatorHash = newLocatorHash
            };
        }
        return (new LyricsFieldChanges(origChanged, nativeTransChanged, langTransChanged, pronChanged, explicitClear),
            clearLang, normLang, effectiveBinding);
    }

    private static async Task SaveDatabaseSnapshotAsync(MusicDatabaseService database, LyricsParser parser,
        ILlmTranslationService? llm, DatabaseSaveSnapshot snapshot, Action saved, Action<Exception> failed)
    {
        // 先把任务登记完并发出关闭请求；解析、文件缓存与数据库工作均不延迟点击响应。
        await Task.Yield();
        try
        {
            var (changes, clearLang, normLang, effectiveBinding) = await Task.Run(() =>
                ClassifyDraftChanges(parser, snapshot.PersistedDocument, snapshot.BaselineDocument,
                    snapshot.Original, snapshot.Translation, snapshot.Pronunciation,
                    snapshot.BaseTranslationSource, snapshot.Binding, snapshot.OwnerId,
                    snapshot.Metadata.Duration.TotalMilliseconds, CancellationToken.None));
            var document = changes.MutatesOriginalDocument ? await Task.Run(() =>
            {
                string? nativeTrans = changes.LanguageTranslationChanged
                    ? snapshot.PersistedDocument.TranslationLrc
                    : snapshot.Translation;
                string? pronToSave = snapshot.BasePronunciationSource == LyricsPronunciationSourceKind.LocalGenerated && !changes.PronunciationChanged
                    ? snapshot.PersistedDocument.PronunciationLrc
                    : snapshot.Pronunciation;
                var imported = parser.Import(snapshot.Original, nativeTrans, pronunciation: pronToSave);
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
                var b = effectiveBinding;
                await database.SaveDetailsFieldsAsync(snapshot.Metadata, document, snapshot.Revision, changes, CancellationToken.None,
                    expectedOwnerId: snapshot.OwnerId, cover: snapshot.Cover,
                    languageKey: b?.LanguageKey, originalBindingKey: b?.OriginalBindingKey,
                    originalSource: b?.OriginalSource, originalOwnerKind: b?.OriginalOwnerKind,
                    originalOwnerId: b?.OriginalOwnerId ?? 0, originalRevision: b?.OriginalRevision ?? 0,
                    originalHash: b?.OriginalHash, sourceHash: b?.SourceHash, locatorHash: b?.LocatorHash,
                    languageTranslationLrc: normLang, clearLanguageTranslation: clearLang);
            }
            else if (changes.AnyChanged)
            {
                var b = effectiveBinding;
                if (!await database.Lyrics.SaveFieldsAsync(snapshot.Metadata.Id, document, snapshot.Revision, "User", changes,
                    expectedOwnerId: snapshot.OwnerId,
                    languageKey: b?.LanguageKey, originalBindingKey: b?.OriginalBindingKey,
                    originalSource: b?.OriginalSource, originalOwnerKind: b?.OriginalOwnerKind,
                    originalOwnerId: b?.OriginalOwnerId ?? 0, originalRevision: b?.OriginalRevision ?? 0,
                    originalHash: b?.OriginalHash, sourceHash: b?.SourceHash, locatorHash: b?.LocatorHash,
                    languageTranslationLrc: normLang, clearLanguageTranslation: clearLang))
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
            var (changes, clearLang, normLang, effectiveBinding) = await Task.Run(() =>
                ClassifyDraftChanges(_parser, _persistedDocument, _baselineDocument,
                    original, translation, pronunciation, _draft.BaseTranslationSource, binding,
                    _ownerId, _music.Duration.TotalMilliseconds, token), token);
            binding = effectiveBinding;
            // Unknown legacy content remains authoritative when only metadata or language-specific translation is edited.
            var document = changes.MutatesOriginalDocument
                ? await Task.Run(() =>
                {
                    string? nativeTrans = changes.LanguageTranslationChanged ? _persistedDocument.TranslationLrc : translation;
                    string? pronToSave = _draft.BasePronunciationSource == LyricsPronunciationSourceKind.LocalGenerated && !changes.PronunciationChanged
                        ? _persistedDocument.PronunciationLrc
                        : pronunciation;
                    return _parser.Import(original, nativeTrans, token: token, pronunciation: pronToSave);
                }, token)
                : _persistedDocument;
            token.ThrowIfCancellationRequested();
            if (draft != _draftVersion) throw new InvalidOperationException("LyricsEditConflict");
            if (changes.MutatesOriginalDocument)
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
                if (changes.LanguageTranslationChanged && !changes.MutatesOriginalDocument && binding is not null)
                {
                    if (!await _database.Lyrics.SaveFieldsAsync(_music.Id, document, _revision, "User", changes, token: token,
                        expectedOwnerId: _ownerId, languageKey: binding.LanguageKey, originalBindingKey: binding.OriginalBindingKey,
                        originalSource: binding.OriginalSource, originalOwnerKind: binding.OriginalOwnerKind,
                        originalOwnerId: binding.OriginalOwnerId, originalRevision: binding.OriginalRevision,
                        originalHash: binding.OriginalHash, sourceHash: binding.SourceHash, locatorHash: binding.LocatorHash,
                        languageTranslationLrc: normLang, clearLanguageTranslation: clearLang))
                        throw new InvalidOperationException("LyricsEditConflict");
                }
                await _database.QueueMetadataWriteAsync(metadataDraft ?? _music, cover, document, _revision, token,
                    lyricsChanged: changes.MutatesOriginalDocument, expectedOwnerId: _ownerId);
            }
            else if (metadataDraft is not null)
                await _database.SaveDetailsFieldsAsync(metadataDraft, document, _revision, changes, token,
                    expectedOwnerId: _ownerId, cover: cover,
                    languageKey: binding?.LanguageKey, originalBindingKey: binding?.OriginalBindingKey,
                    originalSource: binding?.OriginalSource, originalOwnerKind: binding?.OriginalOwnerKind,
                    originalOwnerId: binding?.OriginalOwnerId ?? 0, originalRevision: binding?.OriginalRevision ?? 0,
                    originalHash: binding?.OriginalHash, sourceHash: binding?.SourceHash, locatorHash: binding?.LocatorHash,
                    languageTranslationLrc: normLang, clearLanguageTranslation: clearLang);
            else if (changes.AnyChanged && !await _database.Lyrics.SaveFieldsAsync(_music.Id, document, _revision, "User", changes,
                token: token, expectedOwnerId: _ownerId,
                languageKey: binding?.LanguageKey, originalBindingKey: binding?.OriginalBindingKey,
                originalSource: binding?.OriginalSource, originalOwnerKind: binding?.OriginalOwnerKind,
                originalOwnerId: binding?.OriginalOwnerId ?? 0, originalRevision: binding?.OriginalRevision ?? 0,
                originalHash: binding?.OriginalHash, sourceHash: binding?.SourceHash, locatorHash: binding?.LocatorHash,
                languageTranslationLrc: normLang, clearLanguageTranslation: clearLang))
                throw new InvalidOperationException("LyricsEditConflict");
            await NotifyTranslationSavedAsync(_llm, _persistedDocument, document);
            if (changes.MutatesOriginalDocument || _music.Id <= 0) _revision++;
            if (changes.AnyChanged)
            {
                if (changes.MutatesOriginalDocument) _persistedDocument = document;
                bool keepLocalGenPron = _draft.BasePronunciationSource == LyricsPronunciationSourceKind.LocalGenerated && !changes.PronunciationChanged;
                _baselineDocument = document with
                {
                    TranslationLrc = changes.LanguageTranslationChanged ? normLang : document.TranslationLrc,
                    PronunciationLrc = keepLocalGenPron ? _baselineDocument.PronunciationLrc : document.PronunciationLrc
                };
                if (changes.MutatesOriginalDocument)
                {
                    _draft.BaseOriginalFileName = null;
                    _draft.BaseOriginalSource = string.IsNullOrWhiteSpace(document.Original.Content)
                        ? LyricsOriginalSourceKind.Cleared : LyricsOriginalSourceKind.Database;
                }
                if (!keepLocalGenPron && changes.MutatesOriginalDocument)
                {
                    _draft.BasePronunciationFileName = null;
                    _draft.BasePronunciationSource = string.IsNullOrWhiteSpace(document.PronunciationLrc)
                        ? LyricsPronunciationSourceKind.None : LyricsPronunciationSourceKind.Database;
                }
                _draft.HasPerVersionOverlay = (changes.LanguageTranslationChanged && !clearLang) || _draft.BaseOriginalSource == LyricsOriginalSourceKind.LocalFile;
                _draft.UnmatchedCliLanguage = null;
                _draft.BaseTranslationFileName = null;
                _draft.PendingOriginalActionSource = null;
                _draft.PendingActionSource = null;
                _draft.PendingPronunciationActionSource = null;
                _draft.BaseTranslationSource = changes.LanguageTranslationChanged
                    ? (clearLang ? LyricsTranslationSourceKind.None : LyricsTranslationSourceKind.Database)
                    : (string.IsNullOrWhiteSpace(document.TranslationLrc) ? LyricsTranslationSourceKind.None : LyricsTranslationSourceKind.Database);
                _draft.BaseTranslationLanguage = changes.LanguageTranslationChanged ? binding?.LanguageKey : null;
                if (binding is not null && changes.LanguageTranslationChanged)
                    _draft.TranslationBinding = binding with { TranslationLrc = normLang, Suppressed = clearLang, Override = true, Provenance = LyricsDocumentPolicy.UserKind };
                NotifyAllSourcesChanged();
            }
            LastCommittedMetadata = metadataDraft;
            // A binding notification can arrive after the transaction commits. Treat an
            // unchanged text snapshot as success even if that notification bumped the
            // draft counter; a real edit during the transaction still keeps the window open.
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

    // WinUI TextBox can write back a different CR/LF encoding for the same lyric lines.
    internal static bool TextEquals(string left, string right)
    {
        if (left == right) return true;
        var leftText = left.AsSpan();
        var rightText = right.AsSpan();
        while (true)
        {
            int lineEnd = leftText.IndexOfAny('\r', '\n');
            if (lineEnd != rightText.IndexOfAny('\r', '\n')) return false;
            if (lineEnd < 0) return leftText.SequenceEqual(rightText);
            if (!leftText[..lineEnd].SequenceEqual(rightText[..lineEnd])) return false;
            leftText = SkipLineBreak(leftText[lineEnd..]);
            rightText = SkipLineBreak(rightText[lineEnd..]);
        }
    }

    private static ReadOnlySpan<char> SkipLineBreak(ReadOnlySpan<char> lineBreak) =>
        lineBreak.StartsWith("\r\n", StringComparison.Ordinal) ? lineBreak[2..] : lineBreak[1..];
}
