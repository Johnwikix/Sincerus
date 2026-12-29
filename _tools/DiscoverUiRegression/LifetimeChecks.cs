using System.ComponentModel;
using System.Reflection;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    private async Task CheckLifetimeAsync(DiscoverSourceOption option)
    {
        var second = Model.SourceOptions.Single(s => s.SourceId == SourceB.Id);
        await ShotAsync("sources", 1060, false);
        var retired = new List<WeakReference>();
        var retiredRows = new List<WeakReference>();
        int opened = 0;
        int closed = 0;
        int initial = ModelSubscribers();
        await DrainAsync();
        Snapshot("steady");
        for (int i = 1; i <= 50; i++)
        {
            var selected = i % 2 != 0 ? second : option;
            var combo = (ComboBox)Page.FindName("DiscoverSourceBox");
            combo.DropDownOpened += OnOpen;
            combo.DropDownClosed += OnClose;
            try
            {
                combo.IsDropDownOpen = true;
                await WaitUntilAsync(() => opened == i, $"open {i}");
                SelectOffline(selected);
                combo.IsDropDownOpen = false;
                await WaitUntilAsync(() => closed == i, $"close {i}");
            }
            finally
            {
                combo.DropDownOpened -= OnOpen;
                combo.DropDownClosed -= OnClose;
            }

            retiredRows.Add(await VisitDetailAsync(selected));
            if (i == 1) await ShotAsync("detail", 1060, true);
            if (!Model.TryGoBack()) throw new InvalidOperationException("Detail back rejected.");
            if (Model.IsInDetailMode || Model.DetailTracks.Count != 0)
                throw new InvalidOperationException("Detail was not cleared.");
            Root.UpdateLayout();
            await Task.Delay(70);
            if (i % 10 != 0) continue;

            await DrainAsync();
            int active = ModelSubscribers();
            Log($"LIFETIME returns={i} menu={opened}/{closed} subscribers={active} oldRows={retiredRows.Count(r => r.IsAlive)}");
            Snapshot($"detail-{i}");
            Check(active == initial, $"detail {i} view model PropertyChanged subscriber count");
        }
        Check(opened == 50 && closed == 50, "source dropdown opened and closed 50 times");
        Check(Model.SelectedSource == option, "alternating offline sources return to initial source");
        // Retain the original detail collection while exercising real BrowseHost eviction. A stale
        // native CollectionChanged handler can throw on the first append after the old page is gone.
        int baseline = DetailSubscribers();
        for (int i = 1; i <= 50; i++)
        {
            retired.Add(ReplacePage());
            await Task.Delay(90);
            retiredRows.Add(await VisitDetailAsync(option));
            if (!Model.TryGoBack()) throw new InvalidOperationException("Detail back rejected.");
            Root.UpdateLayout();
            if (i % 10 != 0) continue;
            await DrainAsync();
            int active = ModelSubscribers();
            Log($"LIFETIME pageChanges={i} subscribers={active} oldPages={retired.Count(r => r.IsAlive)} " +
                $"oldRows={retiredRows.Count(r => r.IsAlive)} detailSubscriptions={DetailSubscribers()}");
            Snapshot($"rebuild-{i}");
            Check(active == initial, $"rebuild {i} view model PropertyChanged subscriber count");
        }
        Check(DetailSubscribers() <= baseline, $"R01 50 detail reopens without stale subscriptions ({baseline} -> {DetailSubscribers()})");
        Invoke(_host, "Shutdown");
        if (_navigationFailure is not null) throw new InvalidOperationException("BrowseHost shutdown", _navigationFailure);
        Model.Stop();
        await DrainAsync();
        Snapshot("released");
        Log($"LIFETIME after shutdown detailSubscriptions={DetailSubscribers()}");
        Check(DetailSubscribers() == 0 && Subscribers() == 0, "R01 no detail or music action subscriptions after shutdown");
        Check(ModelSubscribers() == 0, "released view has no view model PropertyChanged subscribers");

        void OnOpen(object? sender, object args) => opened++;
        void OnClose(object? sender, object args) => closed++;
    }

    private async Task<WeakReference> VisitDetailAsync(DiscoverSourceOption option)
    {
        var rows = (List<DiscoverItemViewModel>)Invoke(Model, "MapItems", option.Source!,
            Enumerable.Range(1, 6).Select(Track).ToArray())!;
        Set(Model, nameof(Model.DetailTitle), "初夏的声音");
        Set(Model, nameof(Model.DetailSubtitle), "林野录音室");
        Set(Model, nameof(Model.DetailSourceName), option.DisplayName);
        Set(Model, nameof(Model.DetailCoverMusic), rows[0].PreviewMusic);
        Set(Model, nameof(Model.IsInDetailMode), true);
        Root.UpdateLayout();
        await Task.Delay(40);
        foreach (var row in rows) Model.DetailTracks.Add(row);
        Invoke(Model, "NotifyDetailCommands");
        Root.UpdateLayout();
        return new WeakReference(rows[0]);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string operation)
    {
        for (int i = 0; i < 100; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Dropdown did not {operation}.");
    }

    private BrowseHost _host = null!;
    private Exception? _navigationFailure;

    private void StartBrowseHost()
    {
        _host = new BrowseHost();
        Set(_host, "CreatePage", (Func<Type, Page>)(type =>
        {
            if (type == typeof(Page)) return new Page();
            if (type != typeof(DiscoverPage)) throw new NotSupportedException(type.Name);
            return new DiscoverPage();
        }));
        Set(_host, "ReportError", (Action<Exception>)(error => _navigationFailure = error));
        if (Scenario == "matrix-active")
        {
            _matrixPane = new NavigationView
            {
                PaneDisplayMode = NavigationViewPaneDisplayMode.Left,
                IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
                IsSettingsVisible = false,
                OpenPaneLength = 248,
                Content = _host
            };
            Root.Children.Add(_matrixPane);
        }
        else Root.Children.Add(_host);
        Navigate(typeof(DiscoverPage));
        Page = (DiscoverPage)_host.Content;
    }

    private void Navigate(Type type)
    {
        if (Invoke(_host, "Navigate", type) is not true || _navigationFailure is not null)
            throw new InvalidOperationException($"Navigation failed: {type.Name}", _navigationFailure);
    }

    private WeakReference ReplacePage()
    {
        var retired = new WeakReference(Page);
        Navigate(typeof(Page));
        Root.UpdateLayout();
        Navigate(typeof(DiscoverPage));
        if (ReferenceEquals(_host.Content, Page) || Page.Content is not null)
            throw new InvalidOperationException("BrowseHost did not evict the old discovery page.");
        Page = (DiscoverPage)_host.Content;
        Invoke(Page, "UpdateScopeTabs");
        Root.UpdateLayout();
        return retired;
    }

    private int DetailSubscribers()
    {
        var field = Model.DetailTracks.GetType().GetField("CollectionChanged", InstanceMembers)!;
        return ((Delegate?)field.GetValue(Model.DetailTracks))?.GetInvocationList().Length ?? 0;
    }

    private int ModelSubscribers()
    {
        var field = typeof(DiscoverViewModel).BaseType!.GetField(nameof(INotifyPropertyChanged.PropertyChanged),
            BindingFlags.NonPublic | BindingFlags.Instance) ?? throw new MissingFieldException("PropertyChanged");
        return ((Delegate?)field.GetValue(Model))?.GetInvocationList().Length ?? 0;
    }

    private static async Task DrainAsync()
    {
        // Leave the dispatcher free for WinRT cleanup. No forced collections in timed samples.
        await Task.Delay(260);
        await Task.Run(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        });
        await Task.Delay(120);
    }
}
