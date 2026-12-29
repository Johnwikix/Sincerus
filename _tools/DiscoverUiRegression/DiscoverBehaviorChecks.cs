#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    // 合成查询结果交给生产页面，后续动作走真实隔离曲库。
    private async Task CheckBehaviorAsync(WebDavSource source)
    {
        var initialSource = Model.SelectedSource ?? throw new InvalidOperationException("Missing initial test source");
        var initialScope = Model.SelectedScope;
        int initialCount = Model.SourceOptions.Count;
        var other = new WebDavSource { Id = SourceB.Id, Name = SourceB.Name, IncludeInGlobalSearch = false };
        var browse = new OnDemandCapabilities(SearchAlbums: true, Browse: true, Suggest: true);
        var tracks = new OnDemandCapabilities(SearchTracks: true);
        var participating = new WebDavSource { Id = source.Id, Name = "Offline A", IncludeInGlobalSearch = true };
        var only = new DiscoverSourceOption(other.Id, other.Name, browse, other);

        // 模拟正式重建来源列表期间的守卫。测试目标是生产分类算法和 SelectorBar 发布链。
        try
        {
            var none = Aggregate([Entry(other, browse)]);
            Check(none.Browse && !none.HasSearch && !none.Suggest, "D01 excluded source retains only browse");
            var combined = Aggregate([Entry(participating, tracks), Entry(other, browse)]);
            Check(combined.SearchTracks && !combined.SearchAlbums && !combined.Suggest, "D01 only participating search scopes");
            var empty = new DiscoverSourceOption(0, "Offline excluded", none, null);
            var all = new DiscoverSourceOption(0, "Offline all", combined, null);
            Model.SourceOptions.Add(only);
            Model.SourceOptions.Add(empty);
            Model.SourceOptions.Add(all);
            SelectOffline(empty);
            var tabs = (SelectorBar)Page.FindName("ScopeTabs");
            Check(Model.NeedsSearchSource && Model.SelectedScope is null && Model.ScopeOptions.Count == 0 && tabs.Items.Count == 0,
                "D01 no participating search source");
            SelectOffline(all);
            Check(!Model.NeedsSearchSource && !Model.HasMultipleScopes && Model.SelectedScope?.Kind == "track",
                "D01 single aggregate scope");
            SelectOffline(only);
            Check(Model.SelectedScope?.Kind == "album" && !Model.HasMultipleScopes && tabs.SelectedItem?.Tag is "album",
                "D01 excluded source is individually selectable");
            SelectOffline(initialSource);
            await Task.Yield();
            Check(tabs.Items.Count == Model.ScopeOptions.Count && tabs.SelectedItem?.Tag as string == Model.SelectedScope?.Kind,
                "D01 scope bar selection restored");
            while (Model.SourceOptions.Count > initialCount) Model.SourceOptions.RemoveAt(Model.SourceOptions.Count - 1);
            SelectOffline(Model.SourceOptions.Single(s => s.SourceId == -1));
            tabs.SelectedItem = tabs.Items.Single(tab => tab.Tag is "track");
            Check(Model.SelectedScope?.Kind == "track" && tabs.SelectedItem.Tag is "track",
                "D01 actual aggregate track tab selection reaches the view model");
            Model.SearchQuery = "雨";
            await CheckLoadedGroupAsync(source, SourceB);
        }
        finally
        {
            if (Model.IsInDetailMode) Model.CloseDetail();
            Model.SearchGroups.Clear();
            Set(Model, nameof(Model.IsInSearchMode), false);
            Model.SearchQuery = string.Empty;
            Model.SelectedScope = initialScope;
            SelectOffline(initialSource);
            while (Model.SourceOptions.Count > initialCount) Model.SourceOptions.RemoveAt(Model.SourceOptions.Count - 1);
        }
    }

    private async Task CheckLoadedGroupAsync(WebDavSource source, WebDavSource other)
    {
        var song = new OnDemandItem("same", "track", "雨落山谷", "林野录音室 · 初夏", "", true,
            Artist: "林野录音室", Album: "初夏", DurationMs: 123000);
        var station = new OnDemandItem("same", "radio", "听雨电台", "林间溪流", "", true, IsLiveStream: true);
        var artist = new OnDemandItem("artist", "artist", "听雨工作室", "艺术家", "", false);
        var rows = (List<DiscoverItemViewModel>)Invoke(Model, "MapItems", source,
            new OnDemandItem[] { song, station, artist, song })!;
        var separate = (List<DiscoverItemViewModel>)Invoke(Model, "MapItems", other, new[] { song })!;
        var first = new DiscoverSearchGroupViewModel(source, rows, null, null, false, Model.ViewAllFromSourceCommand)
            { ShowSourceName = true };
        Model.SearchGroups.Add(first);
        Model.SearchGroups.Add(new(other, separate, null, null, false, Model.ViewAllFromSourceCommand)
            { ShowSourceName = true });
        Set(Model, nameof(Model.IsInSearchMode), true);
        await Task.Yield();

        var queue = BuildSelection(first.Items, rows[3], out int clicked);
        Check(clicked == 1 && queue.Count == 2 && ReferenceEquals(queue[0], rows[0].PreviewMusic)
            && ReferenceEquals(queue[1], rows[3].PreviewMusic), "M09 group queue retains both occurrences only");
        var live = BuildSelection(first.Items, rows[1], out int stationIndex);
        Check(stationIndex == 0 && live.Count == 1 && ReferenceEquals(live[0], rows[1].PreviewMusic), "M09 radio queue is isolated");

        Invoke(Model, "NotifyContentState");
        Root.UpdateLayout();
        await Task.Delay(180);
        await CheckActionsAsync(rows, separate[0].PreviewMusic);
        // 精确触发绑定到 DetailBack 的生产命令，同时观察主请求和翻页的取消边界。
        Set(Model, nameof(Model.IsInDetailMode), true);
        Model.DetailTracks.Add(rows[0]);
        using var loading = (CancellationTokenSource)Invoke(Model, "ReplaceOperationCts")!;
        using var more = (CancellationTokenSource)Invoke(Model, "ReplaceLoadMoreCts")!;
        Set(Model, nameof(Model.IsLoading), true);
        Set(Model, nameof(Model.IsLoadingMore), true);
        var back = (Button)Page.FindName("DetailBack");
        Check(ReferenceEquals(back.Command, Model.CloseDetailCommand), "D01 detail back binding");
        back.Command.Execute(null);
        await Task.Yield();
        Check(loading.IsCancellationRequested && more.IsCancellationRequested && !Model.IsLoading && !Model.IsLoadingMore,
            "D01 detail back cancels page and pagination");
        Check(!Model.IsInDetailMode && Model.DetailTracks.Count == 0 && Model.IsInSearchMode
            && Model.SearchGroups.Count == 2 && ReferenceEquals(Model.SearchGroups[0], first),
            "D01 detail back preserves grouped search");
    }

    // Use the released selection path without issuing an audio-device command in this UI process.
    private List<Music> BuildSelection(IReadOnlyList<DiscoverItemViewModel> rows,
        DiscoverItemViewModel clicked, out int index)
    {
        var actions = typeof(DiscoverViewModel).GetField("_actions", InstanceMembers)!.GetValue(Model)!;
        var select = actions.GetType().GetMethod("BuildSelection", BindingFlags.Static | BindingFlags.NonPublic)!;
        object?[] arguments = [rows, clicked, -1];
        var tracks = (List<Music>)select.Invoke(null, arguments)!;
        index = (int)arguments[2]!;
        return tracks;
    }

    private static OnlineSourceEntry Entry(WebDavSource source, OnDemandCapabilities caps) =>
        new(source, new("fixture.discovery", false, MusicSourceProviderStatus.Ready, "1.0", "", "",
            SourceCatalogMode.OnDemand, new Dictionary<string, string>(), new Dictionary<string, string>(),
            new(false, false, [], false, []), new(OnDemand: caps), []));

    private static OnDemandCapabilities Aggregate(List<OnlineSourceEntry> entries) =>
        (OnDemandCapabilities)typeof(DiscoverViewModel).GetMethod("CombineCapabilities",
            BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [entries])!;
}
