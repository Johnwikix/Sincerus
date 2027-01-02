using System.Collections.ObjectModel;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.ViewModel.Pages;

// 只补齐未链接 WinUI 外壳的状态。防抖、取消、候选发布都执行生产 partial。
public sealed record GlobalSearchSuggestionItem(string DisplayText, string QueryText, bool IsOnlineAction, string Glyph)
{
    public static GlobalSearchSuggestionItem OnlineAction(string query) => new("", query, true, "");
}

public sealed partial class DiscoverViewModel
{
    private readonly NullLogger<DiscoverViewModel> _logger = NullLogger<DiscoverViewModel>.Instance;
    private readonly DelayedSource _session = new();
    private bool _active = true;
    private bool _stopped = false;
    private (WebDavSource? Source, OnDemandCapabilities Capabilities)? SelectedSource { get; set; }
    private sealed record Scope(string Kind);
    private Scope? SelectedScope { get; set; } = new("artist");

    private sealed record Request(int? Source, string Query, string Kind, CancellationToken Token)
    {
        public TaskCompletionSource<string[]> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DelayedSource
    {
        public Channel<Request> Requests { get; } = Channel.CreateUnbounded<Request>();

        public Task<string[]> SuggestAsync(int? sourceId, string query, string kind, CancellationToken token)
        {
            // 故意允许取消后才返回，检验迟到结果不会写入新的输入框。
            var request = new Request(sourceId, query, kind, token);
            Requests.Writer.TryWrite(request);
            return request.Reply.Task;
        }
    }

    internal static async Task CheckSuggestionTimingAsync()
    {
        // 串行处理输入和网络续体，避免测试线程与 ObservableCollection 并发读写。
        var pair = new ConcurrentExclusiveSchedulerPair();
        try
        {
            var vm = new DiscoverViewModel();
            await Task.Factory.StartNew(vm.ExerciseAsync, CancellationToken.None,
                TaskCreationOptions.None, pair.ExclusiveScheduler).Unwrap().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { pair.Complete(); }
    }

    private async Task ExerciseAsync()
    {
        var global = new ObservableCollection<GlobalSearchSuggestionItem>();
        var owner = TaskScheduler.Current;
        bool offScheduler = false;
        global.CollectionChanged += (_, _) => offScheduler |= TaskScheduler.Current != owner;
        SearchSuggestions.CollectionChanged += (_, _) => offScheduler |= TaskScheduler.Current != owner;

        var source = new WebDavSource { Id = 42 };
        SelectedSource = (source, new(SearchArtists: true));
        UpdateSearchSuggestions("unavailable");
        if (_suggestionCts is not null) throw new Exception("Source without suggestion support started a request.");

        SelectedSource = (source, new(SearchArtists: true, Suggest: true));
        UpdateSearchSuggestions("d");
        UpdateSearchSuggestions("de");
        UpdateSearchSuggestions("deep");
        var old = await _session.Requests.Reader.ReadAsync();
        if (old is not { Query: "deep", Source: 42, Kind: "artist" }) throw new Exception("Wrong debounce result or scope.");

        UpdateSearchSuggestions("next");
        var current = await _session.Requests.Reader.ReadAsync();
        if (!old.Token.IsCancellationRequested || current.Query != "next") throw new Exception("Previous query not cancelled.");
        current.Reply.SetResult(["next result"]);
        await Task.Yield();
        old.Reply.SetResult(["stale"]);
        await Task.Yield();
        if (SearchSuggestions is not [{ QueryText: "next result" }]) throw new Exception("Stale response changed suggestions.");

        // 焦点短暂离开已完成的候选框时，控件仍需要现有项处理选择。
        CancelPendingSuggestions(SearchSuggestions);
        if (SearchSuggestions is not [{ QueryText: "next result" }])
            throw new Exception("Blur removed a selectable suggestion.");

        SelectedScope = null;
        UpdateSearchSuggestions("no-scope", global);
        if (_suggestionCts is not null || SearchSuggestions.Count != 0 || global.Count != 0)
            throw new Exception("A missing scope queued a request or left stale actions.");

        SelectedSource = (null, new(SearchAlbums: true, Suggest: true));
        SelectedScope = new("album");
        UpdateSearchSuggestions(new string('x', 257), global);
        if (_suggestionCts is not null || global.Count != 1)
            throw new Exception("Long query should retain only the explicit search action.");

        UpdateSearchSuggestions("  aggregate  ", global);
        var aggregate = await _session.Requests.Reader.ReadAsync();
        if (aggregate is not { Query: "aggregate", Source: null, Kind: "album" })
            throw new Exception("Aggregate query reused an old source or category.");
        CancelPendingSuggestions(global);
        aggregate.Reply.SetResult(["late after blur"]);
        await Task.Yield();
        if (!aggregate.Token.IsCancellationRequested || global is not [{ QueryText: "aggregate" }])
            throw new Exception("A late reply replaced an action during selection.");

        UpdateSearchSuggestions("  ", global);
        if (_suggestionCts is not null || global.Count != 0)
            throw new Exception("Empty input left an online search action.");
        Console.WriteLine("PASS: no scope, aggregate album, long/empty queries and focus cancellation.");

        UpdateSearchSuggestions("global", global);
        CancelPendingSuggestions(SearchSuggestions);
        var pending = await _session.Requests.Reader.ReadAsync();
        if (pending.Token.IsCancellationRequested || SearchSuggestions.Count != 0 || global.Count != 1)
            throw new Exception("Focus hand-off cancelled another field or lost the online action.");

        _active = false;
        ClearSuggestions();
        pending.Reply.SetResult(["late"]);
        await Task.Yield();
        if (!pending.Token.IsCancellationRequested || global.Count != 0 || offScheduler)
            throw new Exception("Suggestion publication outlived the page or escaped its scheduler.");
        Console.WriteLine("PASS: suggestion debounce, scope, late replies, input hand-off and page cancellation.");
    }
}
