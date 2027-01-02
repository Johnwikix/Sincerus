using Microsoft.Extensions.Logging;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using WinUIMusicPlayer.View;

namespace WinUIMusicPlayer.Services.NavigationService;

internal sealed partial class PlaybackOverlay
{
    private PlaybackMotion? _motion;

    private async Task MoveAsync(bool entering, int duration, Action? started, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (duration <= 0 || !_settings.AnimationsEnabled)
        {
            if (entering) _host.Opacity = 1;
            Notify(started);
            return;
        }

        try { await RunMotionAsync(entering, duration, started, token); }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(error, "播放页动画不可用，直接切换页面");
            DetachMotion();
            if (entering) _host.Opacity = 1;
            Notify(started);
        }
    }

    private async Task RunMotionAsync(bool entering, int duration, Action? started, CancellationToken token)
    {
        var owner = _operation;
        bool reversing = _motion is not null;
        if (_motion is null)
        {
            var page = (PlayingDetailControl)_content.Content;
            var source = GetSourceBounds();
            var target = page.GetNavigationArtworkBounds(out bool presented);
            if (source.Width <= 0 || source.Height <= 0 || target.Width <= 0 || target.Height <= 0)
            {
                if (entering) _host.Opacity = 1;
                Notify(started);
                return;
            }

            _motion = new PlaybackMotion(_host, _underlay!);
            _motion.Attach(_cover!, source, target, entering, page.ViewModel.IsBackgroundActive);
            if (entering && !presented && _getThumbnail?.Invoke() is { } thumbnail)
                page.ShowNavigationPreview(thumbnail);
            // The footer can move without changing size (restoring a collapsed
            // browser, text scaling or a DPI change). Observe only while moving.
            _host.LayoutUpdated += OnMotionLayoutUpdated;
        }

        using var batch = _motion.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.Completed += Finished;
        try
        {
            IsMoving = true;
            try { _motion.Play(entering, reversing, duration); }
            finally { batch.End(); }
            _host.Opacity = 1;
            Notify(started);
            await done.Task.WaitAsync(token);
        }
        finally
        {
            batch.Completed -= Finished;
            if (_operation == owner)
            {
                IsMoving = false;
                // A display change can restart an HDR entrance within this same operation.
                if (token.IsCancellationRequested) DetachMotion();
            }
        }

        void Finished(object sender, CompositionBatchCompletedEventArgs args) => done.TrySetResult();
    }

    private Rect GetSourceBounds()
    {
        if (_cover is not { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0, Visibility: Visibility.Visible }
            || _underlay is null || _cover.XamlRoot != _host.XamlRoot)
            return default;

        // Both positions are local to their page. Neither includes the animated
        // scale and translation of its own root visual.
        return _cover.TransformToVisual(_underlay).TransformBounds(
            new Rect(0, 0, _cover.ActualWidth, _cover.ActualHeight));
    }

    private void OnMotionLayoutUpdated(object? sender, object args)
    {
        if (_motion is not { } motion || _content.Content is not PlayingDetailControl { IsLoaded: true } page) return;
        var source = GetSourceBounds();
        var target = page.GetNavigationArtworkBounds(out _);
        if (source.Width > 0 && source.Height > 0 && target.Width > 0 && target.Height > 0)
            motion.UpdateLayout(source, target);
    }

    private void DetachMotion()
    {
        var motion = _motion;
        if (motion is null) return;
        _motion = null;
        try { _host.LayoutUpdated -= OnMotionLayoutUpdated; }
        finally { motion.Dispose(); }
    }

    private void ResetMotion()
    {
        IsMoving = false;
        try { DetachMotion(); }
        finally
        {
            _host.Opacity = 1;
            _host.IsHitTestVisible = true;
            if (_underlay is not null) _underlay.IsHitTestVisible = _host.Visibility == Visibility.Collapsed;
        }
    }

    // Only the progress keyframe belongs to the scoped batch. The compositor
    // evaluates every dependent property against the same live scene, including
    // when a Back request replaces the running keyframe halfway through.
    private sealed class PlaybackMotion : IDisposable
    {
        private readonly Visual _scene;
        private readonly Visual _browser;
        private readonly CompositionPropertySet _state;
        private readonly Vector3 _sceneCenter;
        private readonly Vector3 _sceneScale;
        private readonly Vector3 _browserCenter;
        private readonly Vector3 _browserScale;
        private readonly float _browserOpacity;
        private readonly CompositionClip? _originalClip;
        private Visual? _thumbnail;
        private float _thumbnailOpacity;
        private CompositionRoundedRectangleGeometry? _window;
        private CompositionClip? _clip;

        internal Compositor Compositor => _scene.Compositor;

        internal PlaybackMotion(UIElement host, UIElement browser)
        {
            _scene = ElementCompositionPreview.GetElementVisual(host);
            _sceneCenter = _scene.CenterPoint;
            _sceneScale = _scene.Scale;
            _originalClip = _scene.Clip;
            _browser = ElementCompositionPreview.GetElementVisual(browser);
            _browserCenter = _browser.CenterPoint;
            _browserScale = _browser.Scale;
            _browserOpacity = _browser.Opacity;
            _state = Compositor.CreatePropertySet();
        }

        private Rect _source;
        private Rect _target;

        internal void UpdateLayout(Rect source, Rect target)
        {
            if (_source == source && _target == target) return;
            _source = source;
            _target = target;

            // The thumbnail is a square UniformToFill crop. In portrait layouts
            // the destination artwork can be smaller than the thumbnail.
            float size = (float)Math.Min(target.Width, target.Height);
            float scale = (float)Math.Min(source.Width, source.Height) / size;
            Vector2 origin = Center(source);
            Vector2 focus = Center(target);
            _scene.CenterPoint = new Vector3(focus, 0);
            _browser.CenterPoint = new Vector3(origin, 0);
            _state.InsertVector3("Travel", new Vector3(origin - focus, 0));
            _state.InsertVector3("CoverScale", _sceneScale * new Vector3(scale, scale, 1));
            _state.InsertVector2("StartPoint", focus - new Vector2(size / 2));
            _state.InsertVector2("StartSize", new Vector2(size));
            _state.InsertScalar("InitialScale", scale);

            static Vector2 Center(Rect bounds) =>
                new((float)(bounds.X + bounds.Width / 2), (float)(bounds.Y + bounds.Height / 2));
        }

        internal void Attach(UIElement cover, Rect source, Rect target, bool entering, bool opaque)
        {
            _window = Compositor.CreateRoundedRectangleGeometry();
            _clip = Compositor.CreateGeometricClip(_window);
            _state.InsertScalar("Progress", entering ? 0 : 1);
            UpdateLayout(source, target);

            using var expression = Compositor.CreateExpressionAnimation();
            expression.SetReferenceParameter("state", _state);
            expression.SetReferenceParameter("scene", _scene);
            expression.SetVector3Parameter("fullScale", _sceneScale);
            expression.SetVector3Parameter("browserScale", _browserScale);
            expression.SetScalarParameter("browserOpacity", _browserOpacity);
            Bind(_scene, "Translation", "state.Travel * (1 - state.Progress)");
            Bind(_scene, nameof(Visual.Scale), "Lerp(state.CoverScale, fullScale, state.Progress)");
            Bind(_window, nameof(_window.Offset), "state.StartPoint * (1 - state.Progress)");
            Bind(_window, nameof(_window.Size), "Lerp(state.StartSize, scene.Size, state.Progress)");
            Bind(_window, nameof(_window.CornerRadius),
                "Vector2(1, 1) * ((5 + 30 * state.Progress) * (1 - state.Progress) / (state.InitialScale + (1 - state.InitialScale) * state.Progress))");
            _scene.Clip = _clip;

            _thumbnail = ElementCompositionPreview.GetElementVisual(cover);
            _thumbnailOpacity = _thumbnail.Opacity;
            _thumbnail.Opacity = 0;
            Bind(_browser, nameof(Visual.Scale),
                "browserScale * Vector3(1 - 0.03 * state.Progress, 1 - 0.03 * state.Progress, 1)");
            // With no opaque backdrop the list must be fully gone at the end.
            Bind(_browser, nameof(Visual.Opacity), opaque
                ? "browserOpacity * (1 - state.Progress * 0.4)"
                : "browserOpacity * (1 - state.Progress)");

            void Bind(CompositionObject targetObject, string property, string formula)
            {
                expression.Expression = formula;
                targetObject.StartAnimation(property, expression);
            }
        }

        internal void Play(bool entering, bool reversing, int duration)
        {
            using var ease = entering
                ? Compositor.CreateCubicBezierEasingFunction(new(.18f, .72f), new(.22f, 1))
                : Compositor.CreateCubicBezierEasingFunction(new(.34f, 0), new(.35f, 1));
            using var progress = Compositor.CreateScalarKeyFrameAnimation();
            progress.Duration = TimeSpan.FromMilliseconds(duration);
            progress.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
            if (reversing) progress.InsertExpressionKeyFrame(0, "this.StartingValue");
            else progress.InsertKeyFrame(0, entering ? 0 : 1);
            progress.InsertKeyFrame(1, entering ? 1 : 0, ease);
            _state.StartAnimation("Progress", progress);
        }

        public void Dispose()
        {
            using var state = _state;
            using var window = _window;
            using var clip = _clip;
            try
            {
                try { if (_thumbnail is not null) _thumbnail.Opacity = _thumbnailOpacity; }
                finally { RestoreScene(); }
            }
            finally
            {
                _browser.StopAnimation(nameof(Visual.Scale));
                _browser.StopAnimation(nameof(Visual.Opacity));
                _browser.Scale = _browserScale;
                _browser.CenterPoint = _browserCenter;
                _browser.Opacity = _browserOpacity;
            }
        }

        private void RestoreScene()
        {
            _state.StopAnimation("Progress");
            _scene.StopAnimation("Translation");
            _scene.Properties.InsertVector3("Translation", Vector3.Zero);
            if (_window is not null)
            {
                _scene.StopAnimation(nameof(Visual.Scale));
                _scene.Scale = _sceneScale;
                _scene.CenterPoint = _sceneCenter;
            }
            if (_clip is not null) _scene.Clip = _originalClip;
        }
    }
}
