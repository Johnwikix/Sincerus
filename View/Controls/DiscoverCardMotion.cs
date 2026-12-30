#nullable enable
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinUIMusicPlayer.Behaviors;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>默认横排与来源布局的卡片共享本地封面缩放，列表行不参与。</summary>
internal sealed class DiscoverCardMotion
{
    private readonly CoverGridMotion _motion = new();
    private readonly PointerEventHandler _entered;
    private readonly PointerEventHandler _left;
    private readonly PointerEventHandler _captureLost;
    private StackPanel? _hovered;

    internal DiscoverCardMotion()
    {
        _entered = OnEntered;
        _left = OnLeft;
        _captureLost = OnCaptureLost;
    }

    internal void Attach(UIElement element)
    {
        if (element is not StackPanel card || !DiscoverItemInput.GetIsSurface(card)) return;
        card.AddHandler(UIElement.PointerEnteredEvent, _entered, true);
        card.AddHandler(UIElement.PointerExitedEvent, _left, true);
        card.AddHandler(UIElement.PointerCanceledEvent, _left, true);
        card.AddHandler(UIElement.PointerCaptureLostEvent, _captureLost, true);
    }

    internal void Detach(UIElement element)
    {
        if (element is not StackPanel card || !DiscoverItemInput.GetIsSurface(card)) return;
        card.RemoveHandler(UIElement.PointerEnteredEvent, _entered);
        card.RemoveHandler(UIElement.PointerExitedEvent, _left);
        card.RemoveHandler(UIElement.PointerCanceledEvent, _left);
        card.RemoveHandler(UIElement.PointerCaptureLostEvent, _captureLost);
        if (ReferenceEquals(_hovered, card)) _hovered = null;
        _motion.ResetCard(card);
    }

    private void OnEntered(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch && sender is StackPanel { IsLoaded: true } card)
            Enter(card);
    }

    private void OnLeft(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch && ReferenceEquals(sender, _hovered))
            Leave();
    }

    private void OnCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Touch || _hovered is not { } card ||
            !ReferenceEquals(sender, card)) return;
        var point = args.GetCurrentPoint(card).Position;
        if (point.X < 0 || point.Y < 0 || point.X >= card.ActualWidth || point.Y >= card.ActualHeight)
            Leave();
    }

    private void Enter(StackPanel card)
    {
        if (ReferenceEquals(card, _hovered)) return;
        Leave();
        if (card.Children.Count == 0 || card.Children[0] is not Button { IsEnabled: true, Command: not null }) return;
        _hovered = card;
        _motion.SetHover(card, true);
    }

    private void Leave()
    {
        if (_hovered is not { } card) return;
        _hovered = null;
        _motion.SetHover(card, false);
    }

    internal void Unload()
    {
        _hovered = null;
        _motion.Unload();
    }
}
