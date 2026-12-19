using AnimatedWin2dControls.Messages;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace WinUIMusicPlayer.DesktopLyrics;

/// <summary>任务栏只给当前有内容的轨道分配高度。按真实字形布局和换行测量，字号变化不参与换句动画。</summary>
internal sealed partial class TaskbarLyricsLayout : Panel
{
    private const double MinimumMain = 12;
    private const double MinimumAuxiliary = 10;
    private const double HorizontalInset = 4;
    private const double VerticalInset = 1;

    private readonly TextBlock _main;
    private readonly TextBlock _pron;
    private readonly TextBlock _trans;
    private readonly FrameworkElement _mainHost;
    private readonly FrameworkElement _pronHost;
    private readonly FrameworkElement _transHost;
    private readonly TranslateTransform _pan = new();
    private readonly RectangleGeometry _viewport = new();
    private readonly UISettings _settings = new();

    private string? _multilineMain;
    private string? _flattenedMain;
    private bool _showPron;
    private bool _showTrans;
    private double _maximum = 36;
    private bool _dirty = true;
    private Size _lastSize;
    private double _scale, _textScale;
    private double _start, _duration, _time, _lyricsOffset;
    private bool _playing, _suspended, _tracking;
    private bool _scroll;
    private double _distance;
    private double _offset;

    internal TaskbarLyricsLayout(TextBlock main, FrameworkElement mainHost, TextBlock pron, FrameworkElement pronHost,
        TextBlock trans, FrameworkElement transHost)
    {
        _main = main;
        _pron = pron;
        _trans = trans;
        _mainHost = mainHost;
        _pronHost = pronHost;
        _transHost = transHost;
        _mainHost.RenderTransform = _pan;
        _pron.MaxLines = _trans.MaxLines = 1;
        _pron.TextWrapping = _trans.TextWrapping = TextWrapping.NoWrap;
        _pron.TextTrimming = _trans.TextTrimming = TextTrimming.CharacterEllipsis;
        Children.Add(pronHost);
        Children.Add(mainHost);
        Children.Add(transHost);
        Loaded += (_, _) => UpdateTracking();
        Unloaded += (_, _) => StopTracking();
    }

    internal void SetFont(double maximum)
    {
        _maximum = maximum;
        _dirty = true;
        InvalidateMeasure();
    }

    internal void SetTracks(string main, bool showPron, bool showTrans)
    {
        // TTML 文本节点可保留硬换行。单行模式必须拼接全文，视口扩大后再按原句换行。
        string flattened = main.ReplaceLineEndings(" ");
        _multilineMain = ReferenceEquals(main, flattened) ? null : main;
        _flattenedMain = _multilineMain is null ? null : flattened;
        _distance = 0;
        StopTracking();
        _showPron = showPron;
        _showTrans = showTrans;
        _dirty = true;
        InvalidateMeasure();
    }

    internal void SetPlaying(bool playing)
    {
        _playing = playing;
        UpdateTracking();
    }

    internal void SetSuspended(bool suspended)
    {
        _suspended = suspended;
        UpdateTracking();
    }

    // 进度总线以 125ms 的间隔通知换句。只有播放中的溢出行需要在合成帧间读取现有插值时钟。
    private void UpdateTracking()
    {
        if (!_playing || _suspended || _distance <= 0 || _duration <= 0 ||
            _time >= _start + _duration * .9 || !IsLoaded)
        {
            StopTracking();
            return;
        }
        if (_tracking) return;
        CompositionTarget.Rendering += OnRendering;
        _tracking = true;
    }

    private void StopTracking()
    {
        if (!_tracking) return;
        CompositionTarget.Rendering -= OnRendering;
        _tracking = false;
    }

    private void OnRendering(object? sender, object args)
    {
        if (TimeProgressBus.TryReadClock(out long time)) SetPlaybackTime(time - _lyricsOffset);
    }

    internal void SetTiming(double start, double end, double time, double lyricsOffset)
    {
        _lyricsOffset = lyricsOffset;
        double duration = end > start && double.IsFinite(end - start) ? end - start : 0;
        if ((_duration > 0) != (duration > 0))
        {
            _dirty = true;
            InvalidateMeasure();
        }
        _start = start;
        _duration = duration;
        SetPlaybackTime(time);
    }

