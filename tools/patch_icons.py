import io

# ── 1. 音轨均衡器图标 ──
p = 'Themes/Geometry.xaml'
s = io.open(p, encoding='utf-8-sig').read()
needle = '<StreamGeometry x:Key="GeoCheck">'
assert needle in s
s = s.replace(needle, '''    <StreamGeometry x:Key="PlayerAudioTrack">M 4,9 L 4,15 M 9,6 L 9,18 M 14,3 L 14,21 M 19,8 L 19,16</StreamGeometry>
''' + needle, 1)
io.open(p, 'w', encoding='utf-8-sig', newline='').write(s)
print('geo ok')

# ── 2. 资源键 → Geometry 转换器 ──
p = 'Views/Pages/ResourceKeyConverter.cs'
s = '''using System.Globalization;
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
'''
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('converter ok')

# ── 3. PlayerComboMenu 增加 Icon 附加属性 ──
p = 'Views/Pages/PlayerComboMenu.cs'
s = io.open(p, encoding='utf-8').read()
s += '''
public static class PlayerComboMenuIcon
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
        "Icon", typeof(string), typeof(PlayerComboMenuIcon), new PropertyMetadata(default(string)));

    public static string? GetIcon(DependencyObject obj) => (string?)obj.GetValue(IconProperty);
    public static void SetIcon(DependencyObject obj, string? value) => obj.SetValue(IconProperty, value);
}
'''
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('attached ok')

# ── 4. PlayerControls：转换器资源 + 图标化 Toggle 模板 ──
p = 'Themes/PlayerControls.xaml'
s = io.open(p, encoding='utf-8-sig').read()

old = 'xmlns:pc="clr-namespace:EmbyRemotePlayer.Views.Pages">'
assert old in s
s = s.replace(old, '''xmlns:pc="clr-namespace:EmbyRemotePlayer.Views.Pages"
                    xmlns:conv="clr-namespace:EmbyRemotePlayer.Converters">''', 1)

old = '<ResourceDictionary xmlns='
idx = s.index(old)
end = s.index('>', idx) + 1
# 在根开标签后插入转换器资源
s = s[:end] + '''

    <pc:ResourceKeyConverter x:Key="ResourceKeyToGeometry"/>
''' + s[end:]

old = '''                                    <Border x:Name="HitArea" Background="Transparent" CornerRadius="17" BorderThickness="0" Padding="12,0" SnapsToDevicePixels="True">
                                        <TextBlock x:Name="GlyphText" Text="{TemplateBinding Tag}" Foreground="#F5FFFFFF"
                                                   FontSize="{Binding FontSize, RelativeSource={RelativeSource AncestorType=ComboBox}}"
                                                   FontWeight="SemiBold" HorizontalAlignment="Center" VerticalAlignment="Center"
                                                   TextOptions.TextFormattingMode="Display" TextOptions.TextRenderingMode="Grayscale" TextOptions.TextHintingMode="Fixed"/>
                                    </Border>
                                    <ControlTemplate.Triggers>'''
assert old in s, 'toggle template not found'
new = '''                                    <Border x:Name="HitArea" Background="Transparent" CornerRadius="17" BorderThickness="0" Padding="12,0" SnapsToDevicePixels="True">
                                        <Grid>
                                            <Path x:Name="IconGlyph" Width="17" Height="17" Stretch="Uniform" Fill="#F5FFFFFF"
                                                  Stroke="#F5FFFFFF" StrokeThickness="1.6" StrokeStartLineCap="Round" StrokeEndLineCap="Round"
                                                  Data="{Binding Path=(pc:PlayerComboMenuIcon.Icon), RelativeSource={RelativeSource TemplatedParent}, Converter={StaticResource ResourceKeyToGeometry}}"
                                                  HorizontalAlignment="Center" VerticalAlignment="Center" Visibility="Collapsed"/>
                                            <TextBlock x:Name="GlyphText" Text="{TemplateBinding Tag}" Foreground="#F5FFFFFF"
                                                       FontSize="{Binding FontSize, RelativeSource={RelativeSource AncestorType=ComboBox}}"
                                                       FontWeight="SemiBold" HorizontalAlignment="Center" VerticalAlignment="Center"
                                                       TextOptions.TextFormattingMode="Display" TextOptions.TextRenderingMode="Grayscale" TextOptions.TextHintingMode="Fixed"/>
                                        </Grid>
                                    </Border>
                                    <ControlTemplate.Triggers>
                                        <DataTrigger Binding="{Binding Path=(pc:PlayerComboMenuIcon.Icon), RelativeSource={RelativeSource TemplatedParent}, Converter={StaticResource ResourceKeyToGeometry}}" Value="{x:Null}">
                                            <Setter TargetName="IconGlyph" Property="Visibility" Value="Collapsed"/>
                                            <Setter TargetName="GlyphText" Property="Visibility" Value="Visible"/>
                                        </DataTrigger>'''
s = s.replace(old, new)
io.open(p, 'w', encoding='utf-8-sig', newline='').write(s)
print('playercontrols ok')

# ── 5. PlayerPage：音轨/字幕/版本换图标 ──
p = 'Views/Pages/PlayerPage.xaml'
s = io.open(p, encoding='utf-8').read()
s = s.replace('<ComboBox x:Name="AudioTracksComboBox" Tag="音轨" pc:PlayerComboMenu.Header="音轨"',
              '<ComboBox x:Name="AudioTracksComboBox" Tag="音轨" pc:PlayerComboMenuIcon.Icon="PlayerAudioTrack" pc:PlayerComboMenu.Header="音轨"')
s = s.replace('<ComboBox x:Name="SubtitleTracksComboBox" Tag="字幕" pc:PlayerComboMenu.Header="字幕"',
              '<ComboBox x:Name="SubtitleTracksComboBox" Tag="字幕" pc:PlayerComboMenuIcon.Icon="GeoSubtitles" pc:PlayerComboMenu.Header="字幕"')
s = s.replace('<ComboBox x:Name="MediaVersionsComboBox" Tag="版本" pc:PlayerComboMenu.Header="媒体版本"',
              '<ComboBox x:Name="MediaVersionsComboBox" Tag="版本" pc:PlayerComboMenuIcon.Icon="GeoPlaylist" pc:PlayerComboMenu.Header="媒体版本"')
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('combos ok')

# ── 6. 详情页：链接按钮收窄 + 工作室/地区弱化 ──
p = 'Views/Pages/DetailPage.xaml'
s = io.open(p, encoding='utf-8').read()
s = s.replace('<Button Content="{Binding Name}" Tag="{Binding Url}" Style="{StaticResource SecondaryButton}" Click="ExternalLink_Click" Padding="16,8" Margin="0,0,9,9" MinHeight="38"/>',
              '<Button Content="{Binding Name}" Tag="{Binding Url}" Style="{StaticResource SecondaryButton}" Click="ExternalLink_Click" Padding="12,6" Margin="0,0,8,8" MinHeight="34" FontSize="12.5"/>')
s = s.replace('<TextBlock x:Name="DetailStudiosText" Foreground="White" FontSize="14" LineHeight="24"/>',
              '<TextBlock x:Name="DetailStudiosText" Foreground="#FFB6C2CE" FontSize="13" LineHeight="22"/>')
s = s.replace('<TextBlock x:Name="DetailLocationsText" Foreground="White" FontSize="14" LineHeight="24"/>',
              '<TextBlock x:Name="DetailLocationsText" Foreground="#FFB6C2CE" FontSize="13" LineHeight="22"/>')
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('detail links ok')
