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

/// <summary>歌词编辑页当前展示译文的来源类型。</summary>
public enum LyricsTranslationSourceKind
{
    None,
    Database,
    Embedded,
    OnlineCache,
    Cli,
    LlmCache,
    ManualEdit,
    LlmManual,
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
    /// <summary>获取当前译文文本框显示的译文来源类型。</summary>
    public LyricsTranslationSourceKind TranslationSourceKind => _draft.ResolveTranslationSourceKind();
    /// <summary>获取当前译文来源说明文本。</summary>
    public string TranslationSourceNotice => FormatTranslationSourceNotice();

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
        if (args.PropertyName == nameof(TranslationText))
        {
            OnPropertyChanged(nameof(TranslationSourceKind));
            OnPropertyChanged(nameof(TranslationSourceNotice));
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

    private string FormatTranslationSourceNotice()
    {
        if (!_loaded) return "";
        return TranslationSourceKind switch
        {
            LyricsTranslationSourceKind.None => _draft.UnmatchedCliLanguage is { Length: > 0 } unmatched
                ? string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LyricsTranslationSourceCliFileMismatch"), unmatched)
                : ToolUtils.GetString("LyricsTranslationSourceNone"),
            LyricsTranslationSourceKind.Database => ToolUtils.GetString("LyricsTranslationSourceDatabase"),
            LyricsTranslationSourceKind.Embedded => ToolUtils.GetString("LyricsTranslationSourceEmbedded"),
            LyricsTranslationSourceKind.OnlineCache => ToolUtils.GetString("LyricsTranslationSourceOnlineCache"),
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

    private void NotifyTranslationSourceChanged()
    {
        OnPropertyChanged(nameof(TranslationSourceKind));
        OnPropertyChanged(nameof(TranslationSourceNotice));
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
        ApplicationTasks tasks, ILlmTranslationService? llm = null)
    {
        _music = music;
        _database = database;
        _parser = parser;
        _online = online;
        _tasks = tasks;
        _llm = llm;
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
            var baseSource = string.IsNullOrWhiteSpace(persisted.TranslationLrc)
                ? LyricsTranslationSourceKind.None
                : cached?.SourceKind == LyricsSnapshot.AutomaticOnlineKind
                    ? LyricsTranslationSourceKind.OnlineCache
                    : cached?.SourceKind == "User"
                        ? LyricsTranslationSourceKind.Database
                        : LyricsTranslationSourceKind.Embedded;
            var (baseline, finalSource, finalLanguage) =
                await ApplyLlmCacheOverlayAsync(persisted, persisted, baseSource, null, token);
            token.ThrowIfCancellationRequested();
            CommitLoadedDraft(cached?.Revision ?? 0, 0, persisted, baseline,
                finalSource, finalLanguage, hasVersionTranslation: false, unmatchedCliLanguage: null,
                binding: null, hasLegacy: false, diagnostic: "");
            return;
        }
        var snapshot = await ReadLibraryDocumentAsync(token);
        token.ThrowIfCancellationRequested();
        var (mergedBaseline, llmLookupDoc, mergedSource, mergedLanguage, hasVersionTranslation, unmatchedCliLanguage, binding) =
            await ApplyAcceptedTranslationAsync(snapshot, token);
        token.ThrowIfCancellationRequested();
        bool suppressed = binding?.Suppressed == true;
        (mergedBaseline, mergedSource, mergedLanguage) =
            await ApplyLlmCacheOverlayAsync(mergedBaseline, llmLookupDoc, mergedSource, mergedLanguage, token, suppressed);
        token.ThrowIfCancellationRequested();
        var legacy = await _database.GetDbConnection().FindAsync<MusicLyrics>(_music.Id);
        token.ThrowIfCancellationRequested();
        CommitLoadedDraft(snapshot.Revision, snapshot.OwnerId, snapshot.Document, mergedBaseline,
            mergedSource, mergedLanguage, hasVersionTranslation, unmatchedCliLanguage,
            binding, legacy is not null, snapshot.Diagnostic);
    }

    private async Task<(LyricsDocument Baseline, LyricsDocument LlmLookupDoc, LyricsTranslationSourceKind BaseSource,
        string? BaseLanguage, bool HasVersionTranslation, string? UnmatchedCliLanguage, ResolvedTranslationBinding? Binding)>
        ApplyAcceptedTranslationAsync(LyricsSnapshot snapshot, CancellationToken token)
    {
        LyricsDocument persisted = snapshot.Document;
        LyricsDocument baseline = persisted;
        LyricsDocument llmLookupDoc = persisted;
        LyricsTranslationSourceKind baseSource = string.IsNullOrWhiteSpace(persisted.TranslationLrc)
            ? LyricsTranslationSourceKind.None
            : snapshot.IsAutomaticCache
                ? LyricsTranslationSourceKind.OnlineCache
                : snapshot.SourceKind == "Embedded"
                    ? LyricsTranslationSourceKind.Embedded
                    : LyricsTranslationSourceKind.Database;
        string? baseLanguage = null;
        bool hasVersionTranslation = false;
        string? unmatchedCliLanguage = null;
        ResolvedTranslationBinding? resolvedBinding = null;

        if (_music.IsRemote || _music.Id <= 0)
            return (baseline, llmLookupDoc, baseSource, baseLanguage, hasVersionTranslation, unmatchedCliLanguage, resolvedBinding);

        var rows = await _database.Lyrics.GetTranslationsAsync(_music.Id, token).ConfigureAwait(false);
        if (rows.Count == 0)
            return (baseline, llmLookupDoc, baseSource, baseLanguage, hasVersionTranslation, unmatchedCliLanguage, resolvedBinding);

        string preferred = LyricsDocumentPolicy.CanonicalLanguage(_llm?.CurrentTargetLanguage ?? "简体中文");
        int preferredIndex = rows.FindIndex(r => string.Equals(r.LanguageKey, preferred, StringComparison.Ordinal));
        if (preferredIndex > 0)
        {
            var first = rows[preferredIndex];
            rows.RemoveAt(preferredIndex);
            rows.Insert(0, first);
        }

        var state = LyricsDocumentPolicy.Classify(snapshot);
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
        return (baseline, llmLookupDoc, baseSource, baseLanguage, hasVersionTranslation, unmatchedCliLanguage, resolvedBinding);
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
        LyricsTranslationSourceKind baseSource, string? baseLanguage, bool hasVersionTranslation,
        string? unmatchedCliLanguage, ResolvedTranslationBinding? binding, bool hasLegacy, string diagnostic)
    {
        _revision = revision;
        _ownerId = ownerId;
        _persistedDocument = persisted;
        _baselineDocument = baseline;
        _draft.HasPerVersionOverlay = hasVersionTranslation;
        _draft.BaseTranslationSource = baseSource;
        _draft.BaseTranslationLanguage = baseLanguage;
        _draft.UnmatchedCliLanguage = unmatchedCliLanguage;
        _draft.TranslationBinding = binding;
        _draft.PendingActionSource = null;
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
        NotifyTranslationSourceChanged();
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
        NotifyTranslationSourceChanged();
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
                    BaseTranslationSource = original.BaseTranslationSource,
                    BaseTranslationLanguage = original.BaseTranslationLanguage,
                    HasPerVersionOverlay = original.HasPerVersionOverlay,
                    UnmatchedCliLanguage = original.UnmatchedCliLanguage,
                    TranslationBinding = original.TranslationBinding,
                    PendingActionSource = original.PendingActionSource,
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
            LyricsTranslationSourceKind.EmbeddedRead);
    });

