using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;

namespace WinUIMusicPlayer.ViewModel
{
    public partial class PlayListViewModel : ObservableObject
    {
        public AppViewModel AppViewModel { get; }
        public WinUIMusicPlayer.State.AppState State => AppViewModel.State;
        private MusicDatabaseService MusicDatabaseService { get; }
        private readonly ApplicationTasks _tasks;
        private readonly ILogger<PlayListViewModel> _logger;
        private readonly SemaphoreSlim _playlistOperationGate = new(1, 1);
        private PlaylistOverviewProjection? _overview;

        public PlayListViewModel(AppViewModel appViewModel, MusicDatabaseService musicDatabaseService,
            ApplicationTasks tasks, ILogger<PlayListViewModel> logger)
        {
            AppViewModel = appViewModel;
            MusicDatabaseService = musicDatabaseService;
            _tasks = tasks;
            _logger = logger;
        }

        public BulkObservableCollection<PlayList>? DisplayedPlayLists => _overview?.Items;
        public bool HasPlayLists => AppViewModel.AllPlayList.Count > 0;
        public bool IsListView => State.Preferences.PlaylistViewMode == "List";
        public int PlaylistSortIndex => State.Preferences.PlaylistSortMode switch
        {
            "Added" => 0, "NameAsc" => 1, "NameDesc" => 2, _ => 3
        };
        public bool IsCustomSort => PlaylistSortIndex == 3;

        public bool IsInDetailMode
        {
            get;
            set
            {
                if (!SetProperty(ref field, value)) return;
                if (value)
                {
                    CancelPlayListReorder(_dragToken);
                    IsEditMode = false;
                }
                NotifyActions();
            }
        }

        public bool IsEditMode
        {
            get;
            private set
            {
                if (!SetProperty(ref field, value)) return;
                if (!value) ClearSelectedPlayLists();
                else if (IsCustomSort && _overview is not null && !ReferenceEquals(_overview.Items, AppViewModel.AllPlayList))
                {
                    _overview.SetSort(State.Preferences.PlaylistSortMode, editing: true);
                    OnPropertyChanged(nameof(DisplayedPlayLists));
                }
                OnPropertyChanged(nameof(EditModeText));
                NotifyActions();
            }
        }

        public string EditModeText => ToolUtils.GetString(IsEditMode ? "PlayListEditDone" : "PlayListEdit");
        public BulkObservableCollection<PlayList> SelectedPlayLists { get; } = [];
        public int SelectedPlayListsCount => SelectedPlayLists.Count;
        public bool HasSelectedPlayLists => SelectedPlayLists.Count > 0;

        private bool CanUseOverview => _overview is not null && !IsInDetailMode && AppViewModel.IsInitialized;
        private bool IsIdle => !IsPlaylistOperationInProgress && !IsReorderingPlayLists;
        public bool CanAddPlayList => CanUseOverview && IsIdle;
        public bool CanChangePlaylistMode => CanUseOverview && IsIdle && !IsEditMode;
        public bool CanToggleEditMode => CanUseOverview && IsIdle && HasPlayLists;
        public bool CanSelectAllPlayLists => IsEditMode && CanToggleEditMode;
        public bool CanSwitchToCustomSort => CanSelectAllPlayLists && !IsCustomSort;
        public bool CanDeleteSelectedPlayLists => CanSelectAllPlayLists && HasSelectedPlayLists;

        public bool IsPlaylistOperationInProgress
        {
            get;
            private set
            {
                if (SetProperty(ref field, value)) NotifyActions();
            }
        }

        private void NotifyActions()
        {
            OnPropertyChanged(nameof(CanAddPlayList));
            OnPropertyChanged(nameof(CanChangePlaylistMode));
            OnPropertyChanged(nameof(CanToggleEditMode));
            OnPropertyChanged(nameof(CanSelectAllPlayLists));
            OnPropertyChanged(nameof(CanSwitchToCustomSort));
            OnPropertyChanged(nameof(CanReorderPlayLists));
            NotifySelectionActions();
        }

