using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View
{
    /// <summary>设置页按需创建分区，返回时恢复上次选中的分区。</summary>
    public sealed partial class SettingsPage : Page, IBrowsePage
    {
        private readonly ConditionalWeakTable<FrameworkElement, SectionViewState> _sections = new();
        private int _visit;
        private bool _restoreSectionOnLoad;
        private bool _activeVisit;
        private string? _shownSection;
        private bool _isStackedHeader;

        public SettingsViewModel ViewModel { get; }

        public SettingsPage()
        {
            InitializeComponent();
            UiLayoutDiagnostics.Track(this);
            SettingsHeaderGrid.SizeChanged += OnSettingsHeaderSizeChanged;
            SectionSelector.SelectionChanged += OnSectionSelectionChanged;
            ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
            SectionSelector.SelectedItem = GetRememberedSection();
            DataContext = this;
        }

        bool IBrowsePage.ReuseOnReturn => true;

        void IBrowsePage.Enter(BrowseHost host, bool returning)
        {
            _visit++;
            _activeVisit = true;
            _restoreSectionOnLoad = true;
            _ = ViewModel.AppViewModel.RefreshOutputDevicesAsync();
        }

        void IBrowsePage.Leave()
        {
            if (SectionSelector.SelectedItem?.Tag is string tag)
                ViewModel.LastSectionTag = tag;
            _activeVisit = false;
        }

        void IBrowsePage.Release()
        {
            SectionSelector.SelectionChanged -= OnSectionSelectionChanged;
            Bindings.StopTracking();
        }

        private void OnSettingsHeaderSizeChanged(object sender, SizeChangedEventArgs e)
        {
            bool stacked = _isStackedHeader ? e.NewSize.Width < 500 : e.NewSize.Width < 480;
            if (stacked == _isStackedHeader)
                return;

            _isStackedHeader = stacked;
            if (stacked)
            {
                SettingsTitleText.Margin = new Thickness(16, 4, 16, 2);
                Grid.SetRow(SettingsNavScroll, 1);
                Grid.SetColumn(SettingsNavScroll, 0);
                Grid.SetColumnSpan(SettingsNavScroll, 2);
                SettingsNavScroll.Margin = new Thickness(12, 0, 12, 6);
            }
            else
            {
                SettingsTitleText.Margin = new Thickness(16, 4, 16, 4);
                Grid.SetRow(SettingsNavScroll, 0);
                Grid.SetColumn(SettingsNavScroll, 1);
                Grid.SetColumnSpan(SettingsNavScroll, 1);
                SettingsNavScroll.Margin = new Thickness(0, 0, 0, 6);
            }
        }

        private SelectorBarItem GetRememberedSection()
        {
            foreach (var item in SectionSelector.Items)
                if (item.Tag is string tag && tag == ViewModel.LastSectionTag)
                    return item;

            return GeneralSection;
        }

        private void OnSectionSelectorLoaded(object sender, RoutedEventArgs e)
        {
            if (!_restoreSectionOnLoad) return;

            _restoreSectionOnLoad = false;
            int visit = _visit;
            var remembered = GetRememberedSection();
            var beforeRestore = SectionSelector.SelectedItem;
            // The SelectorBar template can still reset highlights during Loaded, including after view reconstruction.
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!_activeVisit || visit != _visit || !SectionSelector.IsLoaded) return;
                var selected = SectionSelector.SelectedItem;
                if (selected is not null && selected != beforeRestore && selected != remembered) return;
                if (selected != remembered) SectionSelector.SelectedItem = remembered;
                if (!remembered.IsSelected) remembered.IsSelected = true;
                remembered.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            });
        }

        private void OnSectionSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (IsLoaded) UiLayoutDiagnostics.RecordTab(this, "SelectionChanged", _shownSection, sender.SelectedItem?.Tag as string);
        }

        private void OnSectionLoaded(object sender, RoutedEventArgs e)
        {
            var section = (FrameworkElement)sender;
            string? previous = _shownSection;
            _shownSection = SectionSelector.SelectedItem?.Tag as string;
            UiLayoutDiagnostics.RecordTab(this, "SectionLoaded", previous, _shownSection);
            if (!_sections.TryGetValue(section, out var state))
            {
                state = new SectionViewState(_visit);
                state.CaptureDefaults(section);
                _sections.Add(section, state);
            }
            else if (state.Visit != _visit)
            {
                state.Visit = _visit;
                state.RestoreDefaults();
            }
        }

        private sealed class SectionViewState(int visit)
        {
            internal int Visit = visit;
            private WeakReference<ScrollViewer>? _scroll;
            private readonly List<(WeakReference<SettingsExpander> Expander, bool Expanded)> _expanders = [];

            // Each lazily created section is inspected once. Reentry restores only its own view state.
            internal void CaptureDefaults(DependencyObject element)
            {
                if (_scroll is null && element is ScrollViewer scroll)
                    _scroll = new(scroll);
                if (element is SettingsExpander expander)
                    _expanders.Add((new(expander), expander.IsExpanded));

                int count = VisualTreeHelper.GetChildrenCount(element);
                for (int i = 0; i < count; i++)
                    CaptureDefaults(VisualTreeHelper.GetChild(element, i));
            }

            internal void RestoreDefaults()
            {
                foreach (var (reference, expanded) in _expanders)
                    if (reference.TryGetTarget(out var expander) && expander.IsExpanded != expanded)
                        expander.IsExpanded = expanded;

                if (_scroll?.TryGetTarget(out var scroll) == true &&
                    (scroll.HorizontalOffset != 0 || scroll.VerticalOffset != 0))
                    scroll.ChangeView(0, 0, null, disableAnimation: true);
            }
        }
    }
}