using System.Globalization;
using System.Windows.Data;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>字符串资源键 → 应用级资源对象（用于在模板里按附加属性动态取图标几何）。</summary>
public sealed class ResourceKeyConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string key ? System.Windows.Application.Current?.TryFindResource(key) : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => System.Windows.DependencyProperty.UnsetValue;
}
