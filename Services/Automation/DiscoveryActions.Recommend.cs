using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model.Recommendations;
using WinUIMusicPlayer.Services.AudioAnalysis;
using WinUIMusicPlayer.Services.Recommendations;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class DiscoveryActions
{
    private const int AlgorithmVersion = 1;
    private const string ContextScope = "recommend.1";

    private static (DiscoveryCommand Command, DateTime Now, string? Digest) Restore(Registration grant, DiscoveryCommand query)
    {
        if (query.ContextToken == null)
        {
            var command = query.Command != "recommend explain" ? query : query with
            {
                Command = query.SeedMusicId == null ? "recommend personal" : "recommend similar",
                MusicId = query.SeedMusicId, SeedMusicId = null
            };
            return (command, DateTime.UtcNow, null);
        }
        try
        {
            string[] parts = AutomationCursor.Decode(grant, ContextScope, query.ContextToken).Split('|', 3);
            if (parts.Length != 3 || !long.TryParse(parts[0], CultureInfo.InvariantCulture, out long ticks)) throw Changed();
            var original = JsonSerializer.Deserialize(parts[2], AutomationJson.Default.DiscoveryCommand) ?? throw Changed();
            original.Validate(null);
            if (original.Command is not ("recommend similar" or "recommend personal" or "recommend rediscover") ||
                query.SourceId != null && query.SourceId != original.SourceId ||
                query.Favorite != null && query.Favorite != original.Favorite ||
                query.Limit != null && query.Limit != original.Limit ||
                query.ExcludePlayedDays != null && query.ExcludePlayedDays != original.ExcludePlayedDays ||
                query.Batch != null && query.Batch != original.Batch ||
                query.Fallback != null && query.Fallback != original.Fallback ||
                query.SeedMusicId != null && query.SeedMusicId != original.MusicId) throw Changed();
            return (original, new DateTime(ticks, DateTimeKind.Utc), parts[1]);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException) { throw Changed(); }
    }

    private static async Task<DiscoveryResult> RecommendAsync(AutomationContext context, DiscoveryCommand query,
        IMaintenanceRuntime? runtime)
    {
        var (command, now, previous) = Restore(context.Grant, query);
        var snapshot = await context.ReadAsync(db => ReadSnapshot(db, context, now)).ConfigureAwait(false);
        var community = command.Command == "recommend personal" && runtime != null ? runtime.Community : CommunitySignals.Empty;
        var reader = new FeatureReader(context, snapshot.Settings, snapshot.Sources);
        int? target = query.Command == "recommend explain" ? query.MusicId : null;
        int limit = command.Limit ?? 50;
        var signals = new List<string>();
        var unavailable = new List<string>();
        List<DiscoveryItem> items;
        bool cold = false;
        string? excluded = null;
        if (command.Command == "recommend similar")
        {
            if (!snapshot.Versions.TryGetValue(command.MusicId!.Value, out var seed))
                throw previous != null ? Changed() : NotFound();
            var ranked = await SimilarAsync(context, snapshot, command, now, reader, seed, target, signals, unavailable)
                .ConfigureAwait(false);
            if (ranked == null) throw previous != null ? Changed() : new InvalidDataException("analysis_missing");
            (items, excluded) = ranked.Value;
        }
        else
        {
            var versions = Representatives(snapshot, command, now).ToArray();
            if (command.Command == "recommend rediscover")
            {
                signals.Add("history");
                signals.Add("favorite");
                cold = !versions.Any(x => x.Plays > 0);
                items = versions.Where(x => x.Track.IsAvailable)
                    .Select(x => (Item: x, Score: RecommendationEvidence.Strength(x.Track.IsFavorite, x.Plays)))
                    .OrderByDescending(x => x.Score).ThenBy(x => x.Item.LastPlayed).ThenBy(x => x.Item.Track.Id)
                    .Take(limit).Select((x, index) => new DiscoveryItem(x.Item.Track.Id, x.Item.Source.SongId, index + 1,
                        "rediscover", x.Item.Track.IsFavorite ? ["qualified_listen", "favorite"] : ["qualified_listen"],
                        x.Score)).ToList();
            }
            else
            {
                var tracks = versions.Select(x => x.Track).ToArray();
                var history = versions.Where(x => x.Listening != null).Select(x => x.Listening!).ToArray();
                if (snapshot.State.Length != 0)
                {
                    try
                    {
                        var state = JsonSerializer.Deserialize(snapshot.State, HomeRecommendationStateJsonContext.Default.HomeRecommendationState);
                        snapshot.Exposure = state?.Restore(now) ?? [];
                    }
                    catch (Exception ex) when (ex is JsonException or NotSupportedException) { unavailable.Add("exposure"); }
                }
                Dictionary<int, float>? audio = null;
                if (snapshot.Settings.Enabled)
                {
                    try
                    {
                        audio = await AudioPreferenceScorer.ScoreAsync(reader, tracks, history, context.Token).ConfigureAwait(false);
                    }
                    catch (CacheUnavailable) { unavailable.Add("cache_unavailable"); }
                }
                else unavailable.Add("analysis_disabled");
                if (audio?.Count > 0) signals.Add("audio");
                else unavailable.Add("audio");
                if (community.Artists.Count + community.Tracks.Count > 0) signals.Add("community");
                else unavailable.Add("community");
                if (history.Length > 0) signals.Add("history");
                if (tracks.Any(t => t.IsFavorite)) signals.Add("favorite");
                if (tracks.Any(t => t.IsInPlaylist)) signals.Add("playlist");
                if (snapshot.Exposure.Length > 0) signals.Add("exposure");
                var page = new HomeRecommendationService().Build(tracks, history, now, command.Batch ?? 0, context.Token,
                    audio, community, RecommendationSources.All, snapshot.Exposure, limit);
                cold = page.IsColdStart;
                signals.Add(cold ? "explore" : "metadata");
                items = page.Songs.Select((x, index) => new DiscoveryItem(x.MusicId,
                    snapshot.Versions[x.MusicId].Source.SongId, index + 1, x.Reason.ToString().ToLowerInvariant(),
                    Evidence(x.Reason))).ToList();
                if (runtime != null && !ReferenceEquals(community, runtime.Community)) throw Changed();
            }
            if (target != null && !versions.Any(v => v.Track.Id == target)) excluded = "other_version";
        }
        context.Token.ThrowIfCancellationRequested();
        string digest = snapshot.Digest(community);
        if (previous != null && digest != previous) throw Changed();
        string proof = query.ContextToken ?? AutomationCursor.Encode(context.Grant, ContextScope,
            now.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + digest + "|" +
            JsonSerializer.Serialize(command, AutomationJson.Default.DiscoveryCommand));
        DiscoveryItem? explanation = null;
        if (target is int id)
        {
            if (!snapshot.Versions.TryGetValue(id, out var item)) throw NotFound();
            explanation = items.Find(x => x.MusicId == id) ?? new(id, item.Source.SongId, null,
                Filter(item, command, now) ?? excluded ?? "outside_selection", []);
        }
        string? shortage = items.Count >= limit ? null :
            command.Command == "recommend rediscover" && cold ? "no_history" : "insufficient_candidates";
        return new(query.Command, Items: target == null ? items : null, Explanation: explanation, SignalsUsed: signals.ToArray(),
            SignalsUnavailable: unavailable.ToArray(), IsColdStart: cold, AsOf: now, AlgorithmVersion: AlgorithmVersion,
            ContextToken: proof, ShortfallReason: shortage);
    }

    private static string[] Evidence(RecommendationReason reason) => reason switch
    {
        RecommendationReason.Audio => ["audio_neighbors"],
        RecommendationReason.Community => ["community_match"],
        RecommendationReason.Artist => ["artist_match"],
        RecommendationReason.Genre => ["genre_match"],
        RecommendationReason.Favorite => ["collection"],
        RecommendationReason.Familiar => ["qualified_listen"],
        _ => ["exploration"]
    };
}
