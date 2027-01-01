using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;

internal sealed partial class Fixture
{
    private static void VerifyLocalRecordingChoice()
    {
        var track = Local("Recording");
        Music FileVersion(int id, string? isrc = null)
        {
            var result = Local(track.Title);
            result.Id = id;
            result.SongId = 77;
            result.Isrc = isrc;
            return result;
        }
        List<Music>? Choose(params Music[] versions) => LocalRecordingMatch.Select(track, 77, versions, true);
        var plain = FileVersion(1);
        var a = FileVersion(2, "USABC2600001");
        var b = FileVersion(3, "USABC2600002");
        Check(Choose(plain) is [var copy] && copy == plain && Choose(a, plain, b) == null,
            "identical tags can identify a single local copy but cannot choose between distinct recordings");
        track.Isrc = "us-abc-26-00002";
        b.Title = "Localized title";
        Check(Choose(a, plain) == null && Choose(a, plain, b) is [var strong] && strong == b && Choose(b, plain, a) is [_],
            "an exact recording wins across translated tags, regardless of library order");
        b.Duration += TimeSpan.FromMilliseconds(2001);
        Check(Choose(b) == null, "conflicting duration vetoes an ISRC hit");
        track.Isrc = null;
        foreach (string suffix in new[] { " (Live)", " Remix", " Remastered", " (Instrumental)" })
        {
            plain.Title = track.Title + suffix;
            Check(Choose(plain) == null, $"same song ID cannot override version suffix {suffix}");
        }
        plain.Title = track.Title;
        plain.Author += " / Guest";
        Check(Choose(plain) == null, "artist subset is not enough for playback");
        plain.Author = track.Author;
        plain.SongPreferredMusicId = 45;
        Check(Choose(plain) == null && LocalRecordingMatch.Select(track, 77, [plain], false) is [_],
            "a different preferred version prevents automatic replacement but not the availability badge");
        plain.SongPreferredMusicId = null;
        plain.TitleFromFileName = true;
        Check(Choose(plain) == null, "file names alone cannot supply title evidence");
        plain.TitleFromFileName = false;
        plain.IsRetired = true;
        Check(Choose(plain) == null, "retired files are never reused");
        plain.IsRetired = false;
        plain.IsMissing = true;
        Check(Choose(plain) == null, "missing files are not recordings available for reuse");
    }

