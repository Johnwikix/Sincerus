using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using System;
using System.Collections.ObjectModel;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel.Pages
{
    public sealed record GlobalSearchSuggestionItem(
        string DisplayText,
        string QueryText,
        bool IsOnlineAction,
        string Glyph)
    {
        public static GlobalSearchSuggestionItem OnlineAction(string query) =>
            new(string.Format(ToolUtils.GetString("SearchOnlineActionFormat"), query), query, true, "\uE774");

        public override string ToString() => QueryText;
    }

    public partial class MainViewModel : ObservableObject, IDisposable
    {
        private readonly OnlineDiscoveryService _onlineDiscovery;
        private DispatcherQueue? _dispatcher;
        private bool _disposed;

        public AppViewModel AppViewModel { get; }
        public WinUIMusicPlayer.State.AppState State => AppViewModel.State;
        public BassPlayerCommandService PlayerCommandService { get; }
        public MusicBrowseViewModel MusicBrowseVM { get; }
        public DesktopLyricsViewModel DesktopLyrics { get; }

        public bool HasEnabledOnDemandSources
        {
            get;
            private set => SetProperty(ref field, value);
        }

        public ObservableCollection<GlobalSearchSuggestionItem> GlobalSearchSuggestions { get; } = [];

        public event Action<bool>? OnlineSourcesVisibilityChanged;

        // queueVersion 是绑定依赖：集合通知之后，队列提交完整条目顺序时再次更新可用态。
        public bool CanLocateCurrentTrack(Music? current, int itemCount, long queueVersion)
        {
            int index = AppViewModel.GetSelectedPlaybackIndex();
            return current is not null && index >= 0 && index < itemCount;
        }

        // 队列中的同一首歌可以出现多次，必须沿用条目游标，而不是按歌曲 Id 找第一项。
        public int LocateCurrentTrack() => AppViewModel.GetSelectedPlaybackIndex();

        public MainViewModel(
            AppViewModel appViewModel,
            BassPlayerCommandService playerCommandService,
            MusicBrowseViewModel musicBrowseVM,
            DesktopLyricsViewModel desktopLyrics,
            OnlineDiscoveryService onlineDiscovery)
        {
            AppViewModel = appViewModel;
            PlayerCommandService = playerCommandService;
            MusicBrowseVM = musicBrowseVM;
            DesktopLyrics = desktopLyrics;
            _onlineDiscovery = onlineDiscovery;
            HasEnabledOnDemandSources = onlineDiscovery.HasEnabledOnDemandSources;
            _onlineDiscovery.SourcesAvailabilityChanged += OnOnlineSourcesChanged;
        }

        public void AttachDispatcher(DispatcherQueue dispatcher)
        {
            if (_disposed) return;
            _dispatcher = dispatcher;
            SyncOnlineSourcesFlag();
        }

        public void UpdateGlobalSearchSuggestions(string? rawQuery)
        {
            GlobalSearchSuggestions.Clear();
            string query = (rawQuery ?? string.Empty).Trim();
            if (query.Length == 0 || !HasEnabledOnDemandSources) return;

            GlobalSearchSuggestions.Add(GlobalSearchSuggestionItem.OnlineAction(query));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _onlineDiscovery.SourcesAvailabilityChanged -= OnOnlineSourcesChanged;
            OnlineSourcesVisibilityChanged = null;
        }

        private void OnOnlineSourcesChanged()
        {
            if (_disposed || _dispatcher is null) return;
            _dispatcher.TryEnqueue(SyncOnlineSourcesFlag);
        }

        private void SyncOnlineSourcesFlag()
        {
            if (_disposed) return;
            bool next = _onlineDiscovery.HasEnabledOnDemandSources;
            if (HasEnabledOnDemandSources == next) return;
            HasEnabledOnDemandSources = next;
            if (!next) GlobalSearchSuggestions.Clear();
            OnlineSourcesVisibilityChanged?.Invoke(next);
        }
    }
}
