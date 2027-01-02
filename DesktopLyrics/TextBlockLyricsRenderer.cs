using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Text;
using Windows.Foundation;
using Windows.UI.Text;
using WinUIMusicPlayer.Helper.Animations;
using WinUIMusicPlayer.Controls;

namespace WinUIMusicPlayer.DesktopLyrics
{
    /// <summary>
    /// 文本版桌面歌词渲染器：显示当前歌词行（发音 + 主文本 + 翻译），主色文字。
    /// 文字带 Composition 软阴影（本地 CompositionShadow，DropShadow + 字形 AlphaMask），
    /// 双层嵌套叠加——强度与 Win2D 渲染器同一条曲线（DesktopLyricsShadow.SplitStrength：
    /// 内层 min(1,s) + 外层 clamp(s-1,0,1)），颜色为文字色反相；混合背景上黑白二选一
    /// 必有一侧对比度不足，阴影是可读性保底，均匀背景下近乎无感；环境自适应取色仍按
    /// 背景切黑/白文字色（见 DesktopLyricsAdaptiveColor）。
    /// 样式为桌面歌词独立设置（经 <see cref="SetStyle"/> 推送），不跟随主界面歌词设置。
    /// </summary>
    public sealed class TextBlockLyricsRenderer : IDesktopLyricsRenderer
    {
        private readonly Grid _root = new();
        private readonly TaskbarLyricsLayout? _taskbar;
        private bool _switchPending;
        private bool _maskPending;
        private bool _disposed;
        private (TextBlock Pron, TextBlock Main, TextBlock Trans)? _mainPair;
        // 双层阴影包裹：
        // 内层贴文字，外层套在内层外（Content = 内层），两者都用文字字形 AlphaMask；
        // 强度 ≤100%（s ≤ 1）时外层透明度为 0 不参与
        private CompositionShadow? _mainShadowInner;
        private CompositionShadow? _mainShadowOuter;
        private CompositionShadow? _transShadowInner;
        private CompositionShadow? _transShadowOuter;
        private CompositionShadow? _pronShadowInner;
        private CompositionShadow? _pronShadowOuter;

        // 换行动画：最外层阴影包裹（而非 TextBlock 本身）交给同一实例，
        // 文字与两层阴影在同一视觉子树里同步淡入淡出/滑入
        private readonly TextBlockSwitchAnimator _switchAnimator;

        // 当前已呈现的文本，用于过滤无变化更新（样式刷新等）避免无谓的闪烁
        private string _appliedMain = string.Empty;
        private string _appliedTrans = string.Empty;
        private string _appliedPron = string.Empty;
        private bool _appliedTransVisible;
        private bool _appliedPronVisible;

        private List<LyricLine>? _lyrics;
        private int _currentIndex = -1;
        private double _offsetMs;
        private double _trackDuration;
        private long _lastTotalMs;
        private double _fontSize = 36;
        private const double TransOpacity = 0.6;   // 翻译行透明度（与 Canvas 渲染器 SecondaryOpacity 一致）
        private FontFamily? _fontFamily;
        private SolidColorBrush? _mainBrush;
        private int _fontWeight = 400;
        private bool _showTranslation = true;
        private bool _showPronunciation = true;
        // 阴影强度（0–2，= 滑块百分比 / 50）：内层透明度 = min(1,s)，外层 = clamp(s-1,0,1)；
        // 0 = 关闭（跳过 mask 维护，两层不透明度归零不画）
        private double _shadowStrength = 1.0;
        // 缓存委托：mask 刷新每次都要 TryEnqueue，方法组转换会每次分配一个新委托
        private readonly DispatcherQueueHandler _applyMasksHandler;

        public TextBlockLyricsRenderer() : this(false) { }

        internal TextBlockLyricsRenderer(bool taskbar)
        {
            _applyMasksHandler = ApplyMasks;
            var pair = BuildRows();
            _mainPair = pair;
            if (taskbar)
            {
                _taskbar = new TaskbarLyricsLayout(pair.Main, _mainShadowOuter!, pair.Pron, _pronShadowOuter!,
                    pair.Trans, _transShadowOuter!);
                _root.Children.Add(_taskbar);
            }
            else
            {
                var panel = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                panel.Children.Add(_pronShadowOuter);
                panel.Children.Add(_mainShadowOuter);
                panel.Children.Add(_transShadowOuter);
                _root.Children.Add(panel);
            }

            _switchAnimator = new TextBlockSwitchAnimator(
                new FrameworkElement[] { _pronShadowOuter!, _mainShadowOuter!, _transShadowOuter! })
            {
                // 新行自下而上轻微滑入，与淡入合成换行动效
                SlideInDistance = taskbar ? 0 : 8,
            };
        }

