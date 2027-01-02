using System.Net;
using System.Text.Json;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Services.WebDav;

namespace SourcePluginRegression;

internal static class SourceAccountChecks
{
    private const string Origin = "https://listener.example.invalid";
    private const string Spec = """
        {
          "origin": "https://listener.example.invalid", "identityField":"listener",
          "cookie":"example", "code":"status", "success":1, "expired":[17], "blocked":[18],
          "identityPath":"/me", "identityKeys":["person.key","other.key"],
          "qr":{"start":"/begin","key":"key","link":"/scan?k={key}","poll":"/poll?k={key}",
                "waiting":10,"confirm":11,"accepted":12,"expired":13,"deviceCookie":"challenge"},
          "reads":[{"path":"/picks","cacheSeconds":60,"fields":["status","items.name"]},
                   {"path":"/owned","queries":[{"person":"identity"}]}]
        }
        """;

    private sealed class Fixture : HttpMessageHandler
    {
        internal int Polls, Reads;
        internal string Result = """{"status":1}""";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string? cookie = request.Headers.TryGetValues("Cookie", out var values) ? values.Single() : null;
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            Check(request.Method == HttpMethod.Get && request.RequestUri!.GetLeftPart(UriPartial.Authority) == Origin);
            string body;
            switch (request.RequestUri!.PathAndQuery)
            {
                case "/begin" when cookie == null:
                    response.Headers.Add("Set-Cookie", "challenge=dummy; Secure");
                    body = """{"status":1,"key":"a+b"}""";
                    break;
                case "/poll?k=a%2Bb" when cookie == "challenge=dummy":
                    body = ++Polls == 1 ? """{"status":11}""" : """{"status":12}""";
                    if (Polls > 1) response.Headers.Add("Set-Cookie", "example=dummy-session; HttpOnly; Secure");
                    break;
                case "/me" when cookie == "example=dummy-session":
                    body = """{"status":1,"person":{"key":"a-42"},"other":{"key":"a-42"}}""";
                    break;
                case "/picks" when cookie == "example=dummy-session":
                    Reads++;
                    body = """{"status":1,"items":[{"name":"first","name":"card","extra":1,"extra":2}]}""";
                    response.Headers.Add("Set-Cookie", "example=must-not-reach-script");
                    break;
                case "/owned?person=a-42" when cookie == "example=dummy-session":
                    Reads++;
                    body = Result;
                    break;
                default: throw new InvalidOperationException("Unexpected account operation");
            }
            response.Content = new StringContent(body);
            return Task.FromResult(response);
        }
    }

    internal static async Task RunAsync()
    {
        var permissions = new MusicSourcePermissions(false, false, ["listener.example.invalid"], false, []);
        var fields = new List<SourceConfigFieldDefinition> { new("listener", SourceConfigFieldType.Text, new Dictionary<string, string>()) };
        using var document = JsonDocument.Parse(Spec);
        Check(SourceAccountProfile.TryCompile("test.station", document.RootElement, permissions, fields, out var profile));
        Check(!SourceAccountProfile.TryCompile("test.station", document.RootElement, permissions with { Hosts = [] }, fields, out _));
        Check((permissions with { Account = profile }).ComputePermissionsHash(null) != permissions.ComputePermissionsHash(null));
        var fixture = new Fixture();
        using var http = new HttpClient(fixture);
        var states = new List<(string?, bool)>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var grant = await profile.AuthorizeAsync(http, "a-42", (link, confirm) => states.Add((link, confirm)),
            TimeProvider.System, timeout.Token);
        Check(grant.Identity == "a-42" && states.SequenceEqual([(Origin + "/scan?k=a%2Bb", false), ((string?)null, true)]));
        using var cancelled = new CancellationTokenSource();
        try
        {
            await profile.AuthorizeAsync(http, "", (_, _) => cancelled.Cancel(), TimeProvider.System, cancelled.Token);
            throw new InvalidOperationException("QR cancellation lost");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }

        var context = new SourceConnectionContext(new WebDavSource(), new Dictionary<string, string> { ["listener"] = "a-42" },
            new Dictionary<string, string>(), "sample", "en") { AccountGrant = grant };
        Task<PluginHttpResponseDto> Read(string path) => profile.RequestAsync(http, context,
            new PluginHttpRequestDto { Method = "GET", Url = Origin + path, FollowRedirects = false }, timeout.Token);
        using (var doc = JsonDocument.Parse("""{"items":[{"n\u0061me":"first","name":"last","discard":1,"discard":2},{"name":null}]}"""))
            Check(AccountProjection.Create(["items.name"], null).Select(doc.RootElement) ==
                """{"items":[{"name":"last"},{"name":null}]}""");
        using (var doc = JsonDocument.Parse("""{"person":{"key":"a-42"},"p\u0065rson":{"key":"a-42"}}"""))
            Check(SourceAccountProfile.ReadId(doc.RootElement, ["person.key"], requireFirst: true) == "");
        var result = await Read("/picks");
        Check(result.Headers.Count == 0 && result.Text == """{"status":1,"items":[{"name":"card"}]}""");
        Check((await Read("/picks")).Text == result.Text && fixture.Reads == 1);
        await Expect("PluginHostBlocked", () => Read("/owned?person=other"));
        await Expect("PluginHostBlocked", () => Read("/begin"));
        await Expect("PluginHostBlocked", () => Read("/unlisted"));
        Check(fixture.Reads == 1);
        fixture.Result = """{"status":1,"note":"dummy-session"}""";
        await Expect("InvalidDirectoryResponse", () => Read("/owned?person=a-42"));
        fixture.Result = """{"status":17,"status":1}""";
        await Expect("InvalidDirectoryResponse", () => Read("/owned?person=a-42"));
        fixture.Result = """{"status":1,"nested":{"dup":1,"dup":2}}""";
        Check((await Read("/owned?person=a-42")).Text.Contains("\"dup\":2", StringComparison.Ordinal));
        using (var dupIdDoc = JsonDocument.Parse("""{"person":{"key":"a-42","key":"b-99"}}"""))
            Check(SourceAccountProfile.ReadId(dupIdDoc.RootElement, ["person.key"], requireFirst: true) == "");
        using (var dupSecondaryDoc = JsonDocument.Parse("""{"person":{"key":"a-42"},"other":{"key":"a-42","key":"b-99"}}"""))
            Check(SourceAccountProfile.ReadId(dupSecondaryDoc.RootElement, ["person.key", "other.key"], requireFirst: true) == "");
        fixture.Result = """{"status":17}""";
        await Expect("AuthenticationFailed", () => Read("/owned?person=a-42"));
        await Expect("AuthenticationFailed", () => Read("/picks"));
        Check(fixture.Reads == 5);
        Console.WriteLine("PASS independent account profile, QR confirmation, cancellation, restricted reads, expiry and cache retirement");
    }

    private static async Task Expect(string code, Func<Task> request)
    {
        try { await request(); }
        catch (WebDavException ex) when (ex.Code == code) { return; }
        throw new InvalidOperationException("Missing account error " + code);
    }

    private static void Check(bool value)
    {
        if (!value) throw new InvalidOperationException("Source account invariant failed");
    }
}
