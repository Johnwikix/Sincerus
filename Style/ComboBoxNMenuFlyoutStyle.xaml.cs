using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace WinUIMusicPlayer;

public sealed partial class ComboBoxNMenuFlyoutStyle : ResourceDictionary
{
    public ComboBoxNMenuFlyoutStyle() => InitializeComponent();

    private void AcceleratorTextLoaded(object sender, RoutedEventArgs args)
    {
        // 模板初次加载时 TemplateSettings 可能为空，菜单重新打开时也可能换成新对象。
        // 等本次布局完成后再从当前菜单项取列宽，不在模板子元素上保留对父控件的引用。
        if (sender is not TextBlock text) return;
        text.DispatcherQueue.TryEnqueue(() =>
        {
            if (!text.IsLoaded) return;
            for (DependencyObject? parent = VisualTreeHelper.GetParent(text); parent is not null;
                parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is not MenuFlyoutItem item) continue;
                text.MinWidth = item.TemplateSettings?.KeyboardAcceleratorTextMinWidth ?? 0;
                break;
            }
        });
    }
}
