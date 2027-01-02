using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using WinUIMusicPlayer.Model;
using static ManualRemoteSyncChecks;
using static SyncHttpFixture;

// The MSIX host and the stand-alone checks share the same stateful, loopback-only peers.
// Never bind a configured URL, read ambient account settings or log signed request URLs.
internal sealed class ProviderLoopback : IAsyncDisposable
{
    internal const string Track = "10000000000000000000000000000020";
    internal const string Shared = "10000000000000000000000000000021";
    internal const string Owned = "10000000000000000000000000000022";
    private readonly WebApplication _app;
    private readonly string _password;
    private int _holdDav;
    private string? _limitedPath;
    internal void LimitNextRequest(string path) => Volatile.Write(ref _limitedPath, path);
    internal IReadOnlyDictionary<RemoteSourceKind, Account> Accounts { get; private set; } = NewAccounts();
    internal Uri Root => new(_app.Urls.Single());

    private ProviderLoopback(string password)
    {
        _password = password;
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.Run(ServeAsync);
    }

    private static Dictionary<RemoteSourceKind, Account> NewAccounts()
    {
        Dictionary<RemoteSourceKind, Account> accounts = [];
        foreach (var kind in Enum.GetValues<RemoteSourceKind>())
        {
            if (kind == RemoteSourceKind.WebDav) continue;
            var account = new Account("listener", kind);
            account.AddPlaylist(Shared, $"Read only {kind}", [Track], readOnly: true);
            account.AddPlaylist(Owned, $"Import {kind}", [Track]);
            accounts.Add(kind, account);
        }
        return accounts;
    }

    internal static async Task<ProviderLoopback> StartAsync(string password, CancellationToken token)
    {
        var server = new ProviderLoopback(password);
        try
        {
            await server._app.StartAsync(token);
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    internal static async Task ListenAsync(string package, CancellationToken token)
    {
        await using var server = await StartAsync(package, token);
        Console.WriteLine(server.Root.Port);
        while (await Console.In.ReadLineAsync(token) is { } command)
        {
            if (command == "reset") server.Accounts = NewAccounts();
            else if (command == "hold-dav") Interlocked.Exchange(ref server._holdDav, 1);
            else break;
            Console.WriteLine("ready");
        }
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task ServeAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var token = context.RequestAborted;
        var parts = request.Path.Value!.Split('/', 3);
        if (parts.Length != 3 || !Enum.TryParse<RemoteSourceKind>(parts[1], out var kind) || kind.ToString() != parts[1])
        {
            response.StatusCode = 404;
            return;
        }
        string path = parts[2];
        using var content = new MemoryStream();
        await request.Body.CopyToAsync(content, token);
        var body = content.ToArray();
        if (!Authorized(kind, path, request, body))
        {
            response.StatusCode = 401;
            return;
        }
        if (path == Volatile.Read(ref _limitedPath))
        {
            Volatile.Write(ref _limitedPath, null);
            response.StatusCode = StatusCodes.Status429TooManyRequests;
            response.Headers.RetryAfter = "60";
            return;
        }
        if (kind == RemoteSourceKind.WebDav)
        {
            if (Interlocked.Exchange(ref _holdDav, 0) == 1)
            {
                Console.WriteLine("enumerating");
                try { await Task.Delay(TimeSpan.FromSeconds(45), token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    Console.WriteLine("disconnected");
                    return;
                }
            }
            response.StatusCode = 207;
            response.ContentType = "application/xml";
            await response.WriteAsync("""
                <d:multistatus xmlns:d="DAV:">
                  <d:response><d:href>/WebDav/sample.flac</d:href><d:propstat>
                    <d:prop><d:resourcetype/><d:getcontentlength>12345</d:getcontentlength><d:getetag>file1</d:getetag></d:prop>
                    <d:status>HTTP/1.1 200 OK</d:status>
                  </d:propstat></d:response>
                </d:multistatus>
                """, token);
            return;
        }

        using var message = new HttpRequestMessage(new HttpMethod(request.Method), new Uri(Root, path + request.QueryString))
        {
            Content = new ByteArrayContent(body)
        };
        try
        {
            using var answer = Catalog(path, request) ?? await Accounts[kind].RespondAsync(message, token);
            response.StatusCode = (int)answer.StatusCode;
            if (answer.StatusCode == HttpStatusCode.NoContent) return;
            response.ContentType = "application/json";
            await answer.Content.CopyToAsync(response.Body, token);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ResponseEnded)
        {
            // A committed mutation may lose the entire HTTP response.
            context.Abort();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Fixture failure {kind} {request.Method} {ex.GetType().Name}");
            throw;
        }
    }

    private bool Authorized(RemoteSourceKind kind, string path, HttpRequest request, byte[] body)
    {
        switch (kind)
        {
            case RemoteSourceKind.Jellyfin:
                if (path != "Users/AuthenticateByName")
                    return request.Headers.Authorization.ToString().Contains("Token=\"fixture-session\"", StringComparison.Ordinal);
                using (var login = JsonDocument.Parse(body))
                    return login.RootElement.GetProperty("Username").GetString() == "listener" &&
                        login.RootElement.GetProperty("Pw").GetString() == _password;
            case RemoteSourceKind.Navidrome:
                string salt = request.Query["s"].ToString();
                return request.Query["u"] == "listener" && salt.Length > 0 &&
                    request.Query["t"] == Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(_password + salt)));
            case RemoteSourceKind.FeiNiu:
                if (path != "music/api/v1/track/list" && !request.Headers.ContainsKey("authx")) return false;
                if (path != "music/api/v1/user/password-login") return request.Headers.Cookie == "music-token=fixture-session";
                using (var login = JsonDocument.Parse(body))
                    return login.RootElement.GetProperty("username").GetString() == "listener" &&
                        login.RootElement.GetProperty("password").GetString() ==
                        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_password)));
            case RemoteSourceKind.WebDav:
                return request.Method == "PROPFIND" && request.Headers.Authorization ==
                    "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("listener:" + _password));
            default:
                return false;
        }
    }

    private static HttpResponseMessage? Catalog(string path, HttpRequest request) => path switch
    {
        "Items" when request.Query["includeItemTypes"] == "Audio" && !request.Query.ContainsKey("filters") =>
            Json($$"""{"TotalRecordCount":1,"Items":[{"Id":"{{Track}}","Name":"Jellyfin track","Type":"Audio","Container":"flac"}]}"""),
        "rest/getAlbumList2.view" => Json("""{"subsonic-response":{"status":"ok","albumList2":{"album":[{"id":"a"}]}}}"""),
        "rest/getAlbum.view" => Json($$$$"""{"subsonic-response":{"status":"ok","album":{"id":"a","song":[{"id":"{{{{Track}}}}","title":"Navidrome track","suffix":"flac"}]}}}"""),
        "music/api/v1/track/list" => Json($$$"""{"code":0,"data":{"total":1,"list":[{"guid":"{{{Track}}}","title":"FeiNiu track","audioSpec":{"format":"flac"}}]}}"""),
        _ => null
    };
}
