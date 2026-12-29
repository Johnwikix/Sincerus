using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace SourcePluginRegression;

internal static class AccountPolicyChecks
{
    internal static void Run()
    {
        var labels = new Dictionary<string, string> { ["default"] = "Fixture" };
        var descriptor = new MusicSourceProviderDescriptor(
            "fixture.account", false, MusicSourceProviderStatus.Ready, "1.0", "", "", SourceCatalogMode.OnDemand,
            labels, labels, new MusicSourcePermissions(true, false, [], false, []), new MusicSourceProviderCapabilities(),
            [
                new("language", SourceConfigFieldType.Choice, labels),
                new("tenant", SourceConfigFieldType.Text, labels, ImmutableAfterCreate: true),
                new("credential", SourceConfigFieldType.Secret, labels)
            ]);

        static WebDavSource Draft(string json = "{}") => new()
        {
            Id = 23, Kind = RemoteSourceKind.Plugin, ProviderId = "fixture.account",
            UserName = "fixture", BaseUri = "https://example.invalid/", ProviderConfigJson = json
        };

        var previous = Draft("""{"language":"ja","tenant":"a"}""");
        var next = Draft("""{"tenant":"a","language":"de"}""");
        Check(!OnlineAccountPolicy.Changed(previous, next, descriptor), "preference changes keep the same account");
        Check(OnlineAccountPolicy.Changed(previous, Draft("""{"tenant":"b"}"""), descriptor),
            "plugin immutable fields identify an account");
        next.BaseUri = "https://other.invalid/";
        Check(OnlineAccountPolicy.Changed(previous, next, descriptor), "server change clears credential inheritance");
        next.BaseUri = previous.BaseUri;
        next.UserName = "other";
        Check(OnlineAccountPolicy.Changed(previous, next, descriptor), "user name change clears credential inheritance");

        var fake = new Dictionary<string, string> { ["credential"] = "local", ["removed"] = "old" };
        int reads = 0;
        IReadOnlyDictionary<string, string> Load() { reads++; return fake; }
        var secrets = OnlineAccountPolicy.ContextSecrets(descriptor, null, Load);
        Check(secrets.Count == 1 && secrets["credential"] == "local" && reads == 1,
            "the current declaration exposes only the retained synthetic credential");
        Check(!OnlineAccountPolicy.ContextSecrets(descriptor, fake, Load).ContainsKey("removed") && reads == 1,
            "a tested draft cannot carry undeclared keys");
        Check(OnlineAccountPolicy.ContextSecrets(descriptor with { ConfigFields = [] }, null, Load).Count == 0 && reads == 1,
            "removing all credential fields eliminates the vault read");
        Check(ReferenceEquals(OnlineAccountPolicy.ContextSecrets(descriptor with { CatalogMode = SourceCatalogMode.Tree }, fake, Load), fake),
            "tree sources retain their existing credential contract");

        foreach (string key in new[] { "username", "userId", "account", "accountId", "LOGIN" })
        {
            var legacy = descriptor with { ConfigFields = [new(key, SourceConfigFieldType.Text, labels)] };
            var a = Draft(SourceConfigJson.SerializeStringMap(new Dictionary<string, string> { [key] = "a" }));
            var b = Draft(SourceConfigJson.SerializeStringMap(new Dictionary<string, string> { [key] = "b" }));
            Check(OnlineAccountPolicy.Changed(a, b, legacy) && OnlineAccountPolicy.Changed(a, Draft(), legacy),
                $"legacy {key} changes and removals cannot inherit the old account");
        }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine("PASS D03 " + name);
    }
}