        private void NotifySelectionActions()
        {
            OnPropertyChanged(nameof(CanDeleteSelectedPlayLists));
            OnPropertyChanged(nameof(CanMovePlayListUp));
            OnPropertyChanged(nameof(CanMovePlayListDown));
        }

        public void ReceiveNavigation()
        {
            AppData.CurrentPage = typeof(PlayListPage);
            if (_overview is null)
            {
                _overview = new(AppViewModel.AllPlayList, State.Preferences.PlaylistSortMode, OnOverviewRefreshed);
                AppViewModel.PropertyChanged += OnAppVmPropertyChanged;
                State.Preferences.PropertyChanged += OnPreferenceChanged;
                State.Lifecycle.Changed += OnLifecycleChanged;
                OnPropertyChanged(nameof(DisplayedPlayLists));
                OnPropertyChanged(nameof(HasPlayLists));
            }
            IsInDetailMode = AppViewModel.CurrentPlayList is not null;
            AppViewModel.IsBackBtnEnable = IsInDetailMode;
            NotifyActions();
        }

        public void LeavePage()
        {
            if (_overview is null) return;
            AppViewModel.PropertyChanged -= OnAppVmPropertyChanged;
            State.Preferences.PropertyChanged -= OnPreferenceChanged;
            State.Lifecycle.Changed -= OnLifecycleChanged;
            _overview.Dispose();
            _overview = null;
            CancelPlayListReorder(_dragToken);
            IsEditMode = false;
            OnPropertyChanged(nameof(DisplayedPlayLists));
        }

        private void OnLifecycleChanged(object? sender, EventArgs args)
        {
            if (AppViewModel.IsInitialized) NotifyActions();
        }