    internal void SetPlaybackTime(double time)
    {
        _time = time;
        if (_distance <= 0) return;
        // 句首、句尾各留一小段静止时间。直接使用播放位置，暂停、定位和偏移校正不需要自己的时钟。
        double progress = _duration <= 0 ? 0 : Math.Clamp(((time - _start) / _duration - .1) / .8, 0, 1);
        MoveTo(-Math.Round(_distance * progress * _scale) / _scale);
        if (progress >= 1) StopTracking();
        else if (!_tracking && _playing && !_suspended) UpdateTracking();
    }

    private void MoveTo(double offset)
    {
        if (_offset == offset) return;
        _offset = offset;
        _pan.X = offset;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!double.IsFinite(availableSize.Width) || !double.IsFinite(availableSize.Height))
            return default;
        double scale = XamlRoot?.RasterizationScale ?? 1;
        double textScale = _settings.TextScaleFactor;
        double width = Math.Max(0, availableSize.Width - 2 * HorizontalInset);
        double height = Math.Max(0, availableSize.Height - 2 * VerticalInset);
        bool changed = _dirty || availableSize != _lastSize || _scale != scale || _textScale != textScale;
        if (changed)
        {
            _dirty = false;
            _scale = scale;
            _textScale = textScale;
            _lastSize = availableSize;
            Fit(width, height);
        }

