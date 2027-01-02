using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Diagnostics;
using Windows.Foundation;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.View.Controls;

// 保留 Grid 模板根供网格悬停、封面动画和列表退役逻辑共同使用。
public sealed partial class PlaylistOverviewItem : Grid, IListTextLayoutOwner
{
    private static readonly RoutedEventHandler Retired = OnRetired;
    private bool _retiring;

    // 主动清源后旧模板不再归列表管理，页面最终 Release 时已无法从面板找到它。
    // 只给这一批根节点挂一次卸载回调，普通滚动、容器回收和临时卸载均不挂接。
    internal void Retire()
    {
        if (_retiring) return;
        if (!IsLoaded)
        {
            ReleaseTextLayout();
            return;
        }
        _retiring = true;
        Unloaded += Retired;
    }

    internal void CancelRetirement()
    {
        if (!_retiring) return;
        Unloaded -= Retired;
        _retiring = false;
    }

    private static void OnRetired(object sender, RoutedEventArgs args)
    {
        var root = (PlaylistOverviewItem)sender;
        if (!root._retiring) return;
        root.CancelRetirement();
        if (!root.IsLoaded) root.ReleaseTextLayout();
    }

    void IListTextLayoutOwner.ReleaseTextLayout() => ReleaseTextLayout();

    private void ReleaseTextLayout()
    {
        try
        {
            ListTextLayout.Clear(FindName("TitleText") as TextBlock);
            ListTextLayout.Clear(FindName("SongCountText") as TextBlock);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Trace.TraceWarning("释放播放列表文本布局失败：{0}", error);
        }
    }

    public static string SongCountLabel(int count) => string.Format(ToolUtils.GetString("AlbumCardSongCount"), count);
}

// 左右操作区由外层 Grid 先测量。这里按数量的实际译文宽度和文字高度给名称留出可读空间。
public sealed partial class PlaylistCaptionPanel : Panel
{
    private const double Gap = 12;
    private bool _stacked;

    protected override Size MeasureOverride(Size availableSize)
    {
        var name = Children[0];
        var count = Children[1];
        count.Measure(availableSize);
        double reserved = Gap + count.DesiredSize.Width;
        _stacked = availableSize.Width - reserved < Math.Max(100, count.DesiredSize.Height * 6);
        name.Measure(new Size(_stacked ? availableSize.Width : availableSize.Width - reserved, availableSize.Height));
        return _stacked
            ? new Size(Math.Max(name.DesiredSize.Width, count.DesiredSize.Width), name.DesiredSize.Height + count.DesiredSize.Height)
            : new Size(name.DesiredSize.Width + reserved, Math.Max(name.DesiredSize.Height, count.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var name = Children[0];
        var count = Children[1];
        double countWidth = Math.Min(count.DesiredSize.Width, finalSize.Width);
        if (_stacked)
        {
            name.Arrange(new Rect(0, 0, finalSize.Width, name.DesiredSize.Height));
            count.Arrange(new Rect(0, name.DesiredSize.Height, finalSize.Width, count.DesiredSize.Height));
        }
        else
        {
            name.Arrange(new Rect(0, 0, Math.Max(0, finalSize.Width - countWidth - Gap), finalSize.Height));
            count.Arrange(new Rect(finalSize.Width - countWidth, 0, countWidth, finalSize.Height));
        }
        return finalSize;
    }
}

// 展开时 WinUI 会把所选内容移入弹层。只为内容区预留最宽的译文，箭头和内边距仍由系统模板测量。
public sealed partial class PlaylistSortComboBox : ComboBox
{
    private readonly TextBlock _labels = new();

    protected override Size MeasureOverride(Size availableSize)
    {
        if (GetTemplateChild("ContentPresenter") is ContentPresenter presenter)
        {
            // 四个选项为一次性本地化绑定。用一个不换行的多行文本块测量，字体和系统缩放随控件更新。
            if (_labels.Text.Length == 0 && Items.Count > 0)
            {
                var labels = new string[Items.Count];
                for (int i = 0; i < labels.Length; i++)
                    labels[i] = (string)((ComboBoxItem)Items[i]).Content;
                _labels.Text = string.Join('\n', labels);
            }
            _labels.FontFamily = FontFamily;
            _labels.FontSize = FontSize;
            _labels.FontStyle = FontStyle;
            _labels.FontWeight = FontWeight;
            _labels.FontStretch = FontStretch;
            _labels.CharacterSpacing = CharacterSpacing;
            _labels.IsTextScaleFactorEnabled = IsTextScaleFactorEnabled;
            _labels.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double width = _labels.DesiredSize.Width;
            if (presenter.MinWidth != width) presenter.MinWidth = width;
        }
        return base.MeasureOverride(availableSize);
    }
}