        private void OnAppVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(AppViewModel.CurrentPlayList)) return;
            IsInDetailMode = AppViewModel.CurrentPlayList is not null;
            AppViewModel.PageType = IsInDetailMode ? "playlist" : "playlistBrowse";
            AppViewModel.IsBackBtnEnable = IsInDetailMode;
        }

        public void SetListView(bool list)
        {
            if (CanChangePlaylistMode) State.Preferences.PlaylistViewMode = list ? "List" : "Grid";
        }

        public void SetPlaylistSortIndex(int index)
        {
            if (!CanChangePlaylistMode && !(index == 3 && CanSwitchToCustomSort)) return;
            if (index is < 0 or > 3 || index == PlaylistSortIndex) return;
            State.Preferences.PlaylistSortMode = index switch
            {
                0 => "Added", 1 => "NameAsc", 2 => "NameDesc", _ => "Custom"
            };
        }

        private void OnPreferenceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(State.Preferences.PlaylistViewMode))
                OnPropertyChanged(nameof(IsListView));
            else if (e.PropertyName == nameof(State.Preferences.PlaylistSortMode) && _overview is not null)
            {
                _overview.SetSort(State.Preferences.PlaylistSortMode, IsEditMode);
                ReconcileSelection();
                OnPropertyChanged(nameof(DisplayedPlayLists));
                OnPropertyChanged(nameof(PlaylistSortIndex));
                OnPropertyChanged(nameof(IsCustomSort));
                NotifyActions();
            }
        }

        private void OnOverviewRefreshed()
        {
            if (IsReorderingPlayLists) return;
            OnPropertyChanged(nameof(HasPlayLists));
            if (!HasPlayLists) IsEditMode = false;
            ReconcileSelection();
            NotifyActions();
        }

        public void SetEditMode(bool enabled)
        {
            if (CanToggleEditMode) IsEditMode = enabled;
        }

        public void SetSelectedPlayLists(IEnumerable<PlayList> playlists)
        {
            if (!IsEditMode || IsReorderingPlayLists || _overview is null) return;
            if (ReferenceEquals(playlists, _overview.Items))
            {
                UpdateSelection(_overview.Items.AsSpan());
                return;
            }
            if (_overview.IsUpdating && HasSelectedPlayLists) return;
            var seen = new HashSet<int>();
            var selected = new List<PlayList>();
            foreach (var playlist in playlists)
                if (playlist is not null && seen.Add(playlist.Id)) selected.Add(playlist);
            UpdateSelection(CollectionsMarshal.AsSpan(selected));
        }

        private void ReconcileSelection()
        {
            if (!IsEditMode || DisplayedPlayLists is not { } items) return;
            if (HasSelectedPlayLists)
            {
                var ids = SelectedPlayLists.Select(p => p.Id).ToHashSet();
                var selected = new List<PlayList>(ids.Count);
                foreach (var playlist in items.AsSpan())
                    if (ids.Remove(playlist.Id)) selected.Add(playlist);
                UpdateSelection(CollectionsMarshal.AsSpan(selected));
            }
            // 拖放期间控件可能自行选中一项，空选择也需要恢复。
            OnPropertyChanged(nameof(SelectedPlayLists));
        }

        public void ClearSelectedPlayLists() => UpdateSelection([]);

        private void UpdateSelection(ReadOnlySpan<PlayList> selection)
        {
            if (SelectedPlayLists.AsSpan().SequenceEqual(selection)) return;
            SelectedPlayLists.FillFrom(selection);
            OnPropertyChanged(nameof(SelectedPlayListsCount));
            OnPropertyChanged(nameof(HasSelectedPlayLists));
            NotifySelectionActions();
        }

        public Task RemovePlayList(PlayList playList) =>
            playList is not null && CanChangePlaylistMode
                ? _tasks.RunCommittedAsync(() => RemoveByIdAsync([playList.Id])) : Task.CompletedTask;

        public Task DeleteSelectedPlayListsAsync(int[] confirmedIds) =>
            CanDeleteSelectedPlayLists && confirmedIds.Length > 0
                ? _tasks.RunCommittedAsync(() => RemoveByIdAsync(confirmedIds)) : Task.CompletedTask;

        private async Task RemoveByIdAsync(int[] confirmedIds)
        {
            var ids = confirmedIds.ToHashSet();
            IsPlaylistOperationInProgress = true;
            await _playlistOperationGate.WaitAsync();
            try
            {
                await MusicDatabaseService.RemovePlayLists(ids);
                if (!AppViewModel.CanPublishState) return;
                if (AppViewModel.CurrentPlayList is { } current && ids.Contains(current.Id))
                {
                    AppViewModel.CurrentPlayList = null;
                    AppViewModel.CurrentPlayListId = 0;
                }
                var playlists = AppViewModel.AllPlayList;
                var removed = playlists.Where(item => ids.Contains(item.Id)).ToArray();
                if (removed.Length > 0) playlists.RemoveRange(removed);
                if (!HasPlayLists) IsEditMode = false;
            }
            finally
            {
                _playlistOperationGate.Release();
                IsPlaylistOperationInProgress = false;
            }
        }

        public void EnterPlayList(PlayList playList)
        {
            if (playList is null || !CanChangePlaylistMode) return;
            AppViewModel.CurrentPlayList = playList;
            AppViewModel.CurrentPlayListId = playList.Id;
        }

        public Task InsertPlayList(PlayList newPlaylist) => RunPlaylistFileOperationAsync(async _ =>
        {
            await MusicDatabaseService.InsertPlayList(newPlaylist);
            if (AppViewModel.CanPublishState && !AppViewModel.AllPlayList.Any(item => item.Id == newPlaylist.Id))
                AppViewModel.AllPlayList.Add(newPlaylist);
        }, "Error");

        public async Task PlayPlayList(PlayList playList)
        {
            if (!AppViewModel.CanStartPlayback || !CanChangePlaylistMode) return;
            if (playList is null || !PlaylistPresentation.HasPlayableTrack(playList.CoverMusic)) return;
            var items = MusicDatabaseService.GetMusicByPlayListIdFromMem(playList.Id, AppViewModel.SearchText, State.Browse.SourceFilterId);
            var first = items.FirstOrDefault(static item => !item.IsUnavailable);
            if (first is null)
            {
                PublishPlaylistNotice(playList.Name, ToolUtils.GetString("PlayListNoPlayableTracks"), InfoBarSeverity.Informational);
                return;
            }
            await MusicCommands.PlayPlaylistEntryAsync(first, playlistItems: items);
        }
    }
}
