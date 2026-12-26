using System.Collections.Generic;
using System.Text;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

internal static partial class MusicPlaylistFile
{
    internal readonly partial record struct Entry
    {
        internal static Entry From(PlayListMusic row) => new(row.M3u8Path!, row.M3u8ExtInfo,
            row.M3u8Cue, row.M3u8CueStart, row.M3u8CueStop);
    }

    internal static void WriteEntry(StringBuilder output, PlayListMusicItem item)
    {
        if (item is { IsUnavailable: true, M3u8Relation: { } relation })
            WriteEntry(output, Entry.From(relation));
        else
            WriteEntry(output, item.Music);
    }

    internal static void WriteEntry(StringBuilder output, Music music, string? pathOverride = null) =>
        WriteEntry(output, music.Title, music.Author, music.Duration, music.CueTrackNo, music.CuePath,
            music.StartSample, music.EndSample, music.SampleRate, music.Path, pathOverride);

    internal readonly partial record struct TrackKey
    {
        internal static TrackKey? From(Music music, bool includeUnavailable = false)
        {
            if (!includeUnavailable && (music.IsDetached || music.IsCueContainer)) return null;
            return From(music.Path, music.CuePath, music.CueTrackNo, includeUnavailable || music.CueMappingActive);
        }
    }

    internal static bool Matches(Entry entry, Music music, bool includeUnavailable = false) =>
        TrackKey.From(entry) is { } key && TrackKey.From(music, includeUnavailable) == key;

    internal static bool MatchesCueRange(Entry entry, Music music) =>
        MatchesCueRange(entry.CueStart, entry.CueStop, music.StartSample, music.EndSample, music.SampleRate);

    internal sealed class LibraryIndex
    {
        private readonly Dictionary<TrackKey, Music> _tracks = [];

        internal LibraryIndex(IEnumerable<Music> music)
        {
            foreach (var track in music) Add(track);
        }

        internal Music? Find(Entry entry) => TrackKey.From(entry) is { } key ? _tracks.GetValueOrDefault(key) : null;

        internal void Add(Music music)
        {
            if (TrackKey.From(music) is not { } key) return;
            if (!_tracks.TryGetValue(key, out var previous) || previous.IsMissing && !music.IsMissing ||
                previous.IsMissing == music.IsMissing && music.Id <= previous.Id)
                _tracks[key] = music;
        }
    }
}
