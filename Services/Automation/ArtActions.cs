using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SQLitePCL;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class ArtActions
{
    private sealed record Track(int Id, int SourceId, string Path, long Revision, string Cover, string Hash,
        string Stamp, long AudioTicks)
    {
        internal bool Manual => Cover.EndsWith(".manual", StringComparison.OrdinalIgnoreCase);
        internal string ResetPath(string databaseDirectory) =>
            WebDavCachePaths.IsVersionCoverKey(Hash) ? VersionPath(databaseDirectory, Hash) : "";

        internal Asset Asset(AutomationContext context, bool reset = false) =>
            SongAsset(context.Local, CacheRoot(context), context.DatabaseDirectory, Id,
                reset ? ResetPath(context.DatabaseDirectory) : Cover, Hash, Stamp.Length != 0 && AudioTicks != 0);
    }

    private static List<Track> Snapshot(sqlite3 db, AutomationContext context, int after, int count, bool single)
    {
        var art = context.Query.Art!;
        var result = new List<Track>();
        using var rows = new BatchSql(db, """
            SELECT Id,SourceId,CASE WHEN ?=1 THEN Path END,MetadataRevision,CoverOverridePath,ImageHash,
                CoverSourceStamp,CoverAudioWriteTicks
            FROM Music WHERE coalesce(IsDetached,0)=0 AND coalesce(IsCueContainer,0)=0
            AND Id>? AND Id<=? AND (? IS NULL OR SourceId=?) ORDER BY Id LIMIT ?
            """, single ? 1 : 0, after, art.MusicId ?? int.MaxValue,
            art.SourceId, art.SourceId, count);
        while (rows.Next(context.Token))
            result.Add(new(rows.Int(0), rows.Int(1), rows.Text(2) ?? "", rows.Number(3), rows.Text(4) ?? "",
                rows.Text(5) ?? "", rows.Text(6) ?? "", rows.Number(7)));
        return result;
    }

    private sealed record Target(Track? Track, string? Name, string? Key)
    {
        internal Asset Asset(AutomationContext context, bool reset = false) => Track != null ? Track.Asset(context, reset) :
            ArtistAsset(context.Local, CacheRoot(context), Name!, context.Grant.Policy.AutoArtistImage, CatalogActions.CanCustomize(Name!), reset);

        internal ArtImage Identify(ArtImage image) => Track != null ?
            image with { MusicId = Track.Id, MetadataRevision = Track.Revision, Manual = Track.Manual } :
            image with { ArtistKey = Key, Artist = Name, CanCustomize = CatalogActions.CanCustomize(Name!) };
    }

    private static Target Resolve(sqlite3 db, AutomationContext context)
    {
        var art = context.Query.Art!;
        if (art.MusicId is { } id)
        {
            var track = Snapshot(db, context, id - 1, 1, true).SingleOrDefault();
            return new(track ?? throw new InvalidDataException("not_found"), null, null);
        }
        string name;
        if (art.ArtistKey != null) name = CatalogActions.ResolveArtist(db, context, art.ArtistKey);
        else
        {
            var names = CatalogActions.ArtistNames(db, context)
                .Where(n => n.Equals(art.Artist, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (names.Length != 1) throw new InvalidDataException(names.Length == 0 ? "not_found" : "state_conflict");
            name = names[0];
        }
        if (art.Write && !CatalogActions.CanCustomize(name)) throw new InvalidDataException("invalid_arguments");
        return new(null, name, art.ArtistKey ?? CatalogActions.ArtistKey(context, name, null));
    }

    internal static async Task<Reply> ExecuteAsync(AutomationContext context)
    {
        var command = context.Query.Art!;
        if (command.Write) return await EditAsync(context).ConfigureAwait(false);
        if (command.MusicId != null || command.ArtistKey != null)
        {
            var target = await context.ReadAsync(db => Resolve(db, context)).ConfigureAwait(false);
            var image = await new Inspector(context.Local, context.Token).InspectAsync(target.Asset(context), command.Export).ConfigureAwait(false);
            if (command.Export && await context.ReadAsync(db => Resolve(db, context)).ConfigureAwait(false) != target)
                throw new InvalidDataException("state_conflict");
            return new("ok", Art: new(target.Identify(image.Image), ThumbnailPng: image.Thumbnail));
        }

        int limit = command.Limit ?? 50;
        string scope = Wire.Digest(JsonSerializer.Serialize(context.Query with { Art = command with { Cursor = null } },
            AutomationJson.Default.Query));
        if (command.Command == "covers duplicates") return await DuplicatesAsync(context, limit, scope).ConfigureAwait(false);
        string? after = command.Cursor == null ? null : AutomationCursor.Decode(context.Grant, scope, command.Cursor);
        string Cursor(string key) => AutomationCursor.Encode(context.Grant, scope, key);

        var inspector = new Inspector(context.Local, context.Token);
        List<ArtImage> items = [];
        string? next = null;
        if (command.Portrait)
        {
            var names = await context.ReadAsync(db => CatalogActions.ArtistNames(db, context)
                .Where(n => after == null || string.CompareOrdinal(n, after) > 0)
                .Order(StringComparer.Ordinal).Take(limit + 1).ToList()).ConfigureAwait(false);
            foreach (string name in names.Take(limit))
            {
                var target = new Target(null, name, CatalogActions.ArtistKey(context, name, null));
                var current = await inspector.InspectAsync(target.Asset(context)).ConfigureAwait(false);
                if (current.Image.Status != "available") items.Add(target.Identify(current.Image));
            }
            if (names.Count > limit) next = Cursor(names[limit - 1]);
        }
        else
        {
            if (!int.TryParse(after ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out int start))
                throw new InvalidDataException("invalid_cursor");
            var tracks = await context.ReadAsync(db => Snapshot(db, context, start, limit + 1, false)).ConfigureAwait(false);
            foreach (var track in tracks.Take(limit))
            {
                var target = new Target(track, null, null);
                var current = await inspector.InspectAsync(target.Asset(context)).ConfigureAwait(false);
                var image = target.Identify(current.Image);
                if (image.Status != "available") items.Add(image);
                else if (image.Width < command.MinEdge || image.Height < command.MinEdge)
                    items.Add(image with { Status = "too_small" });
            }
            if (tracks.Count > limit) next = Cursor(tracks[limit - 1].Id.ToString(CultureInfo.InvariantCulture));
        }
        return new("ok", Art: new(Items: items, Cursor: next));
    }
}
