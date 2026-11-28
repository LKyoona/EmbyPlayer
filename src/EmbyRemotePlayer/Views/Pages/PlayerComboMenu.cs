using System.Windows;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// 播放器下拉菜单的附加属性：给每个选择器按钮挂一个菜单标题
/// （如「音轨」「字幕」「播放速度」「媒体版本」），由菜单弹出层顶部展示。
/// </summary>
public static class PlayerComboMenu
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.RegisterAttached(
        "Header", typeof(string), typeof(PlayerComboMenu), new PropertyMetadata(string.Empty));

    public static string GetHeader(DependencyObject obj) => (string)obj.GetValue(HeaderProperty);
    public static void SetHeader(DependencyObject obj, string value) => obj.SetValue(HeaderProperty, value);
}

public static class PlayerComboMenuIcon
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
        "Icon", typeof(string), typeof(PlayerComboMenuIcon), new PropertyMetadata(default(string)));

    public static string? GetIcon(DependencyObject obj) => (string?)obj.GetValue(IconProperty);
    public static void SetIcon(DependencyObject obj, string? value) => obj.SetValue(IconProperty, value);
}
