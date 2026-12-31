#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.SourcePlugins;

internal sealed record NativePlaylistChoice(string Id, string Name);
internal sealed record NativePlaylistPage(string State, string Title, string Artist,
    IReadOnlyList<NativePlaylistChoice> Playlists, int? NextOffset);

internal interface INativePlaylistPicker : IDisposable
{
    Task<NativePlaylistPage> LoadAsync(int offset, CancellationToken token);
    Task<string> AddAsync(string playlistId, CancellationToken token);
}

// The plugin can advertise this protocol but cannot supply an endpoint, a ticket or a destination.
internal sealed class NativePlaylistPicker : INativePlaylistPicker
{
    private const string Origin = "http://127.0.0.1:17639";
    private const int MaxFrame = 1024;
    private const int PageSize = 30;
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false, MaxDepth = 6 };
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task> _verify;
    private readonly HashSet<string> _listed = new(StringComparer.Ordinal);
    private string? _ticket;
    private int? _nextOffset = 0;
    private int _busy;

    private NativePlaylistPicker(string ticket, Func<CancellationToken, Task> verify, HttpMessageHandler? handler)
    {
        _ticket = ticket;
        _verify = verify;
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ActivityHeadersPropagator = null
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 128 * 1024
        };
    }

    // Show the dialog before connecting. Only LoadAsync(0) can acquire a ticket, and failure is retryable.
    internal static INativePlaylistPicker Defer(Func<CancellationToken, Task<INativePlaylistPicker>> connect)
        => new Deferred(connect);

    private sealed class Deferred(Func<CancellationToken, Task<INativePlaylistPicker>> connect) : INativePlaylistPicker
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _closed = new();
        private INativePlaylistPicker? _active;
        private bool _disposed;
        private int _busy;

        public async Task<NativePlaylistPage> LoadAsync(int offset, CancellationToken token)
        {
            if (Interlocked.Exchange(ref _busy, 1) != 0) return EmptyPage("blocked");
            try
            {
                INativePlaylistPicker? picker;
                CancellationToken closed;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    picker = _active;
                    closed = _closed.Token;
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closed);
                linked.Token.ThrowIfCancellationRequested();
                if (picker is null)
                {
                    if (offset != 0) return EmptyPage("denied");
                    picker = await connect(linked.Token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (!_disposed && !linked.IsCancellationRequested) _active = picker;
                        else
                        {
                            picker.Dispose();
                            throw new OperationCanceledException(linked.Token);
                        }
                    }
                }
                return await picker.LoadAsync(offset, linked.Token).ConfigureAwait(false);
            }
            finally { Volatile.Write(ref _busy, 0); }
        }

        public async Task<string> AddAsync(string playlistId, CancellationToken token)
        {
            // A write consumes its ticket. A manual retry must list the destinations again with a fresh one.
            if (Interlocked.Exchange(ref _busy, 1) != 0) return "denied";
            try
            {
                INativePlaylistPicker? picker;
                lock (_gate)
                {
                    picker = _active;
                    _active = null;
                }
                if (picker is null) return "denied";
                using (picker) return await picker.AddAsync(playlistId, token).ConfigureAwait(false);
            }
            finally { Volatile.Write(ref _busy, 0); }
        }

        public void Dispose()
        {
            INativePlaylistPicker? picker;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                picker = _active;
                _active = null;
            }
            try { _closed.Cancel(); }
            finally
            {
                _closed.Dispose();
                picker?.Dispose();
            }
        }
    }

    private static bool PositiveId(string? id) => id is { Length: >= 1 and <= 19 } && id[0] != '0' &&
        long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long value) && value > 0 &&
        id.All(char.IsAsciiDigit);

    internal static async Task<INativePlaylistPicker> CreateAsync(string providerId, string userId, string pairingKey,
        string trackId, Func<CancellationToken, Task> verify, CancellationToken token,
        string? pipeName = null, HttpMessageHandler? handler = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (!PositiveId(userId) || !PositiveId(trackId) || string.IsNullOrWhiteSpace(pairingKey) || pairingKey.Length > 512)
                throw new WebDavException("AuthenticationFailed");
            await verify(deadline.Token).ConfigureAwait(false);
            string ticket = await PairAsync(pipeName ?? "Sincerus.Playlist.v1." + providerId,
                userId, pairingKey, trackId, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return new NativePlaylistPicker(ticket, verify, handler);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            handler?.Dispose();
            token.ThrowIfCancellationRequested();
            if (ex is WebDavException) throw;
            throw new WebDavException(deadline.IsCancellationRequested ? "PluginTimeout" : "ConnectionFailed");
        }
    }

    private static async Task<string> PairAsync(string name, string userId, string pairingKey, string trackId,
        CancellationToken token)
    {
        byte[] frame = new byte[4 + MaxFrame];
        try
        {
            using var data = new MemoryStream(frame, 4, MaxFrame);
            using (var writer = new Utf8JsonWriter(data))
            {
                writer.WriteStartObject();
                writer.WriteString("userId", userId);
                writer.WriteString("pairingKey", pairingKey);
                writer.WriteString("trackId", trackId);
                writer.WriteEndObject();
            }
            BinaryPrimitives.WriteInt32LittleEndian(frame, (int)data.Position);
            int length;
            using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification))
            {
                await pipe.ConnectAsync(token).ConfigureAwait(false);
                await pipe.WriteAsync(frame.AsMemory(0, 4 + (int)data.Position), token).ConfigureAwait(false);
                await pipe.ReadExactlyAsync(frame.AsMemory(0, 4), token).ConfigureAwait(false);
                length = BinaryPrimitives.ReadInt32LittleEndian(frame);
                if (length is <= 0 or > MaxFrame) throw new WebDavException("InvalidDirectoryResponse");
                await pipe.ReadExactlyAsync(frame.AsMemory(0, length), token).ConfigureAwait(false);
            }

            using var reply = JsonDocument.Parse(frame.AsMemory(0, length), JsonOptions);
            var root = reply.RootElement;
            switch (root.GetProperty("state").GetString())
            {
                case "ready":
                    var ticket = root.GetProperty("ticket").GetString();
                    if (ticket is { Length: 64 } && ticket.All(char.IsAsciiHexDigitUpper)) return ticket;
                    throw new WebDavException("InvalidDirectoryResponse");
                case "blocked": throw new WebDavException("PluginThrottled");
                case "denied": throw new WebDavException("AuthenticationFailed");
                default: throw new WebDavException("ConnectionFailed");
            }
        }
        finally { CryptographicOperations.ZeroMemory(frame); }
    }

    public async Task<NativePlaylistPage> LoadAsync(int offset, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0) return EmptyPage("blocked");
        try
        {
            if (_nextOffset != offset || _ticket is null) return EmptyPage("denied");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            await _verify(deadline.Token).ConfigureAwait(false);
            var ticket = Volatile.Read(ref _ticket) ?? throw new ObjectDisposedException(nameof(NativePlaylistPicker));
            using var reply = await PostAsync("/playlist/options?offset=" + offset.ToString(CultureInfo.InvariantCulture),
                ticket, deadline.Token).ConfigureAwait(false);
            var page = ParsePage(reply.RootElement, offset);
            await _verify(deadline.Token).ConfigureAwait(false);
            if (page.State == "ready")
            {
                foreach (var choice in page.Playlists) _listed.Add(choice.Id);
                _nextOffset = page.NextOffset;
            }
            return page;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            if (ex is WebDavException) throw;
            return EmptyPage("failed");
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private static NativePlaylistPage EmptyPage(string state) => new(state, "", "", [], null);

    private static NativePlaylistPage ParsePage(JsonElement root, int offset)
    {
        var state = root.GetProperty("state").GetString();
        if (state != "ready") return EmptyPage(state is "denied" or "expired" or "blocked" ? state : "failed");
        string? title = root.GetProperty("title").GetString();
        string? artist = root.GetProperty("artist").GetString();
        var rows = root.GetProperty("playlists");
        if (string.IsNullOrWhiteSpace(title) || title.Length > 1024 || artist is null or { Length: > 2048 } ||
            rows.GetArrayLength() > PageSize) throw new JsonException();

        var items = new List<NativePlaylistChoice>(rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            var id = row.GetProperty("id").GetString();
            var name = row.GetProperty("name").GetString();
            if (id is null || !PositiveId(id) || string.IsNullOrWhiteSpace(name) || name.Length > 512)
                throw new JsonException();
            items.Add(new(id, name));
        }
        int? next = root.TryGetProperty("nextOffset", out var cursor) && cursor.ValueKind != JsonValueKind.Null
            ? cursor.GetInt32() : null;
        if (next <= offset || next > offset + PageSize || next > 100000) throw new JsonException();
        return new(state, title, artist, items.AsReadOnly(), next);
    }

    public async Task<string> AddAsync(string playlistId, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0) return "denied";
        try
        {
            if (_ticket is null || !_listed.Contains(playlistId)) return "denied";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            await _verify(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            // Consume before sending. A lost response cannot distinguish a failed write from a successful one.
            if (Interlocked.Exchange(ref _ticket, null) is not { } ticket) return "denied";
            try
            {
                using var reply = await PostAsync("/playlist/add?pid=" + playlistId, ticket, deadline.Token).ConfigureAwait(false);
                string? state = reply.RootElement.GetProperty("state").GetString();
                return state is "added" or "duplicate" or "blocked" or "expired" or "denied" or "failed" ? state : "unknown";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return "unknown"; }
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private async Task<JsonDocument> PostAsync(string path, string ticket, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post, Origin + path);
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("X-Sincerus-Playlist", ticket);
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false), JsonOptions);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _ticket, null);
        _http.Dispose();
    }
}
