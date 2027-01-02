using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.View;

namespace WinUIMusicPlayer.Services.NavigationService;

/// <summary>Owns one lazy playback control and all motion on its host. UI thread only.</summary>
internal sealed partial class PlaybackOverlay : IDisposable
{
    private readonly FrameworkElement _host;
    private readonly ContentControl _content;
    private readonly UIElement? _underlay;
    private readonly FrameworkElement? _cover;
    private readonly Func<Image?>? _getThumbnail;
    private readonly Func<PlayingDetailControl> _create;
    private readonly ILogger<PlaybackOverlay> _logger;
    private readonly UISettings _settings = new();
    private readonly DispatcherQueueTimer _expiry;
    private CancellationTokenSource? _operation;
    private Action? _completed;
    private bool _disposed;
    internal bool IsPreparingShow { get; private set; }
    internal bool IsMoving { get; private set; }

    internal PlaybackOverlay(ContentControl host, Func<PlayingDetailControl> create,
        ILogger<PlaybackOverlay> logger, UIElement? underlay = null, FrameworkElement? cover = null,
        Func<Image?>? getThumbnail = null, FrameworkElement? surface = null)
    {
        _content = host;
        _host = surface ?? host;
        _underlay = underlay;
        _cover = cover;
        _getThumbnail = getThumbnail;
        _create = create;
        _logger = logger;
        ElementCompositionPreview.SetIsTranslationEnabled(_host, true);
        _expiry = host.DispatcherQueue.CreateTimer();
        _expiry.Interval = TimeSpan.FromSeconds(2.5);
        _expiry.IsRepeating = false;
        _expiry.Tick += Expire;
        _host.Unloaded += OnUnloaded;
    }

    internal void Show(int duration, Action? onCompleted = null, Action? onRevealing = null,
        Action? onEntranceStarted = null, Action? onPreparingHdr = null)
    {
        if (_disposed || _operation is not null || _host.Visibility == Visibility.Visible)
        {
            Notify(onCompleted);
            return;
        }

        _expiry.Stop();
        _completed = onCompleted;
        IsPreparingShow = true;
        _operation = new CancellationTokenSource();
        _ = ShowAsync(_operation, duration, onRevealing, onEntranceStarted, onPreparingHdr);
    }

    private async Task ShowAsync(CancellationTokenSource operation, int duration, Action? reveal,
        Action? started, Action? preparingHdr)
    {
        var token = operation.Token;
        try
        {
            var control = _content.Content as PlayingDetailControl ?? _create();
            bool hdr = control.ShouldPrepareHdrEntrance;
            if (hdr) Notify(preparingHdr);
            _host.Opacity = 0;
            _host.IsHitTestVisible = false;
            if (_underlay is not null) _underlay.IsHitTestVisible = false;
            _ = control.SetCanvasNavigationTransitionAsync(!hdr);
            if (_content.Content is null) _content.Content = control;
            _host.Visibility = Visibility.Visible;
            control.ResumeCanvasRendering(hdr);
            // A cached page can still have the old orientation or a freshly
            // created x:Load canvas. Let layout select the active surface first.
            bool needsLayout = !control.IsLoaded || control.ActualHeight <= 0 || !control.IsNavigationCanvasLoaded
                || (_underlay is not null && control.ActualSize != _underlay.ActualSize);
            if (hdr && needsLayout) await WaitForLayoutAsync(control, token);
            if (!hdr && !await PrepareSdrAsync(control, needsLayout, duration, token)) duration = 0;
            token.ThrowIfCancellationRequested();

            // HDR must stay opaque. A display or mode change invalidates the
            // in-flight motion and asks the control for a new presented frame.
            while (hdr && await control.PrepareHdrEntranceAsync(token) && control.ShouldPrepareHdrEntrance)
            {
                token.ThrowIfCancellationRequested();
                if (!control.IsHdrEntrancePresented) continue;
                if (duration > 0 && _settings.AnimationsEnabled &&
                    !await control.RunHdrEntranceMotionAsync(
                        ct => MoveAsync(true, duration, StartOnce, ct), () => _host.Opacity = 0, token))
                    continue;
                token.ThrowIfCancellationRequested();
                _host.Opacity = 1;
                StartOnce();
                Notify(reveal);
                Complete(operation);
                return;
            }

            // HDR fallback already waits for its swap chain handoff.
            if (hdr)
                await control.PrepareSdrEntranceAsync().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await MoveAsync(true, duration, StartOnce, token);
            token.ThrowIfCancellationRequested();
            Notify(reveal);
            await control.SetCanvasNavigationTransitionAsync(false).WaitAsync(token);
            Complete(operation);
        }
        catch (OperationCanceledException)
        {
            if (_operation == operation) Cancel();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "打开播放详情失败");
            if (_operation == operation) Cancel();
        }
        finally { operation.Dispose(); }

