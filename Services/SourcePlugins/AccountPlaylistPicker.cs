#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.WebDav;
using static WinUIMusicPlayer.Services.SourcePlugins.SourceAccountProfile;

namespace WinUIMusicPlayer.Services.SourcePlugins;

// One short-lived picker per explicit user action. No script callback ever sees
// the selected destination, and the public read API cannot issue a mutation.
internal sealed class AccountPlaylistPicker(AccountApi api, string track, Func<CancellationToken, Task> verify,
    CancellationToken session, CancellationToken plugin) : INativePlaylistPicker
{
    private readonly AccountPlaylist _spec = api.Spec.Playlist!;
    private readonly Dictionary<string, int> _listed = new(StringComparer.Ordinal);
    private readonly long _expires = Environment.TickCount64 + 180000;
    private int _consumed;
    private int? _offset = 0;
    private int _upstream;
    private Batch? _pending;
    private string _title = "", _artist = "";
    private sealed record Batch(Queue<NativePlaylistChoice> Items, int Count, bool More);

    private async Task VerifyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Environment.TickCount64 >= _expires) throw new WebDavException("AuthenticationFailed");
        await verify(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    private string Expand(string template, int offset = 0) => template
        .Replace("{user}", api.Identity).Replace("{track}", track)
        .Replace("{limit}", _spec.PageSize.ToString(CultureInfo.InvariantCulture))
        .Replace("{offset}", offset.ToString(CultureInfo.InvariantCulture));

    private string Name(JsonElement row) =>
        At(row, _spec.Name) is { ValueKind: JsonValueKind.String } value &&
            value.GetString()?.Trim() is { Length: > 0 and <= 512 } name ? name : "";

    private async Task<Batch> LoadOwnedAsync(int offset, CancellationToken token)
    {
        using var body = await api.NativeAsync(Expand(_spec.List, offset), null, token).ConfigureAwait(false);
        var rows = At(body.RootElement, _spec.Items);
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 100000) throw new JsonException();
        var choices = new Queue<NativePlaylistChoice>();
        foreach (var row in rows.EnumerateArray())
        {
            bool hasSubscribed = TryAtUnique(row, _spec.Subscribed, out var subscribed, out bool subscribedDup);
            if (ReadId(row, _spec.Owners) != api.Identity ||
                subscribedDup || (hasSubscribed && subscribed.ValueKind != JsonValueKind.False) ||
                ReadId(row, _spec.Ids) is not { Length: > 0 } id ||
                Name(row) is not { Length: > 0 } name) continue;
            choices.Enqueue(new(id, name));
        }
        bool hasMore = TryAtUnique(body.RootElement, _spec.More, out var more, out bool moreDup);
        if (moreDup) throw new JsonException();
        int count = rows.GetArrayLength();
        return new(choices, count, !hasMore ? count == _spec.PageSize : more.ValueKind == JsonValueKind.True);
    }

    public async Task<NativePlaylistPage> LoadAsync(int offset, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, session, plugin);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        try
        {
            if (offset != _offset || !IsId(track) || Volatile.Read(ref _consumed) != 0)
                return new("denied", "", "", [], null);
            await VerifyAsync(ct).ConfigureAwait(false);
            if (_title.Length == 0)
            {
                using var body = await api.NativeAsync(Expand(_spec.Track), null, ct).ConfigureAwait(false);
                var rows = At(body.RootElement, _spec.Tracks);
                if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != 1 ||
                    ReadId(rows[0], _spec.Ids) != track || Name(rows[0]) is not { Length: > 0 } title)
                    throw new JsonException();
                var artists = At(rows[0], _spec.Artists);
                if (artists.ValueKind == JsonValueKind.Array)
                    _artist = string.Join(" / ", artists.EnumerateArray().Take(16).Select(Name).Where(n => n.Length != 0));
                _title = title;
            }
            var batch = _pending ?? await LoadOwnedAsync(_upstream, ct).ConfigureAwait(false);
            await VerifyAsync(ct).ConfigureAwait(false);
            var choices = new List<NativePlaylistChoice>();
            while (choices.Count < _spec.PageSize && batch.Items.TryDequeue(out var choice))
            {
                _listed[choice.Id] = _upstream;
                choices.Add(choice);
            }
            _pending = batch.Items.Count != 0 ? batch : null;
            if (_pending == null) _upstream += batch.Count;
            int next = offset + Math.Min(_spec.PageSize, batch.Count);
            _offset = (_pending != null || batch.More) && next > offset && next <= 100000 && _upstream <= 100000 ? next : null;
            return new("ready", _title, _artist, choices, _offset);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new(State(e, false), "", "", [], null);
        }
    }

    public async Task<string> AddAsync(string playlistId, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _consumed, 1) != 0 || !_listed.TryGetValue(playlistId, out int start)) return "denied";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, session, plugin);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        bool writing = false;
        try
        {
            await VerifyAsync(ct).ConfigureAwait(false);
            using var identity = await api.NativeAsync(api.Spec.IdentityPath, null, ct).ConfigureAwait(false);
            var batch = await LoadOwnedAsync(start, ct).ConfigureAwait(false);
            if (!batch.Items.Any(item => item.Id == playlistId)) return "denied";
            var form = _spec.Form.ToDictionary(p => p.Key, p => Expand(p.Value).Replace("{playlist}", playlistId));
            await VerifyAsync(ct).ConfigureAwait(false);
            writing = true;
            using var receipt = await api.NativeAsync(_spec.Add, form, ct).ConfigureAwait(false);
            return "added";
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return State(e, writing); }
    }

    private static string State(Exception e, bool writing) => (e as WebDavException)?.Code switch
    {
        "PlaylistDuplicate" => "duplicate",
        "PlaylistRejected" => "failed",
        "PluginHostBlocked" => "blocked",
        "AuthenticationFailed" or "ResourceChanged" => "expired",
        _ => writing ? "unknown" : "failed"
    };

    public void Dispose() => Interlocked.Exchange(ref _consumed, 1);
}
