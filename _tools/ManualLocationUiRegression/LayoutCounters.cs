internal static class LayoutCounters
{
    internal static Microsoft.UI.Xaml.Controls.Panel? Target;
    internal static int Measures;
    internal static int Arranges;
    internal static void VerifyTarget(Microsoft.UI.Xaml.Controls.Panel panel)
    {
        if (Target is not null && !ReferenceEquals(panel, Target))
            throw new InvalidOperationException("Unrelated panel participated in measured layout.");
    }

    internal static void Reset()
    {
        Measures = 0;
        Arranges = 0;
    }
}

namespace WinUIMusicPlayer.Controls
{
    public sealed partial class PlaybackBarPanel
    {
        internal bool GroupsEmpty => _left.Count + _center.Count + _right.Count == 0;
        internal bool ContainsMeasured(Microsoft.UI.Xaml.UIElement element) =>
            _left.Concat(_center).Concat(_right).Any(item => ReferenceEquals(item.Element, element));

        partial void CountMeasure()
        {
            LayoutCounters.VerifyTarget(this);
            LayoutCounters.Measures++;
        }
        partial void CountArrange()
        {
            LayoutCounters.VerifyTarget(this);
            LayoutCounters.Arranges++;
        }
    }
}
namespace WinUIMusicPlayer.View.Controls
{
    public sealed partial class MusicRowPanel
    {
        internal bool MeasuredEmpty => _measuredChildren.Count == 0 && _titleChild is null && _authorChild is null && _albumChild is null;
        internal bool ContainsMeasured(Microsoft.UI.Xaml.UIElement element) => _measuredChildren.Contains(element);

        partial void CountMeasure()
        {
            LayoutCounters.VerifyTarget(this);
            LayoutCounters.Measures++;
        }
        partial void CountArrange()
        {
            LayoutCounters.VerifyTarget(this);
            LayoutCounters.Arranges++;
        }
    }
}

#if LIBRARY_COVER_CHECK
namespace WinUIMusicPlayer.View.Controls
{
    public sealed partial class MusicListRowControl
    {
        internal bool DurationScalingDisabled => _durationMinWidth?.ScaleEnabled == false;

        internal bool ScaleCachesCurrent => _durationMinWidth?.Scale == TextScale.TextScaleFactor
            && _trackNumberMinWidth?.Scale == TextScale.TextScaleFactor
            && _badgeMinWidth?.Scale == TextScale.TextScaleFactor;

        internal void SimulateStaleScale()
        {
            // Exercise the production dispatch and generated binding without changing desktop settings.
            _durationMinWidth = _durationMinWidth!.Value with { Scale = -1 };
            _trackNumberMinWidth = _trackNumberMinWidth!.Value with { Scale = -1 };
            _badgeMinWidth = _badgeMinWidth!.Value with { Scale = -1 };
            typeof(Services.TextScaleService).GetMethod("OnTextScaleFactorChanged",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(TextScale, [null, null]);
        }
    }
}
#endif
