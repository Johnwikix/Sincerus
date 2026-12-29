using System.Text;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;

namespace SourcePluginRegression;

internal static class DiscoverLayoutChecks
{
    private const string Simple = """{"id":"home","data":"none","blocks":[{"id":"q","type":"searchBox"}]}""";
    private const string List = """{"id":"songs","type":"items","bind":"items","view":"list","onItem":"primary"}""";
    private const string Label = """{"id":"label","type":"heading","text":{"default":"Browse","de":"Musik","de-DE":"Titel"}}""";
    private static readonly OnDemandCapabilities Caps = new(true, true, true, true, true);
    private static readonly string[] Exports = ["search", "browse", "getCollection"];

    private static void Check(bool pass, string label)
    {
        if (!pass) throw new InvalidOperationException("D02 " + label);
        Console.WriteLine("PASS D02 " + label);
    }

    private static DiscoverLayout Compile(string json) =>
        DiscoverLayoutCompiler.Compile(Encoding.UTF8.GetBytes(json), Caps, Exports);

    private static string Root(params string[] pages) => "{\"pages\":[" + string.Join(",", pages) + "]}";
    private static string Search(params string[] blocks) =>
        "{\"id\":\"search\",\"data\":\"search\",\"blocks\":[" + string.Join(",", blocks) + "]}";

