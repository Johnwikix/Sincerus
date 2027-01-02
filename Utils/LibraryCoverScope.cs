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

    internal static void SetActive(Page page, bool active) =>
        Scopes.GetValue(page, static _ => new LibraryCoverScope()).SetActive(active);

    internal static void SetPlaylistActive(Page page, bool active) =>
        Scopes.GetValue(page, static _ => new LibraryCoverScope { IsPlaylist = true }).SetActive(active);

    internal static void SetDiscoverActive(Page page, bool active) =>
        Scopes.GetValue(page, static _ => new LibraryCoverScope { IsDiscover = true }).SetActive(active);

    internal bool IsPlaylist { get; private init; }
    internal bool IsDiscover { get; private init; }

    private void SetActive(bool active)
    {
        if (IsActive == active) return;
        IsActive = active;
        if (!active) StopDeferring();
        Changed?.Invoke();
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

    // Only the page's UI thread rents detached, exclusively owned bitmaps. No content
    // is cached here. The queue validates the source and rewrites every pixel on reuse.
    private readonly record struct Spare(WriteableBitmap Bitmap, int Width, int Height)
    {
        internal int Bytes => Width * Height * 4;
    }

    private List<Spare>? _spares;
    private int _spareBytes;

    internal void ReturnBitmap(WriteableBitmap bitmap)
    {
        if (!IsActive) return;
        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        // One row of artist cards, a Discover viewport across card/row sizes, or a playlist viewport across grid/list sizes.
        int maxDimension = IsPlaylist || IsDiscover ? 512 : 256;
        if (width > maxDimension || height > maxDimension) return;
        int maxCount = IsPlaylist ? 48 : IsDiscover ? 12 : 8;
        int maxBytes = (IsPlaylist ? 8 : IsDiscover ? 4 : 2) * 1024 * 1024;
        var spare = new Spare(bitmap, width, height);
        var spares = _spares ??= new(maxCount);
        while (spares.Count >= maxCount || _spareBytes + spare.Bytes > maxBytes)
        {
            _spareBytes -= spares[0].Bytes;
            spares.RemoveAt(0);
        }
        spares.Add(spare);
        _spareBytes += spare.Bytes;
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
            _spareBytes -= spare.Bytes;
            return spare.Bitmap;
        }
        return null;
    }

    internal void ClearBitmaps()
    {
        _spares?.Clear();
        _spareBytes = 0;
    }

    private void StopDeferring()
    {
        ClearBitmaps();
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
