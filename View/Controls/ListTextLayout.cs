using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System;
using System.Diagnostics;
using Windows.Foundation;

namespace WinUIMusicPlayer.View.Controls;

internal interface IListTextLayoutOwner
{
    void ReleaseTextLayout();
}

internal static class ListTextLayout
{
    // 仅在列表永久退役、清空 ItemsSource 前调用。临时卸载和虚拟化回收仍会复用这些布局。
    internal static void Release(ListViewBase list)
    {
        try
        {
            ReleaseRealizedItems(list);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // 退出时布局系统可能已关闭，不能阻断宿主解绑和其他页签的清理。
            Trace.TraceWarning("释放列表文本布局失败：{0}", error);
        }
    }

    private static void ReleaseRealizedItems(ListViewBase list)
    {
        if (list.ItemsPanelRoot is not { } panel) return;

        foreach (var child in panel.Children)
        {
            if (child is not SelectorItem item) continue;
            var root = item.ContentTemplateRoot;
            if (root is IListTextLayoutOwner row)
                row.ReleaseTextLayout();
            else if (root is Grid grid)
            {
                // 分组卡片和歌单行的模板比普通曲目行多一层 Grid。只访问已创建的直接子项。
                foreach (var element in grid.Children)
                    if (element is IListTextLayoutOwner owner)
                        owner.ReleaseTextLayout();
            }
        }
    }

    internal static void Clear(TextBlock? text)
    {
        if (text is null || text.IsLoaded) return;
        // 改写 Text 只会使排版失效。离树后没有下一轮布局，单独测量空文本以释放旧的 DirectWrite 布局。
        text.Text = string.Empty;
        text.Measure(new Size(0, 0));
    }
}
