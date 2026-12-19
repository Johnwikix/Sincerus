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
    private Rect _sourceBounds;
    private Vector2 _sourceViewport;
    private double _sourceDpiScale;

    private async Task MoveAsync(bool entering, bool hdr, int duration, Action? started, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (duration <= 0 || !_settings.AnimationsEnabled)
        {
            if (entering) _host.Opacity = 1;
            Notify(started);
            return;
        }

        try { await RunMotionAsync(entering, hdr, duration, started, token); }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(error, "播放页动画不可用，直接切换页面");
            DetachMotion();
            if (entering) _host.Opacity = 1;
            Notify(started);
        }
    }

    private async Task RunMotionAsync(bool entering, bool hdr, int duration, Action? started, CancellationToken token)
    {
        var owner = _operation;
        bool reversing = _motion is not null;
        if (_motion is null)
        {
            var page = (PlayingDetailControl)_host.Content;
            var source = GetSourceBounds(entering);
            var target = source.Width > 0 ? page.GetNavigationArtworkBounds() : default;
            _motion = new PlaybackMotion(_host, _underlay);
            _motion.Attach(_cover, source, target, hdr, !page.ViewModel.IsBackgroundActive, entering);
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

    private Rect GetSourceBounds(bool entering)
    {
        // On the way back the footer was just uncollapsed and has not yet been
        // arranged. Reuse its measured slot only in the same viewport.
        if (!entering)
            return _sourceViewport == _host.ActualSize && _sourceDpiScale == _host.XamlRoot?.RasterizationScale
                ? _sourceBounds : default;
        if (_cover is not { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0, Visibility: Visibility.Visible }
            || _underlay is null || _host.XamlRoot is not { } root || _cover.XamlRoot != root)
            return default;

        var bounds = _cover.TransformToVisual(_underlay).TransformBounds(
            new Rect(0, 0, _cover.ActualWidth, _cover.ActualHeight));
        _sourceViewport = _host.ActualSize;
        _sourceDpiScale = root.RasterizationScale;
        _sourceBounds = bounds.Left >= 0 && bounds.Top >= 0 && bounds.Right <= _host.ActualWidth &&
            bounds.Bottom <= _host.ActualHeight ? bounds : default;
        return _sourceBounds;
    }

    private void DetachMotion()
    {
        var motion = _motion;
        _motion = null;
        motion?.Dispose();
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
        private readonly Visual? _browser;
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

        internal PlaybackMotion(UIElement host, UIElement? browser)
        {
            _scene = ElementCompositionPreview.GetElementVisual(host);
            _sceneCenter = _scene.CenterPoint;
            _sceneScale = _scene.Scale;
            _originalClip = _scene.Clip;
            if (browser is not null)
            {
                _browser = ElementCompositionPreview.GetElementVisual(browser);
                _browserCenter = _browser.CenterPoint;
                _browserScale = _browser.Scale;
                _browserOpacity = _browser.Opacity;
            }
            _state = Compositor.CreatePropertySet();
        }

        internal void Attach(UIElement? cover, Rect source, Rect target, bool hdr, bool transparent, bool entering)
        {
            _state.InsertScalar("Progress", entering ? 0 : 1);
            using var expression = Compositor.CreateExpressionAnimation();
            expression.SetReferenceParameter("state", _state);
            expression.SetReferenceParameter("scene", _scene);

            float size = (float)Math.Min(target.Width, target.Height);
            float thumb = (float)Math.Min(source.Width, source.Height);
            if (cover is not null && thumb > 0 && size >= thumb)
            {
                // The footer uses UniformToFill. Start with the square crop of
                // the actual artwork and open it onto the full Win2D surface.
                Vector2 origin = Center(source);
                Vector2 focus = Center(target);
                float scale = thumb / size;
                _window = Compositor.CreateRoundedRectangleGeometry();
                _clip = Compositor.CreateGeometricClip(_window);
                _scene.CenterPoint = new Vector3(focus, 0);
                expression.SetVector3Parameter("travel", new Vector3(origin - focus, 0));
                expression.SetVector3Parameter("fullScale", _sceneScale);
                expression.SetVector3Parameter("coverScale", _sceneScale * new Vector3(scale, scale, 1));
                Bind(_scene, "Translation", "travel * (1 - state.Progress)");
                Bind(_scene, nameof(Visual.Scale), "Lerp(coverScale, fullScale, state.Progress)");

                expression.SetVector2Parameter("startPoint", focus - new Vector2(size / 2));
                expression.SetVector2Parameter("startSize", new Vector2(size));
                expression.SetScalarParameter("initialScale", scale);
                Bind(_window, nameof(_window.Offset), "startPoint * (1 - state.Progress)");
                Bind(_window, nameof(_window.Size), "Lerp(startSize, scene.Size, state.Progress)");
                // Keep the on-screen rounding between 0 and 11 DIPs even on a large display.
                Bind(_window, nameof(_window.CornerRadius),
                    "Vector2(1, 1) * ((5 + 30 * state.Progress) * (1 - state.Progress) / (initialScale + (1 - initialScale) * state.Progress))");
                _scene.Clip = _clip;
                // The moving crop now replaces the thumbnail. Leaving both visible
                // shows a second edge beneath it until the bottom of the page expands.
                _thumbnail = ElementCompositionPreview.GetElementVisual(cover);
                _thumbnailOpacity = _thumbnail.Opacity;
                _thumbnail.Opacity = 0;
            }
            else if (hdr)
            {
                // With no artwork, keep even the first visible HDR row opaque.
                Bind(_scene, "Translation", "Vector3(0, scene.Size.Y * (1 - state.Progress), 0)");
            }
            else
            {
                var inset = Compositor.CreateInsetClip();
                _clip = inset;
                Bind(inset, nameof(inset.TopInset), "scene.Size.Y * (1 - state.Progress) * 0.8");
                Bind(_scene, "Translation", "Vector3(0, scene.Size.Y * (1 - state.Progress) * 0.2, 0)");
                _scene.Clip = inset;
            }

            if (_browser is not null)
            {
                _browser.CenterPoint = thumb > 0 ? new Vector3(Center(source), 0) : new Vector3(_scene.Size / 2, 0);
                expression.SetVector3Parameter("browserScale", _browserScale);
                expression.SetScalarParameter("browserOpacity", _browserOpacity);
                Bind(_browser, nameof(Visual.Scale),
                    "browserScale * Vector3(1 - 0.03 * state.Progress, 1 - 0.03 * state.Progress, 1)");
                // Let transparent lyrics inherit a clear backdrop before the
                // reveal reaches the list text.
                Bind(_browser, nameof(Visual.Opacity), transparent
                    ? "browserOpacity * Max(0, 1 - state.Progress * 2.5)"
                    : "browserOpacity * (1 - state.Progress * 0.4)");
            }

            void Bind(CompositionObject targetObject, string property, string formula)
            {
                expression.Expression = formula;
                targetObject.StartAnimation(property, expression);
            }

            static Vector2 Center(Rect bounds) =>
                new((float)(bounds.X + bounds.Width / 2), (float)(bounds.Y + bounds.Height / 2));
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
                try
                {
                    if (_thumbnail is not null) _thumbnail.Opacity = _thumbnailOpacity;
                }
                finally { RestoreScene(); }
            }
            finally
            {
                if (_browser is not null)
                {
                    _browser.StopAnimation(nameof(Visual.Scale));
                    _browser.StopAnimation(nameof(Visual.Opacity));
                    _browser.Scale = _browserScale;
                    _browser.CenterPoint = _browserCenter;
                    _browser.Opacity = _browserOpacity;
                }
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
