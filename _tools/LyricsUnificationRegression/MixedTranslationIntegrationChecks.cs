using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;

internal static class MixedTranslationIntegrationChecks
{
    internal static async Task RunAsync(LyricsParser parser, LyricsRefreshService resolver,
        LyricsRepository repository, SQLiteAsyncConnection database, string folder, Action<bool, string> check)
    {
        const string mixed = "[00:01]你好世界\r\n[00:01]Hello world\r\n[00:03]See you again\r\n[00:03]再见朋友";
        var document = parser.Import(mixed);
        var music = new Music { Path = Path.Combine(folder, "mixed-input.flac") };
        string file = Path.ChangeExtension(music.Path, ".lrc");
        string translation = Path.Combine(folder, "mixed-input_Translated.lrc");
        string language = AppData.SystemLanguage;
        bool separate = AppSettings.AutoSeparateLyricTranslation;
        await database.ExecuteAsync("INSERT INTO Music(Id) VALUES(5)");
        try
        {
            AppData.SystemLanguage = "zh-CN";
            AppSettings.AutoSeparateLyricTranslation = true;
            await File.WriteAllTextAsync(file, mixed);
            var split = await resolver.ResolveAndProjectAsync(music, default);
            check(split.HasAuthoritativeTranslation && split.Document == document &&
                split.Lines.Count == 2 && split.Lines[0].TransLateText == "你好世界" &&
                string.Concat(split.Lines[0].Words.Select(word => word.Word)) == "Hello world" &&
                split.Lines[1].TransLateText == "再见朋友" && split.Lines[0].EndMs == 3000 &&
                split.GeneratedPronunciation is null && !File.Exists(translation),
                "mixed LRC is separated before pronunciation and automatic translation without creating a sidecar");

            AppSettings.AutoSeparateLyricTranslation = false;
            var raw = await resolver.ResolveAndProjectAsync(music, default);
            check(!raw.HasAuthoritativeTranslation && raw.Lines.Count == 4 &&
                raw.Lines.All(line => line.TransLateText.Length == 0) && split.Lines[0].TransLateText == "你好世界" &&
                await File.ReadAllTextAsync(file) == mixed && parser.Parse(document, 10000).Length == 4,
                "disabling restores raw rows, leaving the source, parser cache and previous playback snapshot intact");

            AppSettings.AutoSeparateLyricTranslation = true;
            const string explicitTrack = "[00:01]一\n[00:01]二\n[00:03]三\n[00:03]四";
            await File.WriteAllTextAsync(translation, explicitTrack);
            var explicitRows = await resolver.SetLyrics(music, default);
            check(explicitRows.Select(line => line.TransLateText).SequenceEqual(["一", "二", "三", "四"]) &&
                await File.ReadAllTextAsync(translation) == explicitTrack,
                "independent sidecar translations preserve duplicate timestamp row order");

            var library = new Music { Id = 5, Path = Path.Combine(folder, "mixed-user.flac") };
            var previous = await repository.GetAsync(library.Id);
            check(await repository.SaveAsync(library.Id, document, previous.Revision, "User"),
                "manual mixed lyrics save through the SQLite repository");
            var saved = await repository.GetAsync(library.Id);
            var rows = await resolver.SetLyrics(library, default);
            var editable = await repository.GetForEditingAsync(library.Id, library.Path, 0, false);
            check(rows.Count == 2 && rows[0].TransLateText == "你好世界" && editable == saved &&
                editable.Document == document, "playback separation leaves the editable user draft and SQLite revision unchanged");

            var external = new Music { Path = Path.Combine(folder, "mixed-external.flac") };
            check(OneShotLyricsCache.SaveEdited(external.Path, document, 0) &&
                (await resolver.SetLyrics(external, default)).Count == 2 &&
                OneShotLyricsCache.Load(external.Path) is { Revision: 1, Document: var stored } && stored == document,
                "a one-shot edit is separated without rewriting the external track cache");

            var db = new MusicDatabaseService(database, parser);
            db.RemoteSources[1] = new WebDavSource { Id = 1, Kind = RemoteSourceKind.WebDav };
            db.RemoteSources[2] = new WebDavSource { Id = 2, Kind = RemoteSourceKind.FeiNiu };
            var online = new LyricsOnlineSearch { Handler = (_, _, _) => Task.FromResult<LyricsDocument?>(document) };
            var remote = new WebDavLibraryService { Result = document };
            using var romanizer = new LyricsRomanizer();
            var sources = new LyricsRefreshService(db, parser, online, remote, null, romanizer, NullLogger<LyricsRefreshService>.Instance);
            library.SourceId = 1;
            bool preview = false;
            var final = await sources.SetLyrics(library, default,
                lines => preview = lines.Count == 2 && lines[0].TransLateText == "你好世界");
            check(preview && final.Count == 2 && final[0].TransLateText == "你好世界" &&
                await repository.GetAsync(library.Id) == saved,
                "WebDAV preview and file use the same separation policy without replacing a user edit");

            string order = AppSettings.LyricsSourceOrder;
            try
            {
                AppSettings.LyricsSourceOrder = "feiniu,online,file,database";
                library.SourceId = 2;
                var server = await sources.ResolveAndProjectAsync(library, default);
                check(server.SelectedSource == LyricsSource.FeiNiu && server.Lines.Count == 4 &&
                    !server.HasAuthoritativeTranslation, "FeiNiu provider rows remain unchanged");
                library.SourceId = 0;
                var download = await sources.ResolveAndProjectAsync(library, default);
                var cached = await sources.ResolveAndProjectAsync(library, default);
                check(download.SelectedSource == LyricsSource.Online && download.Lines.Count == 4 &&
                    cached.Lines.Count == 4 && online.Calls == 1 && !cached.HasAuthoritativeTranslation,
                    "automatic online results keep the same raw rows on first download and cache hit");
            }
            finally { AppSettings.LyricsSourceOrder = order; }
        }
        finally
        {
            AppData.SystemLanguage = language;
            AppSettings.AutoSeparateLyricTranslation = separate;
            await database.RunInTransactionAsync(connection => LyricsRepository.DeleteInTransaction(connection, 5));
            await database.ExecuteAsync("DELETE FROM Music WHERE Id=5");
        }
    }
}
