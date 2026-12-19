using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;
namespace WinUIMusicPlayer.Services;

/// <summary>库条目的网络歌词、AI 译文和扫描用例；固定输入后登记实际任务，退出不释放仍被使用的依赖。</summary>
public sealed class LibraryTrackActions(
    AppState state,
    MusicDatabaseService database,
    ApplicationTasks tasks,
    ILogger<LibraryTrackActions> logger,
    LyricsOnlineSearch lyricsSearch,
    LyricsRefreshService lyricsRefresh,
    LyricsLoader lyricsLoader,
    LlmTranslationService llm,
    LyricsParser lyricsParser)
{
    private readonly SemaphoreSlim _translateGate = new(1, 1);

    public Task RefreshLyricsAsync(IEnumerable<Music> songs)
    {
        if (!state.Lifecycle.IsReady || songs is null) return Task.CompletedTask;
        var snapshot = songs.ToArray();
        return tasks.RunAsync(async token =>
        {
            try
            {
                foreach (var music in snapshot)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var stored = music.Id > 0 ? await database.Lyrics.GetAsync(music.Id, token) : null;
                        long externalRevision = stored is null ? OneShotLyricsCache.Load(music.LocalTrackKey)?.Revision ?? 0 : 0;
                        var document = await lyricsSearch.SearchAsync(music, true, token);
                        token.ThrowIfCancellationRequested();
                        if (document is null) { Report(new InvalidOperationException(ToolUtils.GetString("FailedObtainLyrics"))); continue; }
                        if (stored is null)
                        {
                            if (!OneShotLyricsCache.SaveEdited(music.LocalTrackKey, document, externalRevision))
                                Report(new InvalidOperationException(ToolUtils.GetString("LyricsEditConflict")));
                        }
                        else if (!await database.Lyrics.SaveAsync(music.Id, document, stored.Revision, "Online", token: token, expectedOwnerId: stored.OwnerId))
                            Report(new InvalidOperationException(ToolUtils.GetString("LyricsEditConflict")));
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex) { Report(ex); }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Report(ex); }
        });
    }

    public Task TranslateLyricsAsync(IEnumerable<Music>? songs, Music? fallback = null)
    {
        if (!state.Lifecycle.IsReady) return Task.CompletedTask;
        // RunAsync 在执行委托前会先让出线程。排队和延迟启动都必须沿用用户提交时的请求身份。
        var submitted = llm.CurrentActiveSnapshot;
        List<Music> snapshot = [];
        var seenIds = new HashSet<int>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(Music? music)
        {
            if (music is null) return;
            if (music.Id != 0)
            {
                if (!seenIds.Add(music.Id)) return;
            }
            else if (!string.IsNullOrEmpty(music.Path))
            {
                if (!seenKeys.Add(music.LocalTrackKey)) return;
            }
            snapshot.Add(music);
        }

        if (songs is not null)
        {
            foreach (var music in songs) TryAdd(music);
        }
        if (snapshot.Count == 0) TryAdd(fallback);
        if (snapshot.Count == 0) return Task.CompletedTask;

        return tasks.RunAsync(async token =>
        {
            bool entered = false;
            string? progressKey = null;
            int succeeded = 0;
            int failed = 0;
            int createdFiles = 0, preservedFiles = 0, failedFiles = 0, skippedFiles = 0;
            int cacheFailures = 0;
            bool firstFailureWasCache = false;
            string? firstError = null;
            try
            {
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token, submitted.RequestToken);
                await _translateGate.WaitAsync(waiting.Token).ConfigureAwait(false);
                entered = true;

                var (settings, initial) = await llm.GetSettingsSnapshotAsync(waiting.Token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (initial.Generation != submitted.Generation)
                {
                    PostInfoBar(ToolUtils.GetString("LlmCardHeader"), ToolUtils.GetString("LlmErrSettingsChanged"));
                    return;
                }
                LlmProviderProfile? active = LlmTranslationService.GetActiveProfile(settings);
                if (!settings.FeatureEnabled)
                {
                    PostInfoBar(ToolUtils.GetString("LlmCardHeader"), ToolUtils.GetString("LlmErrFeatureDisabled"));
                    return;
                }
                if (active is null || string.IsNullOrWhiteSpace(active.Model))
                {
                    PostInfoBar(ToolUtils.GetString("LlmCardHeader"), ToolUtils.GetString("LlmErrModelRequired"));
                    return;
                }

                if (!LlmUrlHelper.TryGetNormalizedOrigin(active.BaseUrl, out _))
                {
                    PostInfoBar(ToolUtils.GetString("LlmCardHeader"), ToolUtils.GetString("LlmErrInvalidBaseUrl"));
                    return;
                }
                if (!initial.HasRequiredCredentials)
                {
                    PostInfoBar(ToolUtils.GetString("LlmCardHeader"), initial.CredentialReadFailed
                        ? ToolUtils.GetString("LlmApiKeyReadFailed")
                        : ToolUtils.GetString("LlmErrApiKeyRequired"));
                    return;
                }

                bool CanWriteFile()
                {
                    var current = llm.CurrentActiveSnapshot;
                    return current.Generation == initial.Generation && current.SaveTranslationFile;
                }

                progressKey = $"{ProgressCenter.Keys.LlmTranslating}:{Guid.NewGuid():N}";
                state.Operations.Begin(progressKey, ToolUtils.GetString("ProgressAiTranslating"), snapshot.Count > 1 ? 0 : -1);

                for (int index = 0; index < snapshot.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    if (llm.CurrentActiveSnapshot.Generation != initial.Generation)
                    {
                        failed += snapshot.Count - index;
                        firstError ??= ToolUtils.GetString("LlmErrSettingsChanged");
                        break;
                    }
                    Music music = snapshot[index];
                    try
                    {
                        if (music.IsRemote && music.IsRemoteOffline)
                        {
                            failed++;
                            firstError ??= ToolUtils.GetString("WebDavErrorConnectionFailed");
                        }
                        else
                        {
                            ResolvedLyricsSource resolved = await lyricsRefresh.ResolveSourceDocumentAsync(music, token).ConfigureAwait(false);
                            if (resolved.Document is null || !lyricsParser.HasLyrics(resolved.Document, token))
                            {
                                failed++;
                                firstError ??= ToolUtils.GetString("LlmErrNoTranslatableLyrics");
                            }
                            else
                            {
                                var (translation, cacheWriteFailed) = await llm.TranslateForBatchAsync(
                                    music, resolved.Document, token, initial.Generation).ConfigureAwait(false);
                                if (string.IsNullOrWhiteSpace(translation))
                                {
                                    failed++;
                                    firstError ??= LlmLocalizedErrors.FormatManualError(llm);
                                    if (llm.LastManualErrorKind is LlmFailureKind.AuthOrAccountFatal or LlmFailureKind.ConfigurationFatal)
                                    {
                                        failed += snapshot.Count - index - 1;
                                        break;
                                    }
                                }
                                else
                                {
                                    bool fileCreated = false;
                                    if (active.SaveTranslationFile && !music.IsRemote && resolved.SelectedSource == LyricsSource.File)
                                    {
                                        try
                                        {
                                            var status = await lyricsRefresh.TrySaveLocalTranslationAsync(
                                                music, resolved.LocalSource, translation, token, CanWriteFile).ConfigureAwait(false);
                                            switch (status)
                                            {
                                                case TranslationFileStatus.Created:
                                                    fileCreated = true;
                                                    createdFiles++;
                                                    break;
                                                case TranslationFileStatus.Preserved: preservedFiles++; break;
                                                case TranslationFileStatus.Skipped: skippedFiles++; break;
                                            }
                                        }
                                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                                        {
                                            failedFiles++;
                                            logger.LogWarning(ex, "无法写入大模型翻译侧车文件: {Path}", music.Path);
                                        }
                                    }
                                    // 重新加载只会读取缓存或独立译轨；保留已有文件并不能保存本次生成的译文。
                                    if (cacheWriteFailed) cacheFailures++;
                                    if (cacheWriteFailed && !fileCreated)
                                    {
                                        firstFailureWasCache |= failed == 0;
                                        failed++;
                                    }
                                    else
                                    {
                                        succeeded++;
                                        ReloadIfDisplayed(music);
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        failed++;
                        firstError ??= LlmLocalizedErrors.Format(ex);
                        logger.LogWarning(ex, "批量 AI 歌词翻译失败: {Title}", music.Title);
                    }

                    if (snapshot.Count > 1)
                        state.Operations.Report(progressKey, ((index + 1) * 100.0) / snapshot.Count);
                }

                if (!token.IsCancellationRequested)
                {
                    string cacheWarning = cacheFailures == 0 ? ""
                        : string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmBatchCacheFailuresFormat"), cacheFailures);
                    if (firstFailureWasCache) firstError = cacheWarning;
                    string translated = failed == 0
                        ? string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmBatchCompletedFormat"), succeeded)
                        : string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmBatchPartialFormat"),
                            succeeded, failed, firstError ?? ToolUtils.GetString("LlmManualTranslationFailed"));
                    string files = createdFiles + preservedFiles + failedFiles == 0 ? ""
                        : string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmBatchFilesFormat"),
                            createdFiles, preservedFiles, failedFiles);
                    if (skippedFiles > 0)
                    {
                        if (files.Length > 0) files += Environment.NewLine;
                        files += string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LlmBatchFilesSkippedFormat"), skippedFiles);
                    }
                    string message = translated;
                    if (files.Length > 0)
                        message = failedFiles > 0 || skippedFiles > 0
                            ? files + Environment.NewLine + translated : translated + Environment.NewLine + files;
                    if (cacheFailures > 0 && !firstFailureWasCache)
                        message = cacheWarning + Environment.NewLine + message;
                    PostInfoBar(succeeded == 0 ? ToolUtils.GetString("Error") : ToolUtils.GetString("LlmCardHeader"), message);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (OperationCanceledException) when (submitted.RequestToken.IsCancellationRequested)
            {
                PostInfoBar(ToolUtils.GetString("LlmCardHeader"), ToolUtils.GetString("LlmErrSettingsChanged"));
            }
            catch (Exception ex) { Report(ex); }
            finally
            {
                if (progressKey is not null) state.Operations.Complete(progressKey);
                if (entered) _translateGate.Release();
            }
        });
    }

    public Task RescanAsync(Music music)
    {
        if (!state.Lifecycle.IsReady || string.IsNullOrEmpty(music?.FolderPath)) return Task.CompletedTask;
        if (music.IsRemote)
            return tasks.RunAsync(async token =>
            {
                try
                {
                    var library = App.Services.GetRequiredService<WebDavLibraryService>();
                    var (source, _) = await library.ResolveAsync(music);
                    token.ThrowIfCancellationRequested();
                    await library.ScanAsync(source);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch { PostInfoBar(ToolUtils.GetString("Error"), ToolUtils.GetString("WebDavErrorConnectionFailed")); }
            });
        string path = music.FolderPath;
        return tasks.RunAsync(async token =>
        {
            try { await Task.Run(() => database.RescanFolderByPath(path, cancellationToken: token), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Report(ex); }
        });
    }

    private void ReloadIfDisplayed(Music translatedMusic)
    {
        var dispatcher = App.MainWindow?.DispatcherQueue;
        if (dispatcher is null || dispatcher.HasThreadAccess)
        {
            if (state.Playback.DisplayedPlaybackMusic is { } displayed &&
                Helper.CurrentTrackLookup.Matches(displayed, translatedMusic))
            {
                lyricsLoader.Load(displayed);
            }
            return;
        }
        dispatcher.TryEnqueue(() =>
        {
            if (!state.Lifecycle.IsReady) return;
            if (state.Playback.DisplayedPlaybackMusic is { } displayed &&
                Helper.CurrentTrackLookup.Matches(displayed, translatedMusic))
            {
                lyricsLoader.Load(displayed);
            }
        });
    }

    private void PostInfoBar(string title, string message)
    {
        if (!state.Lifecycle.IsReady) return;
        var dispatcher = App.MainWindow?.DispatcherQueue;
        if (dispatcher is null || dispatcher.HasThreadAccess)
        {
            state.Shell.InfoBarTitle = title;
            state.Shell.InfoBarMessage = message;
            state.Shell.InfoBarIsOpen = true;
            return;
        }
        dispatcher.TryEnqueue(() =>
        {
            if (!state.Lifecycle.IsReady) return;
            state.Shell.InfoBarTitle = title;
            state.Shell.InfoBarMessage = message;
            state.Shell.InfoBarIsOpen = true;
        });
    }

    private void Report(Exception ex)
    {
        logger.LogError(ex, "音乐库操作失败");
        PostInfoBar(ToolUtils.GetString("Error"), ex.Message);
    }
}
