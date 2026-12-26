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
    private Border? _returning;
    private Vector3KeyFrameAnimation? _zoomIn;
    private Vector3KeyFrameAnimation? _zoomOut;
    private Vector3KeyFrameAnimation? _play;
    private Vector3KeyFrameAnimation? _more;
    private ScalarKeyFrameAnimation? _reveal;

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

    internal void SetActions(Border cover, Grid overlay, Border? tint, Button play, Button more, bool show, bool animate = true)
    {
        overlay.Opacity = show ? 1 : 0;
        if (tint is not null) tint.Opacity = show ? .58 : 0;

        // 只推近圆角裁剪框内部。CoverBorder 保持原尺寸，仍是详情连接动画的源和目标。
        if (cover.Child is not FrameworkElement art) return;
        if (ReferenceEquals(_returning, cover)) _returning = null;
        if (!show)
        {
            StopReveal(play, _play);
            StopReveal(more, _more);
        }
        if (!animate || !cover.IsLoaded || !Settings.AnimationsEnabled)
        {
            ResetZoom(art);
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(art);
        if (!show)
        {
            // 快速扫过时最多有一张封面缓退，上一张直接归位。
            FinishReturn();
            if (_zoomOut is null) return;
            _returning = cover;
            visual.StartAnimation("Scale", _zoomOut);
            return;
        }

        if (_zoomIn is null) CreateAnimations(visual.Compositor);
        visual.CenterPoint = new((float)art.ActualWidth * .5f, (float)art.ActualHeight * .5f, 0);
        visual.StartAnimation("Scale", _zoomIn);
        Reveal(play, _play!);
        Reveal(more, _more!);
    }

    internal void FinishReturn(Border? cover = null)
    {
        if (_returning is null || (cover is not null && !ReferenceEquals(cover, _returning))) return;
        if (_returning.Child is { } art) ResetZoom(art);
        _returning = null;
    }

    private static void ResetZoom(UIElement art)
    {
        var visual = ElementCompositionPreview.GetElementVisual(art);
        visual.StopAnimation("Scale");
        visual.Scale = Vector3.One;
    }

    private void Reveal(Button button, Vector3KeyFrameAnimation slide)
    {
        // 位移只作用在图标上，按钮的命中范围、焦点框及原生按压反馈均保持不变。
        if (button.Content is not UIElement icon) return;
        icon.StartAnimation(slide);
        ElementCompositionPreview.GetElementVisual(button).StartAnimation("Opacity", _reveal);
    }

    private static void StopReveal(Button button, Vector3KeyFrameAnimation? slide)
    {
        if (slide is null || button.Content is not UIElement icon) return;
        icon.StopAnimation(slide);
        icon.Translation = Vector3.Zero;
        var visual = ElementCompositionPreview.GetElementVisual(button);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1;
    }

    private void CreateAnimations(Compositor compositor)
    {
        using var ease = compositor.CreateCubicBezierEasingFunction(new(.2f, .8f), new(.25f, 1));
        // 不设置缩放的起始帧，反向时从当前合成值平滑接续。
        _zoomIn = compositor.CreateVector3KeyFrameAnimation();
        _zoomIn.Duration = TimeSpan.FromMilliseconds(280);
        _zoomIn.InsertKeyFrame(1, new(1.075f, 1.075f, 1), ease);
        _zoomOut = compositor.CreateVector3KeyFrameAnimation();
        _zoomOut.Duration = TimeSpan.FromMilliseconds(165);
        _zoomOut.InsertKeyFrame(1, Vector3.One, ease);
        _reveal = compositor.CreateScalarKeyFrameAnimation();
        _reveal.Duration = TimeSpan.FromMilliseconds(125);
        _reveal.InsertKeyFrame(0, .32f);
        _reveal.InsertKeyFrame(1, 1, ease);
        _play = Slide(6, 180);
        _more = Slide(-6, 215);

        Vector3KeyFrameAnimation Slide(float dx, int milliseconds)
        {
            var animation = compositor.CreateVector3KeyFrameAnimation();
            animation.Target = "Translation";
            animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
            animation.InsertKeyFrame(0, new(dx, 4, 0));
            animation.InsertKeyFrame(1, Vector3.Zero, ease);
            return animation;
        }
    }

    internal void Unload()
    {
        while (_entering is { Count: > 0 }) FinishEntrance(_entering[^1]);
        EndEntrance();
        FinishReturn();
        _zoomIn?.Dispose();
        _zoomIn = null;
        _zoomOut?.Dispose();
        _zoomOut = null;
        _reveal?.Dispose();
        _reveal = null;
        _play?.Dispose();
        _play = null;
        _more?.Dispose();
        _more = null;
    }
}
