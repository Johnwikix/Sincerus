#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace AnimatedWin2dControls.Interop;

/// <summary>Observes playback startup without keeping a subscription on the composition clock.</summary>
internal sealed class NavigationFrameGate
{
    private Request? _pending;

    internal Request? Pending => Volatile.Read(ref _pending);

    internal async Task<bool> WaitAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = new Request();
        Interlocked.Exchange(ref _pending, request)?.TrySetResult(false);
        try
        {
            return await request.Task.WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // No working surface yet. Allow the page to open without animating an old frame.
            return false;
        }
        finally
        {
            Interlocked.CompareExchange(ref _pending, null, request);
        }
    }

    internal void Stop() => Interlocked.Exchange(ref _pending, null)?.TrySetResult(false);

    // Update and Draw are serialized by each active renderer. Capture the request before Update
    // so an in-flight frame from a cancelled entrance cannot acknowledge its successor.
    internal sealed class Request() : TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        private bool _updated;
        private int _draws;

        internal void Updated() => _updated = true;

        internal void Drawn()
        {
            // Invalidate can draw without updating. Fixed-step updates can also be coalesced.
            if (!_updated) return;
            _updated = false;
            // The second draw follows the first native EndDraw/Present and spans the
            // two-frame background cache cadence, even when resuming a retained surface.
            if (++_draws == 2) TrySetResult(true);
        }
    }
}
