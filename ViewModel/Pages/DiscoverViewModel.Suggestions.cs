#nullable enable
using Microsoft.Extensions.Logging;
using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.ViewModel.Pages;

public sealed partial class DiscoverViewModel
{
    // 两个框仅在发现页共享在线输入语境。始终只有最近输入的框接收候选词。
    private ObservableCollection<GlobalSearchSuggestionItem>? _suggestionTarget;
    private CancellationTokenSource? _suggestionCts;
    public ObservableCollection<GlobalSearchSuggestionItem> SearchSuggestions { get; } = [];

    public void UpdateSearchSuggestions(
        string? rawQuery, ObservableCollection<GlobalSearchSuggestionItem>? globalSuggestions = null)
    {
        ClearSuggestions();
        if (globalSuggestions is { Count: > 0 }) globalSuggestions.Clear();
        string query = rawQuery?.Trim() ?? "";
        if (!_active || _stopped || query.Length == 0 || SelectedSource is not { } selection || SelectedScope is null) return;

        var target = globalSuggestions ?? SearchSuggestions;
        if (globalSuggestions is not null)
            target.Add(GlobalSearchSuggestionItem.OnlineAction(query));
        _suggestionTarget = target;
        if (!selection.Capabilities.Suggest || query.Length > 256) return;

        var cts = new CancellationTokenSource();
        _suggestionCts = cts;
        _ = LoadSuggestionsAsync(query, selection.Source?.Id, SelectedScope.Kind, target, cts);
    }

    private async Task LoadSuggestionsAsync(
        string query, int? sourceId, string kind,
        ObservableCollection<GlobalSearchSuggestionItem> target, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(250, cts.Token);
            var suggestions = await _discovery.SuggestAsync(sourceId, query, kind, cts.Token);
            // 保留 WinUI 同步上下文。旧插件即使忽略取消，也不能改写新查询或已经离开的页面。
            if (!_active || _stopped || !ReferenceEquals(_suggestionCts, cts)) return;
            foreach (string term in suggestions)
                target.Add(new GlobalSearchSuggestionItem(term, term, true, "\uE721"));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogDebug("加载搜索联想失败: {Type}", ex.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_suggestionCts, cts)) _suggestionCts = null;
            cts.Dispose();
        }
    }

    // 焦点移到下拉列表时先停止加载，保留正在点选的项目，等提交后再清空。
    public void CancelPendingSuggestions(ObservableCollection<GlobalSearchSuggestionItem> target)
    {
        if (!ReferenceEquals(_suggestionTarget, target)) return;
        var pending = _suggestionCts;
        _suggestionCts = null;
        pending?.Cancel();
    }

    private void ClearSuggestions()
    {
        if (_suggestionTarget is null) return;
        CancelPendingSuggestions(_suggestionTarget);
        _suggestionTarget.Clear();
        _suggestionTarget = null;
    }
}