    internal static void Run(string repoRoot)
    {
        // The review document contains the five-page reference contract. Check the actual sample
        // when present and run all other cases independently of documentation or a network.
        string sample = Path.Combine(repoRoot, "docs", "发现页插件化重构设计方案.md");
        if (File.Exists(sample))
        {
            var json = File.ReadAllText(sample).Replace("\r\n", "\n").Split("\u0060\u0060\u0060json\n")
                .Skip(1).Select(s => s.Split("\n\u0060\u0060\u0060")[0]).First(s => s.Contains("featured-albums"));
            var layout = Compile(json);
            Check(layout.Pages.Count == 5 && layout.Diagnostics.IsEmpty, "reference five-route layout compiles");
            Check(layout.Pages["home"].Blocks[^1] is DiscoverLayoutItems { Overrides.Length: 2 } content &&
                content.Overrides[0] is { SectionId: "featured-albums", CardSize: 128, View: DiscoverItemView.Grid } &&
                content.Overrides[1].View == DiscoverItemView.Shelf, "section override order and card sizes");
            Check(layout.Pages["artist"].Blocks[0] is DiscoverEntityHeader { Circle: true } &&
                layout.Pages["album"].Blocks[1] is DiscoverActionBar bar && bar.Actions.SequenceEqual(["playAll", "queueAllNext"]),
                "typed header and collection commands");
        }

        var inherited = Compile(Root(Search(List), Simple.Replace("\"searchBox\"",
            "\"searchBox\",\"order\":[\"album\",\"radio\",\"track\"]")));
        Check(inherited.Pages["search"].SearchOrder.SequenceEqual(["album", "track", "artist", "playlist"]) &&
            inherited.Pages["search"].Blocks[0] is DiscoverSearchBox, "inherited order, filtering and injected search slot");
        var heading = (DiscoverHeading)Compile(Root(Search(Label, List))).Pages["search"].Blocks[1];
        Check(heading.Localize("de-DE") == "Titel" && heading.Localize("de-AT") == "Musik" &&
              heading.Localize("zh-CN") == "Browse", "exact, base and fallback translation");
        var node = Search(List).Replace("\"search\",\"data\":\"search\"", "\"node\",\"data\":\"browse\"");
        Check(Compile(Root(node)).Pages.ContainsKey("node"), "partial layout without home");
        Check(!DiscoverLayoutCompiler.Compile(Encoding.UTF8.GetBytes(Root(node)), Caps, ["search"]).IsValid,
            "no browse without export");
        Check(!DiscoverLayoutCompiler.Compile(Encoding.UTF8.GetBytes(Root(Simple)), new(LiveStreams: true) { SearchRadio = false }, Exports).IsValid,
            "no artificial radio search");
        Check(!Compile(Root(Simple, Simple)).IsValid, "duplicate route invalidates whole layout");
        Check(!Compile(Root(Simple, "{}")).IsValid, "missing id invalidates whole layout");
        Check(!Compile("{\"pages\":[],\"pages\":[" + Simple + "]}").IsValid, "duplicate root field");
        Check(!Compile(Root(Simple).Replace("pages", "Pages")).IsValid, "case-sensitive fields");
        Check(!Compile(Root(Simple) + "{}").IsValid, "trailing object");
        Check(!Compile(Root(Simple, Search(Label.Replace("Browse", new string('x', 121)), List))).IsValid,
            "text budget affects whole layout");
        Check(Compile(Root(Search(Label.Replace("Browse", new string('x', 120)), List))).IsValid, "120 code units");
        // UI v1 cannot use all 12 slots meaningfully. Invalid block semantics affect
        // only search, whereas exceeding the structural budget must also discard home.
        var twelveBlocks = Compile(Root(Simple, Search(Enumerable.Repeat(List, 12).ToArray())));
        var thirteenBlocks = Compile(Root(Simple, Search(Enumerable.Repeat(List, 13).ToArray())));
        Check(twelveBlocks.Pages.ContainsKey("home") && twelveBlocks.Diagnostics.Single().Code == "ContentPosition" &&
            !thirteenBlocks.IsValid && thirteenBlocks.Diagnostics.Single().Code == "LayoutBudget",
            "12 blocks reach per-route validation and 13 exceed the global limit");
        var padded = Root(Simple).PadRight(65536);
        Check(Compile(padded).IsValid && !Compile(padded + " ").IsValid, "64 KiB raw byte limit");
        // Root, pages, page and blocks consume four levels before the nested array.
        static string Nested(int depth) => Root(Simple, Search(new string('[', depth - 4) + "0" + new string(']', depth - 4)));
        var atDepth = Compile(Nested(12));
        var overDepth = Compile(Nested(13));
        Check(atDepth.Pages.ContainsKey("home") && atDepth.Diagnostics.Single().Code == "ExpectedObject" &&
            !overDepth.IsValid && overDepth.Diagnostics.Single().Code == "LayoutJson",
            "JSON depth 12 reaches per-route validation and depth 13 fails parsing");
        Check(!Compile(Root(Simple, Simple.Replace("\"home\"", "\"home\",\"id\":\"search\""))).IsValid,
            "ambiguous page identity invalidates the whole layout");
        var variants = string.Join(",", Enumerable.Range(0, 15).Select(i => $"\"en-{i}\":\"Text\""));
        string dictionary = Label.Replace("\"de\":\"Musik\",\"de-DE\":\"Titel\"", variants);
        Check(Compile(Root(Search(dictionary, List))).IsValid && !Compile(Root(Simple,
            Search(dictionary.Replace("\"default\"", "\"ja\":\"T\",\"default\""), List))).IsValid, "16 language entries");
        var six = new List<string> { Simple, Search(List), node };
        foreach (string kind in new[] { "artist", "album", "playlist" })
            six.Add(Search(List.Replace("\"bind\":\"items\"", "\"bind\":\"tracks\""))
                .Replace("\"search\",\"data\":\"search\"", $"\"{kind}\",\"data\":\"collection\""));
        Check(Compile(Root(six.ToArray())).Pages.Count == 6 &&
            !Compile(Root(six.Append("""{"id":"other"}""").ToArray())).IsValid, "six-route budget");
        var browseOnly = """
            {"id":"home","data":"browse","blocks":[{"id":"s","type":"sections","bind":"sections",
            "view":"list","onItem":"primary","onMore":"openNode","overrides":[{"sectionId":"a","view":"grid"}]}]}
            """;
        var browsePlan = DiscoverLayoutCompiler.Compile(Encoding.UTF8.GetBytes(Root(browseOnly)), new(Browse: true), ["browse"]);
        Check(browsePlan.IsValid && browsePlan.Pages["home"].Blocks is [DiscoverLayoutItems], "browse only, no search slot");
        Check(!Compile(Root(browseOnly.Replace("openNode", "playAll"))).IsValid, "invalid section action");
        Check(!Compile(Root(browseOnly.Replace("\"view\":\"grid\"", "\"view\":\"grid\"},{\"sectionId\":\"a\""))).IsValid,
            "repeated section override");
        Check(!DiscoverLayoutCompiler.Compile(Encoding.UTF8.GetBytes(Root(six[3])), Caps, ["search", "browse"]).IsValid,
            "no collection without export");
        Check(!Compile(Root(six[3].Replace("\"blocks\":[", "\"blocks\":[{\"id\":\"edit\",\"type\":\"actionBar\",\"actions\":[\"addToPlaylist\"]},"))).IsValid,
            "action bar may not select tracks implicitly");
        Check(!Compile(Root(Simple.Replace("\"searchBox\"", "\"searchBox\",\"order\":[\"track\",\"track\"]"))).IsValid,
            "duplicate scope");
        Check(!Compile(Root(Search(Label.Replace("\"de\"", "\"DE-de\""), List))).IsValid, "case-folded locale collision");
        Check(!Compile(Root(Search(Label.Replace("Browse", @"\u0000"), List))).IsValid, "embedded control character");
        Check(!Compile(Root(Search(List.Replace("\"view\":\"list\"", "\"view\":\"list\",\"size\":\"10000\"")))).IsValid,
            "no absolute sizing");
        Check(!Compile(Root(Search(List.Replace("\"view\":\"list\"", "\"view\":\"list\",\"font\":\"file\"")))).IsValid,
            "no plugin font");

        foreach (var (name, bad) in new (string, string)[]
        {
            ("unknown route", Search(List).Replace("\"search\",\"data\"", "\"custom\",\"data\"")),
            ("unsupported view", Search(List.Replace("\"list\"", "\"shelf\""))),
            ("wrong data", Search(List).Replace("\"data\":\"search\"", "\"data\":\"none\"")),
            ("unknown component", Search(List.Replace("\"type\":\"items\"", "\"type\":\"choice\""))),
            ("duplicate property", Search(List.Replace("\"list\"", "\"list\",\"view\":\"grid\""))),
            ("wrong typed block", Search("[]", List)),
            ("duplicate block", Search(Label, Label, List)),
            ("uppercase component id", Search(List.Replace("songs", "Songs"))),
            ("duplicate search slot", Search("""{"id":"q","type":"searchBox"},{"id":"r","type":"searchBox"}""", List)),
            ("bad bind", Search(List.Replace("\"bind\":\"items\"", "\"bind\":\"config\""))),
            ("invalid action", Search(List.Replace("primary", "playAll"))),
            ("duplicate action", Search(List.Replace("\"primary\"", "\"primary\",\"actions\":[\"favorite\",\"favorite\"]"))),
            ("script callback", Search(List.Replace("\"primary\"", "\"primary\",\"onUiEvent\":\"import\""))),
            ("private target", Search(List.Replace("\"primary\"", "\"primary\",\"playlistId\":1"))),
            ("remote URL", Search(List.Replace("\"primary\"", "\"primary\",\"src\":\"https://invalid.test/\""))),
            ("missing default", Search(Label.Replace("default", "en"), List)),
            ("wrong kind", Search(List.Replace("\"primary\"", "\"primary\",\"viewByKind\":{\"radio\":\"grid\"}"))),
            ("content not last", Search(List, Label)),
            ("missing content", Search(Label))
        })
        {
            var result = Compile(Root(Simple, bad));
            Check(result.Pages.Count == 1 && result.Pages.ContainsKey("home") &&
                  result.Diagnostics.Length == 1, "route isolation: " + name);
        }
    }
}
