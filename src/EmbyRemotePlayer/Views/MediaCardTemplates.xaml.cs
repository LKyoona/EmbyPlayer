using System.Windows;

namespace EmbyRemotePlayer.Views;

/// <summary>
/// MediaCardTemplates 资源字典的代码后置。
/// 卡片模板必须携带事件处理器，而合并字典无法绑定窗口后置代码 ——
/// 因此字典声明 x:Class，事件在本类实例上触发，再经由 <see cref="Window.GetWindow"/>
/// 回到壳窗口（MainWindow）统一路由（浏览下钻 / 详情打开 / 悬停预热）。
/// </summary>
public partial class MediaCardTemplates : ResourceDictionary
{
    private void Card_Click(object sender, RoutedEventArgs e)
    {
        if (sender as FrameworkElement is not { Tag: ViewModels.MediaCardViewModel card }) return;
        (Window.GetWindow((DependencyObject)sender) as MainWindow)?.HandleCardClickAsync(card);
    }

    private void Card_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender as FrameworkElement is not { Tag: ViewModels.MediaCardViewModel card }) return;
        (Window.GetWindow((DependencyObject)sender) as MainWindow)?.HandleCardHoverAsync(sender as FrameworkElement, card);
    }
}