        void StartOnce()
        {
            var callback = started;
            started = null;
            Notify(callback);
        }
    }

    private async Task<bool> PrepareSdrAsync(PlayingDetailControl view, bool needsLayout, int duration, CancellationToken token)
    {
        if (duration <= 0 || !_settings.AnimationsEnabled) return false;
        if (!needsLayout) return await view.WaitForSdrEntranceFrameAsync(token);
        // Cold layout and the first fresh frames share the navigation deadline.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(250));
        try
        {
            await WaitForLayoutAsync(view, budget.Token);
            return await view.WaitForSdrEntranceFrameAsync(budget.Token);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task WaitForLayoutAsync(PlayingDetailControl view, CancellationToken token)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.LayoutUpdated += Arranged;
        try { await ready.Task.WaitAsync(token); }
        finally { view.LayoutUpdated -= Arranged; }

        void Arranged(object? sender, object args)
        {
            if (view.IsLoaded && view.ActualHeight > 0 && view.IsNavigationCanvasLoaded) ready.TrySetResult();
        }
    }

    internal void Dismiss(int duration = 200, Action? onCompleted = null)
    {
        if (_disposed || _host.Visibility == Visibility.Collapsed || _content.Content is not PlayingDetailControl control)
        {
            Notify(onCompleted);
            return;
        }
        if (IsPreparingShow)
        {
            if (_motion is null || !IsMoving || duration <= 0 || !_settings.AnimationsEnabled)
            {
                Cancel();
                Notify(onCompleted);
                return;
            }

            // Transfer the live visual to the dismissal before interrupting the
            // old waiter. Its late completion cannot reset or reveal the page.
            var entrance = _operation!;
            var entranceCompleted = _completed;
            IsPreparingShow = false;
            _operation = null;
            _completed = () =>
            {
                Notify(entranceCompleted);
                Notify(onCompleted);
            };
            entrance.Cancel();
        }
        else
        {
            if (_operation is not null)
            {
                Notify(onCompleted);
                return;
            }
            _completed = onCompleted;
        }

        _operation = new CancellationTokenSource();
        _ = DismissAsync(_operation, control, duration);
    }

    private async Task DismissAsync(CancellationTokenSource operation, PlayingDetailControl control, int duration)
    {
        var token = operation.Token;
        try
        {
            _host.IsHitTestVisible = false;
            if (_underlay is not null) _underlay.IsHitTestVisible = false;
            bool hdr = control.TryBeginHdrDismissMotion();
            if (!hdr) await control.SetCanvasNavigationTransitionAsync(true).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await MoveAsync(false, duration, null, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { _logger.LogError(error, "播放详情退场失败"); }
        finally
        {
            if (_operation == operation) Hide(operation);
            operation.Dispose();
        }
    }

    private void Complete(CancellationTokenSource operation)
    {
        if (_operation != operation) return;
        _operation = null;
        IsPreparingShow = false;
        var complete = _completed;
        _completed = null;
        try { ResetMotion(); }
        catch (Exception error) { _logger.LogWarning(error, "播放动画复位失败"); }
        Notify(complete);
    }

    private void Cancel()
    {
        if (_operation is not { } operation) return;
        operation.Cancel();
        if (_operation == operation) Hide(operation);
    }

    private void Hide(CancellationTokenSource operation)
    {
        try
        {
            _host.Visibility = Visibility.Collapsed;
            if (_content.Content is PlayingDetailControl view)
            {
                view.ClearNavigationPreview();
                view.PauseCanvasRendering();
                _ = view.SetCanvasNavigationTransitionAsync(false);
            }
        }
        catch (Exception error) { _logger.LogError(error, "暂停播放详情失败"); }
        finally
        {
            if (!_disposed) _expiry.Start();
            Complete(operation);
        }
    }

    private void Notify(Action? callback)
    {
        try { callback?.Invoke(); }
        catch (Exception error) { _logger.LogError(error, "播放详情回调失败"); }
    }

    private void Expire(DispatcherQueueTimer sender, object args)
    {
        if (!sender.IsRunning && _operation is null && _host.Visibility == Visibility.Collapsed) Release();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        Cancel();
        if (_host.Visibility == Visibility.Collapsed) Release();
    }

    private void Release()
    {
        _expiry.Stop();
        if (_content.Content is not PlayingDetailControl control) return;
        _content.Content = null;
        try { control.Dispose(); }
        catch (Exception error) { _logger.LogError(error, "释放播放详情失败"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Unloaded -= OnUnloaded;
        _expiry.Tick -= Expire;
        Cancel();
        Release();
    }
}
