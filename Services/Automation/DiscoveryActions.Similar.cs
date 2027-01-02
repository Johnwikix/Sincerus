using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.AudioAnalysis;
using WinUIMusicPlayer.Services.Recommendations;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class DiscoveryActions
{
    private readonly record struct Match(double Score, int MusicId, int SongId, int Tags);

    private static async Task<(List<DiscoveryItem> Items, string? Excluded)?> SimilarAsync(
        AutomationContext context, Snapshot snapshot, DiscoveryCommand command, DateTime now,
        FeatureReader reader, Version seed, int? target, List<string> signals, List<string> unavailable)
    {
        int limit = command.Limit ?? 50;
        var calibration = new AudioCalibration();
        float[]? rawSeed = null;
        var seedVector = new float[128];
        bool audio = false;
        if (snapshot.Settings.Enabled)
        {
            try
            {
                await reader.ScanAsync((id, vector) =>
                {
                    calibration.Observe(vector);
                    if (id == seed.Track.Id) rawSeed = vector.ToArray();
                }).ConfigureAwait(false);
                if (rawSeed != null)
                {
                    calibration.Complete();
                    calibration.Calibrate(rawSeed, seedVector);
                    audio = AudioNeighborProfile.Dot(seedVector, seedVector) > 1e-8f;
                }
            }
            catch (CacheUnavailable) { unavailable.Add("cache_unavailable"); }
        }
        else unavailable.Add("analysis_disabled");

        // 有界集合只保留当前前 N 首，每首保留得分最高的版本。完全同分按版本 ID 消歧。
        var best = new Dictionary<int, Match>();
        var order = new SortedSet<Match>(Comparer<Match>.Create(static (x, y) =>
            x.Score != y.Score ? y.Score.CompareTo(x.Score) : x.MusicId.CompareTo(y.MusicId)));
        string? excluded = null;
        if (target != null && snapshot.Versions.TryGetValue(target.Value, out var selected))
            excluded = selected.Source.SongId == seed.Source.SongId ? "same_song" : audio ? "analysis_missing" : "no_matching_tags";
        if (audio)
        {
            var candidate = new float[128];
            signals.Add("audio");
            try
            {
                await reader.ScanAsync((id, raw) =>
                {
                    var version = snapshot.Versions[id];
                    if (!Eligible(version)) return;
                    calibration.Calibrate(raw, candidate);
                    if (AudioNeighborProfile.Dot(candidate, candidate) <= 1e-8f) return;
                    double score = Math.Clamp(AudioNeighborProfile.Dot(seedVector, candidate), -1f, 1f);
                    if (double.IsFinite(score)) Offer(version, score, 0);
                }).ConfigureAwait(false);
            }
            catch (CacheUnavailable) { throw Changed(); }
        }
        else
        {
            if (command.Fallback != "tags") return null;
            unavailable.Add("audio");
            signals.Add("tags");
            var artists = seed.Track.Artists.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var genres = HomeRecommendationService.SplitGenres(seed.Track.Genre).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var version in snapshot.Versions.Values)
            {
                context.Token.ThrowIfCancellationRequested();
                if (!Eligible(version)) continue;
                var track = version.Track;
                int tags = artists.Overlaps(track.Artists) ? 4 : 0;
                if (SongVersionPolicy.IsKnownTag(track.Album.AsSpan().Trim()) &&
                    string.Equals(track.Album.Trim(), seed.Track.Album.Trim(), StringComparison.OrdinalIgnoreCase)) tags |= 2;
                if (genres.Overlaps(HomeRecommendationService.SplitGenres(track.Genre))) tags |= 1;
                if (tags > 0) Offer(version, tags / 7d, tags);
            }
        }
        if (target is int musicId && snapshot.Versions.TryGetValue(musicId, out var explained) &&
            best.TryGetValue(explained.Source.SongId, out var chosen) && chosen.MusicId != musicId) excluded = "other_version";
        return (order.Select((item, index) => new DiscoveryItem(item.MusicId, item.SongId, index + 1,
            audio ? "audio_similarity" : "tag_fallback", Matches(item.Tags), item.Score)).ToList(), excluded);

        bool Eligible(Version version) => version.Source.SongId != seed.Source.SongId && Filter(version, command, now) == null;

        void Offer(Version version, double score, int tags)
        {
            if (target == version.Track.Id) excluded = "outside_selection";
            var item = new Match(score, version.Track.Id, version.Source.SongId, tags);
            if (best.TryGetValue(item.SongId, out var previous))
            {
                if (order.Comparer.Compare(item, previous) >= 0) return;
                order.Remove(previous);
            }
            else if (order.Count == limit)
            {
                if (order.Comparer.Compare(item, order.Max) >= 0) return;
                best.Remove(order.Max.SongId);
                order.Remove(order.Max);
            }
            best[item.SongId] = item;
            order.Add(item);
        }

        static string[] Matches(int tags)
        {
            if (tags == 0) return ["calibrated_cosine"];
            var result = new List<string>();
            if ((tags & 4) != 0) result.Add("artist_match");
            if ((tags & 2) != 0) result.Add("album_match");
            if ((tags & 1) != 0) result.Add("genre_match");
            return result.ToArray();
        }
    }
}