    private sealed record DatabaseSaveSnapshot(Music Metadata, bool MetadataChanged, byte[]? Cover,
        LyricsDocument PersistedDocument, LyricsDocument BaselineDocument, long Revision, int OwnerId,
        string Original, string Translation, string Pronunciation, LyricsTranslationSourceKind BaseTranslationSource,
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
            _revision, _ownerId, OriginalText, TranslationText, PronunciationText, _draft.BaseTranslationSource,
            _draft.TranslationBinding);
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
                var imported = parser.Import(snapshot.Original, nativeTrans, pronunciation: snapshot.Pronunciation);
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
                    return _parser.Import(original, nativeTrans, token: token, pronunciation: pronunciation);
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
                _baselineDocument = document with
                {
                    TranslationLrc = changes.LanguageTranslationChanged ? normLang : document.TranslationLrc
                };
                _draft.HasPerVersionOverlay = changes.LanguageTranslationChanged && !clearLang;
                _draft.UnmatchedCliLanguage = null;
                _draft.PendingActionSource = null;
                _draft.BaseTranslationSource = changes.LanguageTranslationChanged
                    ? (clearLang ? LyricsTranslationSourceKind.None : LyricsTranslationSourceKind.Database)
                    : (string.IsNullOrWhiteSpace(document.TranslationLrc) ? LyricsTranslationSourceKind.None : LyricsTranslationSourceKind.Database);
                _draft.BaseTranslationLanguage = changes.LanguageTranslationChanged ? binding?.LanguageKey : null;
                if (binding is not null && changes.LanguageTranslationChanged)
                    _draft.TranslationBinding = binding with { TranslationLrc = normLang, Suppressed = clearLang, Override = true, Provenance = LyricsDocumentPolicy.UserKind };
                NotifyTranslationSourceChanged();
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
        SetDocument(document, LyricsTranslationSourceKind.OnlineRefresh);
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
        OriginalText = original;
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
        SetDocument(imported.Document, LyricsTranslationSourceKind.LegacyRestore); // Recovery is a draft until the user saves it.
        if ((!string.IsNullOrWhiteSpace(original) && !_parser.HasLyrics(imported.Document, token)) ||
            (string.IsNullOrWhiteSpace(original) && !string.IsNullOrWhiteSpace(translation)))
            Error = ToolUtils.GetString("LyricsInvalid");
    });

    private void SetDocument(LyricsDocument document, LyricsTranslationSourceKind? actionSource = null)
    {
        OriginalText = document.Original.Content;
        _draft.SetProgrammaticTranslation(document.TranslationLrc ?? "", actionSource);
        PronunciationText = document.PronunciationLrc ?? "";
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
    internal LyricsTranslationSourceKind BaseTranslationSource;
    internal string? BaseTranslationLanguage;
    internal bool HasPerVersionOverlay;
    internal string? UnmatchedCliLanguage;
    internal ResolvedTranslationBinding? TranslationBinding;
    internal LyricsTranslationSourceKind? PendingActionSource;
    private bool _suppressActionReset;
    internal long Revision, Version;
    internal int OwnerId;
    internal bool Loaded;
    internal Task Operation = Task.CompletedTask;
    internal string OriginalText { get => field; set => SetText(ref field, value); } = "";
    internal string TranslationText { get => field; set => SetText(ref field, value); } = "";
    internal string PronunciationText { get => field; set => SetText(ref field, value); } = "";
    internal bool IsBusy { get => field; set => SetProperty(ref field, value); }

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

    internal LyricsTranslationSourceKind ResolveTranslationSourceKind()
    {
        if (!Loaded || string.IsNullOrWhiteSpace(TranslationText)) return LyricsTranslationSourceKind.None;
        if (TextEquals(TranslationText, BaselineDocument.TranslationLrc ?? "")) return BaseTranslationSource;
        if (PendingActionSource is { } pending) return pending;
        return LyricsTranslationSourceKind.ManualEdit;
    }

    private void SetText(ref string current, string value, [CallerMemberName] string? propertyName = null)
    {
        if (!TextEquals(current, value))
        {
            if (propertyName == nameof(TranslationText) && !_suppressActionReset)
                PendingActionSource = null;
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
