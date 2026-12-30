using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace WinUIMusicPlayer.Behaviors;

/// <summary>每个封面网格复用一组交互动效。入场仅处理首次布局的可见模板，不接管容器的按下、拖动或选择动画。</summary>
internal sealed class CoverGridMotion
{
    private const int MaxEntranceCards = 30;
    private static readonly UISettings Settings = new();
    private List<Grid>? _entering;
    private CompositionScopedBatch? _entrance;
    // 只跟踪实际交互过且尚未回收的模板。各自反向过渡，不强制结束相邻卡片的回落。
    private readonly Dictionary<FrameworkElement, Layers> _cards = new();
    private Vector3KeyFrameAnimation? _grow;
    private Vector3KeyFrameAnimation? _settle;
    private ScalarTransition? _show;
    private ScalarTransition? _hide;

    internal bool TryEnter(GridView grid)
    {
        if (!Settings.AnimationsEnabled || IsHidden(grid)) return true;
        if (grid.Items.Count == 0) return false;
        if (grid.ItemsPanelRoot is not ItemsWrapGrid panel || panel.FirstVisibleIndex < 0 ||
            panel.LastVisibleIndex < panel.FirstVisibleIndex) return false;

        int first = panel.FirstVisibleIndex;
        int last = Math.Min(first + MaxEntranceCards - 1, panel.LastVisibleIndex);
        if (grid.ContainerFromIndex(first) is not GridViewItem { ContentTemplateRoot: Grid firstCard }) return false;

        var compositor = ElementCompositionPreview.GetElementVisual(firstCard).Compositor;
        using var ease = compositor.CreateCubicBezierEasingFunction(new(.15f, .85f), new(.25f, 1));
        using var scale = compositor.CreateVector3KeyFrameAnimation();
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        scale.DelayBehavior = fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        scale.Duration = TimeSpan.FromMilliseconds(235);
        fade.Duration = TimeSpan.FromMilliseconds(160);
        scale.InsertKeyFrame(0, new(.925f, .925f, 1));
        scale.InsertKeyFrame(1, Vector3.One, ease);
        fade.InsertKeyFrame(0, .12f);
        fade.InsertKeyFrame(1, 1, ease);

        _entering ??= new(MaxEntranceCards);
        _entrance = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _entrance.Completed += OnEntranceCompleted;
        for (int index = first; index <= last; index++)
        {
            if (grid.ContainerFromIndex(index) is not GridViewItem { ContentTemplateRoot: Grid card }) continue;

            // 前排依次落位，后排的等待时间封顶，避免大视口中出现长队。
            scale.DelayTime = fade.DelayTime = TimeSpan.FromMilliseconds(Math.Min(110, (index - first) * 11));
            var visual = ElementCompositionPreview.GetElementVisual(card);
            visual.CenterPoint = new((float)card.ActualWidth * .5f, (float)card.ActualHeight, 0);
            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", fade);
            _entering.Add(card);
        }
        _entrance.End();
        return true;
    }

    private static bool IsHidden(GridView grid)
    {
        // 详情页切换隐藏的是外层 SemanticZoom 或 Grid，恢复滚动位置时才会直接隐藏列表。
        for (UIElement? current = grid; current is not null and not Page;
            current = VisualTreeHelper.GetParent(current) as UIElement)
        {
            if (current.Opacity == 0 || !current.IsHitTestVisible) return true;
        }
        return false;
    }

    internal void FinishEntrance(Grid card)
    {
        if (_entrance is null || !_entering!.Remove(card)) return;
        var visual = ElementCompositionPreview.GetElementVisual(card);
        visual.StopAnimation("Scale");
        visual.StopAnimation("Opacity");
        visual.Scale = Vector3.One;
        visual.Opacity = 1;
    }

    private void OnEntranceCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (ReferenceEquals(sender, _entrance)) EndEntrance();
    }

    private void EndEntrance()
    {
        if (_entrance is null) return;
        _entrance.Completed -= OnEntranceCompleted;
        _entrance.Dispose();
        _entrance = null;
        _entering!.Clear();
    }

    internal void SetActions(FrameworkElement card, Grid overlay, Grid? badge, bool show, bool animate = true) =>
        SetHover(card, show, animate, overlay, badge);

    internal void SetHover(FrameworkElement card, bool show, bool animate = true, Grid? overlay = null, Grid? badge = null)
    {
        bool canAnimate = animate && card.IsLoaded && Settings.AnimationsEnabled;
        if (!_cards.TryGetValue(card, out var layers))
        {
            if (overlay is null && (!show || !canAnimate)) return;
            layers = new(ElementCompositionPreview.GetElementVisual(card), overlay, badge);
            _cards.Add(card, layers);
        }

        if (!canAnimate)
        {
            layers.Reset(show);
            if (!show || overlay is null) _cards.Remove(card);
            return;
        }

        if (_grow is null) CreateAnimations(layers.Content.Compositor);
        // 略低于中心的支点让封面自然抬起。158 DIP 的封面放大后仍在 170 DIP 的固定命中区内。
        layers.Content.CenterPoint = new((float)card.ActualWidth * .5f, (float)card.ActualHeight * .56f, 0);
        layers.Content.StartAnimation("Scale", show ? _grow : _settle);
        // XAML 会跳过透明度为零的子树，首次 x:Load 时应直接驱动控件的 Opacity。
        layers.SetVisibility(show, show ? _show : _hide);
    }

    internal void ResetCard(FrameworkElement card)
    {
        if (_cards.Remove(card, out var layers)) layers.Reset(false);
    }

    private readonly record struct Layers(Visual Content, Grid? Actions, Grid? Badge)
    {
        internal void Reset(bool show)
        {
            Content.StopAnimation("Scale");
            Content.Scale = Vector3.One;
            SetVisibility(show, null);
        }

        internal void SetVisibility(bool show, ScalarTransition? transition)
        {
            if (Actions is null) return;
            Actions.OpacityTransition = transition;
            Actions.Opacity = show ? 1 : 0;
            if (Badge is null) return;
            Badge.OpacityTransition = transition;
            Badge.Opacity = show ? 0 : 1;
        }
    }

    private void CreateAnimations(Compositor compositor)
    {
        using var enter = compositor.CreateCubicBezierEasingFunction(new(.22f, .68f), new(.22f, 1));
        using var exit = compositor.CreateCubicBezierEasingFunction(new(.28f, .12f), new(.25f, 1));
        // 省略起始帧，快速重入时从合成器当前值反向接续。
        _grow = compositor.CreateVector3KeyFrameAnimation();
        _grow.Duration = TimeSpan.FromMilliseconds(270);
        _grow.InsertKeyFrame(1, new(1.042f, 1.042f, 1), enter);
        _settle = compositor.CreateVector3KeyFrameAnimation();
        _settle.Duration = TimeSpan.FromMilliseconds(195);
        _settle.InsertKeyFrame(1, Vector3.One, exit);
        _show = new() { Duration = TimeSpan.FromMilliseconds(150) };
        _hide = new() { Duration = TimeSpan.FromMilliseconds(115) };
    }

    internal void Unload()
    {
        while (_entering is { Count: > 0 }) FinishEntrance(_entering[^1]);
        EndEntrance();
        foreach (var layers in _cards.Values) layers.Reset(false);
        _cards.Clear();
        _grow?.Dispose();
        _grow = null;
        _settle?.Dispose();
        _settle = null;
        _show = null;
        _hide = null;
    }
}
