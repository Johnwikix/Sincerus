using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace WinUIMusicPlayer.Utils;

// A cached library page can remain loaded through a rapid switch. Deactivating the tab
// immediately cancels pending or in-flight requests while retaining already-displayed bitmaps
// until the outgoing page unloads/detaches (or is hidden/collapsed).
internal sealed class LibraryCoverScope
{
    private static readonly ConditionalWeakTable<Page, LibraryCoverScope> Scopes = new();

    internal static LibraryCoverScope? Find(Page page) => Scopes.TryGetValue(page, out var scope) ? scope : null;

    internal static void SetActive(Page page, bool active)
    {
        var scope = Scopes.GetValue(page, static _ => new LibraryCoverScope());
        if (scope.IsActive == active) return;
        scope.IsActive = active;
        if (!active) scope.StopDeferring();
        scope.Changed?.Invoke();
    }

    // A single jump or normal wheel scrolling should show covers immediately. While
    // skipping most of a viewport repeatedly, coalesce new requests for just this tab.
    private const int JumpIntervalMs = 160;
    private const int QuietMs = 120;
    private const int MaxDelayMs = 300;
    private readonly HashSet<Action> _deferred = new();
    private DispatcherQueueTimer? _resume;
    private ScrollViewer? _viewer;
    private double _anchor;
    private long _lastJump;
    private long _batchStart;

    internal bool DeferDuringFastScroll(ScrollViewer viewer, Action refresh)
    {
        double offset = viewer.VerticalOffset;
        double height = viewer.ViewportHeight;
        if (!IsActive || height <= 0) return false;
        if (!ReferenceEquals(_viewer, viewer))
        {
            _viewer = viewer;
            _anchor = offset;
            _lastJump = 0;
            return false;
        }

        long now = Environment.TickCount64;
        if (Math.Abs(offset - _anchor) >= height * .75)
        {
            _anchor = offset;
            bool rapid = _lastJump != 0 && now - _lastJump < JumpIntervalMs;
            _lastJump = now;
            if (rapid && _resume is null)
            {
                _batchStart = now;
                _resume = viewer.DispatcherQueue.CreateTimer();
                _resume.IsRepeating = false;
                _resume.Interval = TimeSpan.FromMilliseconds(QuietMs);
                _resume.Tick += OnResume;
                _resume.Start();
            }
        }

        if (_resume is null) return false;
        _deferred.Add(refresh);
        return true;
    }

    private void OnResume(DispatcherQueueTimer sender, object args)
    {
        if (!ReferenceEquals(_resume, sender)) return;
        long remaining = Math.Min(_lastJump + QuietMs, _batchStart + MaxDelayMs) - Environment.TickCount64;
        if (remaining > 0)
        {
            sender.Interval = TimeSpan.FromMilliseconds(remaining);
            sender.Start();
            return;
        }
        sender.Tick -= OnResume;
        _resume = null;
        // Callbacks only queue a refresh. Each loader checks its current visibility,
        // track and revision again before asking the workers for pixels.
        foreach (var refresh in _deferred) refresh();
        _deferred.Clear();
    }

    // Scratch space for one row of detached artist cards, never an image lookup.
    // Only the owning page's UI thread touches these buffers. Limit idle pixels to 2 MiB.
    private readonly record struct Spare(WriteableBitmap Bitmap, int Width, int Height);
    private List<Spare>? _spares;

    internal void ReturnBitmap(WriteableBitmap bitmap)
    {
        if (!IsActive) return;
        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        if (width > 256 || height > 256) return;
        var spares = _spares ??= new(8);
        if (spares.Count == 8) spares.RemoveAt(0);
        spares.Add(new(bitmap, width, height));
    }

    internal WriteableBitmap? TakeBitmap(int width, int height)
    {
        if (!IsActive || _spares is null) return null;
        // Keep nonmatching sizes for the next tile. Compare managed dimensions
        // instead of calling into WinRT for every candidate.
        for (int i = _spares.Count - 1; i >= 0; i--)
        {
            var spare = _spares[i];
            if (spare.Width != width || spare.Height != height) continue;
            _spares.RemoveAt(i);
            return spare.Bitmap;
        }
        return null;
    }

    private void StopDeferring()
    {
        _spares?.Clear();
        _viewer = null;
        _deferred.Clear();
        if (_resume is null) return;
        _resume.Stop();
        _resume.Tick -= OnResume;
        _resume = null;
    }

    internal bool IsActive { get; private set; }
    internal event Action? Changed;
}