    private async Task VerifyCrossSourceMatchesAsync()
    {
        VerifyLocalRecordingChoice();
        var resolver = new MusicIdentityResolver(library);
        async Task<MusicIdentity> Resolve(MusicActionTarget target) => (await resolver.ResolveManyAsync([target]))[0];
        var accountOne = IdentityTarget(a, "same-id-account", "Independent accounts");
        var accountTwo = IdentityTarget(b, "same-id-account", "Independent accounts");
        await actions.SetFavoriteAsync(accountOne, true);
        Check(!(await Resolve(accountTwo)).Favorite && (await Resolve(accountTwo)).SongId == 0,
            "two instances of the same provider never borrow an account-only heart on reload");
        var independent = await new OnlineTrackMaterializer(library).EnsureAsync(accountTwo);
        Check(independent.MusicId > 0 && independent.SongId != (await Resolve(accountOne)).SongId &&
            !(await Resolve(accountTwo)).Favorite, "saving the second account version separately preserves account isolation");
        var file = Local("Library copy");
        file.Path = "elsewhere/outside-download-directory.flac";
        await AddLocalAsync(file);
        var code = Local("Different localized title");
        code.Isrc = "USABC2600001";
        await AddLocalAsync(code);
        await library.Versions.ApplyAutomaticLinksAsync(library.Lyrics);
        await actions.SetFavoriteAsync(new(file.Id), true);
        var track = IdentityTarget(a, "external-1", file.Title);
        var same = IdentityTarget(b, "external-2", file.Title);
        int count = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music");
        var results = await resolver.ResolveManyAsync([track, same, new(file.Id)]);
        Check(results.All(row => row.Favorite && row.SongId == file.SongId) &&
            results[0].MusicId == 0 && results[1].MatchedVersionId == file.Id &&
            await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music") == count,
            "cross-source hearts follow a local file outside the download folder without materializing previews");
        await actions.SetFavoriteAsync(track, false);
        Check(!(await Resolve(new(file.Id))).Favorite && await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music") == count,
            "unlike on an unmapped preview updates the shared song without an online insert");
        await actions.SetFavoriteAsync(track, true);
        var saved = await Resolve(track);
        Check(saved.MusicId > 0 && saved.MusicId != file.Id && saved.SongId == file.SongId &&
            (await Resolve(same)).Favorite && (await Resolve(new(file.Id))).Favorite,
            "an explicit online favorite creates its own version while retaining the local song");
        await library.Versions.SplitAsync(saved.MusicId, library.Lyrics);
        await library.Versions.ApplyAutomaticLinksAsync(library.Lyrics);
        Check((await Resolve(track)).SongId != file.SongId && (await Resolve(same)).SongId == 0,
            "a manual split prevents automatic reattachment and guessing from another provider");

        var translated = IdentityTarget(b, "translated", "Other title");
        translated = translated with { Track = translated.Track! with { Isrc = "us-abc-26-00001", Album = "Other" } };
        Check((await Resolve(translated)).SongId == code.SongId &&
            Music.NormalizeIsrc("bad") == null && Music.NormalizeIsrc("USABC26X0001") == null,
            "normalized ISRC identifies a recording with localized tags and rejects invalid codes");
        var conflicting = IdentityTarget(a, "conflict", code.Title);
        conflicting = conflicting with { Track = conflicting.Track! with { Isrc = "USABC2600002" } };
        Check((await Resolve(conflicting)).SongId == 0, "conflicting recording IDs veto matching tags");
        await actions.SetFavoriteAsync(conflicting, true);
        Check((await Resolve(conflicting)).SongId != code.SongId && !(await Resolve(new(code.Id))).Favorite,
            "the automatic linker cannot bypass conflicting recording IDs");
        var longer = IdentityTarget(b, "live", code.Title);
        longer = longer with { Track = longer.Track! with { DurationMs = 205000 } };
        Check((await Resolve(longer)).SongId == 0, "incompatible durations do not match");
        await actions.SetFavoriteAsync(longer, true);
        Check((await Resolve(longer)).SongId != code.SongId, "a live edit stays distinct after materialization");
        var third = new WebDavSource { Kind = RemoteSourceKind.Plugin, Name = "Third", ProviderId = "other", ApprovedPermissionsHash = IdentityDescriptor.PermissionsHash };
        await db.InsertAsync(third);
        MusicSourceProviderRegistry.Default.ReplacePlugins([IdentityDescriptor, IdentityDescriptor with { Id = third.ProviderId }],
            new Dictionary<string, IMusicSourceProvider>(), new HashSet<string> { third.ProviderId });
        try
        {
            var ambiguous = IdentityTarget(third, "ambiguous", code.Title);
            var match = await Resolve(ambiguous);
            Check(match.Status == MusicActionStatus.Unchanged && match.SongId == 0,
                "two possible recordings do not expose a speculative heart");
            var distinct = await Resolve(ambiguous with { Track = ambiguous.Track! with { Isrc = "USABC2600002" } });
            Check(distinct.Favorite && distinct.MusicId == 0 && distinct.SongId == (await Resolve(conflicting)).SongId,
                "a distinct provider can identify an existing online recording by ISRC");
        }
        finally
        {
            RegisterIdentityFixture();
            await db.DeleteAsync(third);
        }
        await actions.SetFavoriteAsync(new(code.Id), true);
        var displayed = await Resolve(translated);
        await db.ExecuteAsync("UPDATE Music SET IsMissing=1 WHERE Id=?", code.Id);
        Check((await Resolve(translated)).SongId == 0, "missing local copies are excluded from new guesses");
        var changed = Local("new match");
        changed.Isrc = code.Isrc;
        await AddLocalAsync(changed);
        await actions.SetFavoriteAsync(new(changed.Id), true);
        Check((await Resolve(translated)).SongId == changed.SongId &&
            (await actions.ToggleAsync(displayed)).Items.Single().Status == MusicActionStatus.Stale &&
            (await Resolve(new(changed.Id))).Favorite, "stale preview must not unheart a newly matched song");
        await db.RunInTransactionAsync(tx => Check(MusicRelationWrite.Resolve(tx, [displayed]).Single().Status == MusicActionStatus.Stale,
            "write transaction independently rejects an identity change"));
    }
}