        var limit = new Size(width, double.PositiveInfinity);
        _pronHost.Measure(limit);
        _transHost.Measure(limit);
        _mainHost.Measure(_scroll ? new Size(double.PositiveInfinity, double.PositiveInfinity) : limit);
        if (changed && _trans.Visibility == Visibility.Visible &&
            height - _mainHost.DesiredSize.Height - _pronHost.DesiredSize.Height >= 2 * _transHost.DesiredSize.Height)
        {
            // 用户限制了主字号或任务栏较高时，让较长的译文使用剩余高度。
            _trans.TextWrapping = TextWrapping.Wrap;
            _trans.MaxLines = 2;
            _transHost.Measure(limit);
            if (_transHost.DesiredSize.Height + _mainHost.DesiredSize.Height + _pronHost.DesiredSize.Height > height)
            {
                _trans.TextWrapping = TextWrapping.NoWrap;
                _trans.MaxLines = 1;
                _transHost.Measure(limit);
            }
        }
        return availableSize;
    }

    private void Fit(double width, double height)
    {
        _scroll = false;
        if (_multilineMain is not null) _main.Text = _multilineMain;
        _main.TextWrapping = TextWrapping.Wrap;
        _main.TextTrimming = TextTrimming.None;
        _main.MaxLines = 0;
        _main.Visibility = string.IsNullOrWhiteSpace(_main.Text) ? Visibility.Collapsed : Visibility.Visible;
        _trans.TextWrapping = TextWrapping.NoWrap;
        _trans.MaxLines = 1;
        double floor = Math.Min(MinimumMain, _maximum);
        double ceiling = Math.Min(Math.Min(height, width / _textScale), _maximum);
        if (width < floor * _textScale || height < 8)
        {
            _pron.Visibility = _trans.Visibility = _main.Visibility = Visibility.Collapsed;
            return;
        }

        // 先为完整原句争取换行空间；只有原句独占全部高度仍显示不全才横移。
        if (!Fits(floor, width, height, selectTracks: true))
        {
            _scroll = _duration > 0;
            if (_flattenedMain is not null) _main.Text = _flattenedMain;
            _main.TextWrapping = TextWrapping.NoWrap;
            _main.MaxLines = 1;
            _main.TextTrimming = _scroll ? TextTrimming.None : TextTrimming.CharacterEllipsis;
            ceiling = Math.Min(ceiling, 20);
            // 横移后的原句只占一行，重新分配其他轨道。极矮视口最后只尝试缩小主句。
            if (!Fits(floor, width, height, selectTracks: true))
            {
                floor = Math.Min(8, ceiling);
                if (!Fits(floor, width, height, selectTracks: true))
                {
                    _pron.Visibility = _trans.Visibility = _main.Visibility = Visibility.Collapsed;
                    _scroll = false;
                    return;
                }
            }
        }

        // 放大主句时辅助行不会变矮，用刚测出的行高估算上界，保留一档舍入余量。
        if (_mainHost.DesiredSize.Height > 0)
        {
            double room = height;
            if (_trans.Visibility == Visibility.Visible) room -= _transHost.DesiredSize.Height;
            if (_pron.Visibility == Visibility.Visible) room -= _pronHost.DesiredSize.Height;
            double estimate = floor * room / _mainHost.DesiredSize.Height;
            ceiling = Math.Min(ceiling, Math.Ceiling(estimate * 2) / 2 + .5);
        }

        // 半 DIP 为一档，换行与字体回退仍由实际排版决定。
        if (ceiling > floor && Fits(ceiling, width, height)) return;
        while (ceiling - floor >= .5)
        {
            double candidate = floor + Math.Ceiling(ceiling - floor) * .5;
            if (Fits(candidate, width, height)) floor = candidate;
            else ceiling = candidate - .5;
        }
        ApplySizes(floor);
    }

    private bool Fits(double size, double width, double height, bool selectTracks = false)
    {
        if (selectTracks)
        {
            _pron.Visibility = _showPron ? Visibility.Visible : Visibility.Collapsed;
            _trans.Visibility = _showTrans ? Visibility.Visible : Visibility.Collapsed;
        }
        ApplySizes(size);
        var limit = new Size(width, double.PositiveInfinity);
        _mainHost.Measure(_scroll ? new Size(double.PositiveInfinity, double.PositiveInfinity) : limit);
        height -= _mainHost.DesiredSize.Height;
        if (height < 0) return false;

        // 最低字号只测一次原文；按译文、发音顺序分配剩余空间，之后放大时保持相同的轨道。
        if (_trans.Visibility == Visibility.Visible)
        {
            _transHost.Measure(limit);
            height -= _transHost.DesiredSize.Height;
            if (height < 0)
            {
                if (!selectTracks) return false;
                _trans.Visibility = _pron.Visibility = Visibility.Collapsed;
                return true;
            }
        }
        if (_pron.Visibility == Visibility.Visible)
        {
            _pronHost.Measure(limit);
            if (_pronHost.DesiredSize.Height > height)
            {
                if (!selectTracks) return false;
                _pron.Visibility = Visibility.Collapsed;
            }
        }
        return true;
    }

    private void ApplySizes(double size)
    {
        _main.FontSize = size;
        double minimum = Math.Min(size, MinimumAuxiliary);
        if (_trans.Visibility == Visibility.Visible) _trans.FontSize = Math.Max(minimum, size * .75);
        if (_pron.Visibility == Visibility.Visible) _pron.FontSize = Math.Max(minimum, size * .6);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = Math.Max(0, finalSize.Width - 2 * HorizontalInset);
        double y = (finalSize.Height - _pronHost.DesiredSize.Height - _mainHost.DesiredSize.Height - _transHost.DesiredSize.Height) / 2;
        ArrangeRow(_pronHost, finalSize.Width, ref y);
        ArrangeRow(_mainHost, finalSize.Width, ref y);
        ArrangeRow(_transHost, finalSize.Width, ref y);

        _distance = _scroll && _main.Visibility == Visibility.Visible && width > 0
            ? Math.Max(0, _mainHost.DesiredSize.Width - width) : 0;
        if (_distance > 0)
        {
            _viewport.Rect = new Rect(HorizontalInset, 0, width, finalSize.Height);
            Clip = _viewport;
            SetPlaybackTime(_time);
        }
        else
        {
            Clip = null;
            MoveTo(0);
        }
        UpdateTracking();
        return finalSize;
    }

    private static void ArrangeRow(FrameworkElement row, double width, ref double y)
    {
        var size = row.DesiredSize;
        row.Arrange(new Rect(Math.Max(HorizontalInset, (width - size.Width) / 2), y, size.Width, size.Height));
        y += size.Height;
    }
}