        public UIElement Content => _root;

        /// <summary>最近一次实际绘制的文本区域（元素坐标 DIP）：主文本边界，翻译行可见则合并。
        /// 纯 UI 线程按需计算（窗口取色轮询时调用），无需布局事件钩子；
        /// 无文本或尚未完成布局时返回 null（窗口回退窗口环带采样）。</summary>
        public Rect? LastTextBounds
        {
            get
            {
                if (_mainPair is not { } pair || _root.XamlRoot is null) return null;
                if (pair.Main.Visibility != Visibility.Visible || pair.Main.ActualWidth <= 1 || pair.Main.ActualHeight <= 1) return null;
                var bounds = pair.Main.TransformToVisual(null)
                    .TransformBounds(new Rect(0, 0, pair.Main.ActualWidth, pair.Main.ActualHeight));
                if (pair.Trans.Visibility == Visibility.Visible && pair.Trans.ActualWidth > 1)
                {
                    var translation = pair.Trans.TransformToVisual(null)
                        .TransformBounds(new Rect(0, 0, pair.Trans.ActualWidth, pair.Trans.ActualHeight));
                    bounds.Union(translation);
                }
                if (pair.Pron.Visibility == Visibility.Visible && pair.Pron.ActualWidth > 1)
                {
                    var pronunciation = pair.Pron.TransformToVisual(null)
                        .TransformBounds(new Rect(0, 0, pair.Pron.ActualWidth, pair.Pron.ActualHeight));
                    bounds.Union(pronunciation);
                }
                if (_taskbar?.Clip is RectangleGeometry clip)
                    bounds.Intersect(_taskbar.TransformToVisual(null).TransformBounds(clip.Rect));
                return bounds;
            }
        }

        public void SetStyle(DesktopLyricsStyle style)
        {
            bool fontChanged = _taskbar is null || _fontSize != style.FontSize || _fontWeight != style.FontWeight ||
                !string.Equals(_fontFamily?.Source ?? "", style.FontFamily, StringComparison.Ordinal);
            bool tracksChanged = _showTranslation != style.ShowTranslation || _showPronunciation != style.ShowPronunciation;
            _fontSize = Math.Clamp(style.FontSize, 8, 300);
            if (fontChanged) _fontFamily = string.IsNullOrEmpty(style.FontFamily) ? null : new FontFamily(style.FontFamily);
            _mainBrush = new SolidColorBrush(style.Color);
            _fontWeight = Math.Clamp(style.FontWeight, 100, 900);
            _showTranslation = style.ShowTranslation;
            _showPronunciation = style.ShowPronunciation;
            _shadowStrength = Math.Clamp(style.ShadowAmount, 0, 100) / 50.0;
            if (fontChanged) ApplyFont();
            ApplyColor();
            if (_taskbar is null || tracksChanged) UpdateText();
            RefreshShadowMask();   // 字体/字号变化而文本未变时 UpdateText 会早退，mask 需单独刷新
        }

        public void SetLyrics(IList<LyricLine>? lyrics) => SetLyrics(lyrics, 0);

        internal void SetLyrics(IList<LyricLine>? lyrics, double trackDuration)
        {
            _trackDuration = trackDuration;
            _lyrics = lyrics as List<LyricLine> ?? (lyrics is null ? null : [.. lyrics]);
            // 行号只在同一份歌词内可复用。空歌词或首句前的 -1 也必须撤销上一首待切换的文字。
            _currentIndex = FindCurrentLineIndex(_lastTotalMs - _offsetMs);
            UpdateText();
        }

        public void SetPlaybackTime(long totalMs)
        {
            _lastTotalMs = totalMs;
            ApplyCurrentLine(totalMs - _offsetMs);
        }

        public void SetOffset(double offsetMs)
        {
            if (Math.Abs(_offsetMs - offsetMs) < 0.5) return;
            _offsetMs = offsetMs;
            ApplyCurrentLine(_lastTotalMs - _offsetMs);
            if (!_switchPending) UpdateTiming();
        }

        internal void SetTrackDuration(double milliseconds)
        {
            _trackDuration = milliseconds;
            if (!_switchPending) UpdateTiming();
        }

        public void SetSuspended(bool suspended)
        {
            if (_disposed) return;
            _taskbar?.SetSuspended(suspended);
            _switchAnimator.IsEnabled = !suspended;
            if (suspended) _switchAnimator.CompletePending();
        }

        public void SetIsPlaying(bool isPlaying) => _taskbar?.SetPlaying(isPlaying);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _taskbar?.SetSuspended(true);
            if (_mainPair is { } pair)
            {
                pair.Main.SizeChanged -= OnTextSizeChanged;
                pair.Trans.SizeChanged -= OnTextSizeChanged;
                pair.Pron.SizeChanged -= OnTextSizeChanged;
            }
            _switchAnimator.Cancel();
        }

        private (TextBlock Pron, TextBlock Main, TextBlock Trans) BuildRows()
        {
            // HorizontalAlignment.Center 让元素宽度贴住文字本身：字形 AlphaMask 与
            // 阴影 SpriteVisual（按 Content 实际尺寸布置）几何完全重合，杜绝
            // mask 拉伸/对齐歧义造成的阴影错位（此前翻译行阴影左偏即源于此）
            var pron = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                FontSize = _fontSize * 0.6,
                Opacity = TransOpacity,
                Foreground = _mainBrush ?? new SolidColorBrush(Colors.White),
                Visibility = Visibility.Collapsed,
            };
            var main = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                FontSize = _fontSize,
                Foreground = _mainBrush ?? new SolidColorBrush(Colors.White),
            };
            var trans = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                FontSize = _fontSize * 0.75,
                Opacity = TransOpacity,
                Foreground = _mainBrush ?? new SolidColorBrush(Colors.White),
                Visibility = Visibility.Collapsed,
            };
            // 双层阴影包裹（内层套文字，外层套内层）：移植的默认模板为
            // Grid{阴影Border + Content}，影子 SpriteVisual 挂在文字后方的 Border 上，
            // 字形 mask 见 RefreshShadowMask；强度 >50% 时外层以剩余强度叠加
            _mainShadowInner = CreateTextShadow(main);
            _mainShadowOuter = CreateTextShadow(_mainShadowInner);
            _transShadowInner = CreateTextShadow(trans);
            _transShadowOuter = CreateTextShadow(_transShadowInner);
            _pronShadowInner = CreateTextShadow(pron);
            _pronShadowOuter = CreateTextShadow(_pronShadowInner);

            // 包裹层自身也要贴住内容宽度（内外两层都要）：SpriteVisual 固定在 Control 原点，
            // 而包裹层在 StackPanel 里默认被拉伸到面板宽度（= 较宽的主行宽度），居中的窄
            // 翻译行内容相对原点偏右，阴影整体左偏 (Control宽-内容宽)/2——翻译行阴影左偏
            // 的根因。CompositionShadow 只同步阴影尺寸不同步偏移，按"内容撑满 Control"设计，必须贴住。
            _mainShadowInner.HorizontalAlignment = HorizontalAlignment.Center;
            _mainShadowOuter.HorizontalAlignment = HorizontalAlignment.Center;
            _transShadowInner.HorizontalAlignment = HorizontalAlignment.Center;
            _transShadowOuter.HorizontalAlignment = HorizontalAlignment.Center;
            _pronShadowInner.HorizontalAlignment = HorizontalAlignment.Center;
            _pronShadowOuter.HorizontalAlignment = HorizontalAlignment.Center;

            // 布局尺寸变化（换字/字体/换行）后重取 mask，阴影形状不滞后
            main.SizeChanged += OnTextSizeChanged;
            trans.SizeChanged += OnTextSizeChanged;
            pron.SizeChanged += OnTextSizeChanged;

            return (pron, main, trans);
        }

        private void OnTextSizeChanged(object sender, SizeChangedEventArgs args) => RefreshShadowMask();

        private static CompositionShadow CreateTextShadow(FrameworkElement content)
        {
            // 零偏移光晕式阴影：保可读性且不喧宾夺主；颜色/强度随用户设置（见 ApplyColor）
            return new CompositionShadow
            {
                Content = content,
                BlurRadius = DesktopLyricsShadow.BlurRadius,
                OffsetX = 0,
                OffsetY = 0,
                Color = Colors.Black,
            };
        }

        /// <summary>重取四个字形 AlphaMask（主/翻译 × 内/外层）。文档不保证 GetAlphaMask
        /// 返回的 brush 随文本/字体变化自动更新，换字与样式变化后需显式刷新。
        /// 外层的 Content 不是 TextBlock，CompositionShadow 的自动 mask 对它退化为矩形阴影，
        /// 必须手动喂与内层相同的字形 mask。先同步兜底一次，再推到低优先级队列——
        /// 让新文本先完成一次布局后取正确几何，避免阴影形状滞后一拍。
        /// 阴影关闭（强度 0）时跳过 mask 维护。</summary>
        private void RefreshShadowMask()
        {
            if (_disposed || _mainShadowInner is null || _mainShadowOuter is null ||
                _transShadowInner is null || _transShadowOuter is null ||
                _pronShadowInner is null || _pronShadowOuter is null ||
                _shadowStrength <= 0) return;
            // 动态调整字号会同时触发多行 SizeChanged，合并到同一轮布局后的刷新。
            if (_taskbar is not null && _maskPending) return;
            ApplyMasks();
            _maskPending = _root.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, _applyMasksHandler);
        }

        private void ApplyMasks()
        {
            _maskPending = false;
            if (_disposed || _mainPair is not { } pair ||
                _mainShadowInner is null || _mainShadowOuter is null ||
                _transShadowInner is null || _transShadowOuter is null ||
                _pronShadowInner is null || _pronShadowOuter is null) return;
            var mainMask = pair.Main.GetAlphaMask();
            _mainShadowInner.Mask = mainMask;
            _mainShadowOuter.Mask = mainMask;
            var transMask = pair.Trans.GetAlphaMask();
            _transShadowInner.Mask = transMask;
            _transShadowOuter.Mask = transMask;
            var pronMask = pair.Pron.GetAlphaMask();
            _pronShadowInner.Mask = pronMask;
            _pronShadowOuter.Mask = pronMask;
        }

        private void ApplyCurrentLine(double effectiveMs)
        {
            int newIndex = FindCurrentLineIndex(effectiveMs);
            if (newIndex == _currentIndex)
            {
                if (!_switchPending) _taskbar?.SetPlaybackTime(effectiveMs);
                return;
            }
            _currentIndex = newIndex;
            UpdateText();
        }

        private void UpdateTiming()
        {
            if (_taskbar is null || _lyrics is null || _currentIndex < 0 || _currentIndex >= _lyrics.Count) return;
            var line = _lyrics[_currentIndex];
            double end = line.EndMs;
            if (_currentIndex + 1 < _lyrics.Count)
            {
                double next = _lyrics[_currentIndex + 1].StartMs;
                if (next > line.StartMs && (!(end > line.StartMs) || next < end)) end = next;
            }
            // 普通末句的投影可能是未知曲长时的临时值。显式行尾只裁短，不能延长。
            if (_trackDuration > 0 && double.IsFinite(_trackDuration))
            {
                double trackEnd = _trackDuration - _offsetMs;
                end = line.UsesTrackEnd ? trackEnd : Math.Min(end, trackEnd);
            }
            _taskbar.SetTiming(line.StartMs, end, _lastTotalMs - _offsetMs, _offsetMs);
        }

        private void UpdateText()
        {
            if (_disposed) return;
            string main = string.Empty;
            string trans = string.Empty;
            string pron = string.Empty;
            if (_lyrics is not null && _currentIndex >= 0 && _currentIndex < _lyrics.Count)
            {
                var line = _lyrics[_currentIndex];
                main = ConcatWords(line.Words);
                trans = line.TransLateText ?? string.Empty;
                pron = line.PronunciationText ?? string.Empty;
            }

            bool transVisible = _showTranslation && (_taskbar is null ? trans.Length > 0 : !string.IsNullOrWhiteSpace(trans));
            bool pronVisible = _showPronunciation && (_taskbar is null ? pron.Length > 0 : !string.IsNullOrWhiteSpace(pron));
            if (main == _appliedMain && trans == _appliedTrans && pron == _appliedPron &&
                transVisible == _appliedTransVisible && pronVisible == _appliedPronVisible)
            {
                if (!_switchPending) UpdateTiming();
                return;
            }

            // 上一行有内容才做退场淡出（首行/从空到有直接淡入即可）
            bool fadeOutFirst = _appliedMain.Length > 0;
            _appliedMain = main;
            _appliedTrans = trans;
            _appliedPron = pron;
            _appliedTransVisible = transVisible;
            _appliedPronVisible = pronVisible;

            _switchPending = true;
            _switchAnimator.Switch(() =>
            {
                if (_disposed || _mainPair is not { } pair || _appliedMain != main || _appliedTrans != trans || _appliedPron != pron)
                    return;
                _switchPending = false;
                pair.Main.Text = main;
                pair.Trans.Text = _taskbar is null ? trans : trans.ReplaceLineEndings(" ");
                pair.Pron.Text = _taskbar is null ? pron : pron.ReplaceLineEndings(" ");
                if (_taskbar is not null)
                {
                    _taskbar.SetTracks(main, pronVisible, transVisible);
                    UpdateTiming();
                }
                else
                {
                    pair.Trans.Visibility = transVisible ? Visibility.Visible : Visibility.Collapsed;
                    pair.Pron.Visibility = pronVisible ? Visibility.Visible : Visibility.Collapsed;
                }
                RefreshShadowMask();
            }, fadeOutFirst);
        }

        private void ApplyFont()
        {
            if (_mainPair is not { } pair) return;
            var fontWeight = new FontWeight { Weight = (ushort)_fontWeight };
            if (_taskbar is not null)
                _taskbar.SetFont(_fontSize);
            else
            {
                pair.Main.FontSize = _fontSize;
                pair.Trans.FontSize = _fontSize * 0.75;
                pair.Pron.FontSize = _fontSize * 0.6;
            }
            pair.Main.FontWeight = fontWeight;
            pair.Trans.FontWeight = fontWeight;
            pair.Pron.FontWeight = fontWeight;
            if (_fontFamily is not null)
            {
                pair.Main.FontFamily = _fontFamily;
                pair.Trans.FontFamily = _fontFamily;
                pair.Pron.FontFamily = _fontFamily;
            }
        }

        private void ApplyColor()
        {
            if (_mainPair is not { } pair || _mainBrush is null) return;
            pair.Main.Foreground = _mainBrush;
            pair.Trans.Foreground = _mainBrush;
            pair.Pron.Foreground = _mainBrush;

            // 阴影色跟随文字色反相；两层透明度公式与 Win2D 渲染器同源
            // （DesktopLyricsShadow.SplitStrength）：内层 = min(1,s)，外层 = clamp(s-1,0,1)
            var color = DesktopLyricsShadow.Invert(_mainBrush.Color);
            float innerOpacity = (float)Math.Min(1.0, _shadowStrength);
            float outerOpacity = (float)Math.Clamp(_shadowStrength - 1.0, 0.0, 1.0);
            ApplyShadowLayer(_mainShadowInner, _mainShadowOuter, color, innerOpacity, outerOpacity);
            ApplyShadowLayer(_transShadowInner, _transShadowOuter, color, innerOpacity, outerOpacity);
            ApplyShadowLayer(_pronShadowInner, _pronShadowOuter, color, innerOpacity, outerOpacity);
        }

        private static void ApplyShadowLayer(
            CompositionShadow? inner,
            CompositionShadow? outer,
            Windows.UI.Color color,
            float innerOpacity,
            float outerOpacity)
        {
            if (inner is null || outer is null) return;
            inner.Color = color;
            inner.ShadowOpacity = innerOpacity;
            outer.Color = color;
            outer.ShadowOpacity = outerOpacity;
        }

        private int FindCurrentLineIndex(double effectiveMs)
        {
            var lyrics = _lyrics;
            if (lyrics is null || lyrics.Count == 0) return -1;

            int lo = 0, hi = lyrics.Count - 1;
            int matched = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                if (lyrics[mid].StartMs <= effectiveMs)
                {
                    matched = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return matched;
        }

        private static string ConcatWords(IList<LyricWord> words)
        {
            if (words.Count == 0) return string.Empty;
            if (words.Count == 1) return words[0].Word ?? string.Empty;
            var sb = new StringBuilder(words.Count * 6);
            foreach (var w in words)
            {
                if (!string.IsNullOrEmpty(w.Word))
                    sb.Append(w.Word);
            }
            return sb.ToString();
        }
    }
}
