import io, re

# ── 1. 齿轮图标 ──
p = 'Themes/Geometry.xaml'
s = io.open(p, encoding='utf-8-sig').read()
needle = '<StreamGeometry x:Key="GeoCheck">'
if 'PlayerSettings' not in s:
    gear = 'M19.14,12.94 C19.18,12.64 19.2,12.32 19.2,12 C19.2,11.68 19.18,11.36 19.13,11.06 L21.16,9.48 C21.34,9.34 21.39,9.08 21.27,8.87 L19.35,5.55 C19.23,5.33 18.98,5.26 18.76,5.33 L16.37,6.29 C15.87,5.91 15.33,5.59 14.74,5.35 L14.38,2.81 C14.34,2.57 14.14,2.4 13.9,2.4 L10.06,2.4 C9.82,2.4 9.63,2.57 9.59,2.81 L9.23,5.35 C8.64,5.59 8.1,5.92 7.61,6.29 L5.22,5.33 C5,5.25 4.75,5.33 4.63,5.55 L2.71,8.87 C2.59,9.08 2.63,9.34 2.83,9.48 L4.86,11.06 C4.81,11.36 4.77,11.68 4.77,12 C4.77,12.32 4.79,12.64 4.84,12.94 L2.81,14.52 C2.63,14.66 2.58,14.92 2.7,15.13 L4.62,18.45 C4.74,18.67 4.99,18.74 5.21,18.67 L7.6,17.71 C8.1,18.09 8.64,18.41 9.23,18.65 L9.59,21.19 C9.63,21.43 9.82,21.6 10.06,21.6 L13.9,21.6 C14.14,21.6 14.34,21.43 14.38,21.19 L14.74,18.65 C15.33,18.41 15.87,18.09 16.36,17.71 L18.75,18.67 C18.97,18.75 19.22,18.67 19.34,18.45 L21.26,15.13 C21.38,14.92 21.33,14.66 21.13,14.52 L19.14,12.94 Z M12,15.6 C10.02,15.6 8.4,13.98 8.4,12 C8.4,10.02 10.02,8.4 12,8.4 C13.98,8.4 15.6,10.02 15.6,12 C15.6,13.98 13.98,15.6 12,15.6 Z'
    s = s.replace(needle, '    <StreamGeometry x:Key="PlayerSettings">' + gear + '</StreamGeometry>\n' + needle, 1)
    io.open(p, 'w', encoding='utf-8-sig', newline='').write(s)
print('gear ok')

# ── 2. PlayerPage.xaml：四个 ComboBox 收起 + 设置中心按钮/面板 ──
p = 'Views/Pages/PlayerPage.xaml'
s = io.open(p, encoding='utf-8').read()

for combo in ['AudioTracksComboBox', 'SubtitleTracksComboBox', 'MediaVersionsComboBox']:
    pat = re.compile(r'(<ComboBox x:Name="' + combo + r'")')
    s, n = pat.subn(r'\1 Visibility="Collapsed"', s, count=1)
    assert n == 1, combo

old = '                            <Button x:Name="EpisodeButton"'
assert old in s, 'episode button not found'

hub = '''                            <!-- 设置中心（YouTube 式 Hub）：聚合 倍速/音轨/字幕/版本 -->
                            <Button x:Name="SettingsHubButton" Style="{StaticResource RightControlButton}" Click="SettingsHubButton_Click" Margin="3,0" ToolTip="播放设置" AutomationProperties.Name="播放设置">
                                <Path Fill="White" Data="{StaticResource PlayerSettings}" Stretch="Uniform" Width="17" Height="17" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                            </Button>
                            <Popup x:Name="SettingsHubPopup" PlacementTarget="{Binding ElementName=SettingsHubButton}" Placement="Top"
                                   AllowsTransparency="True" Focusable="False" PopupAnimation="None" StaysOpen="False" VerticalOffset="10">
                                <Border x:Name="HubSurface" Background="#F9131824" BorderBrush="#35FFFFFF" BorderThickness="1"
                                        CornerRadius="14" Padding="4" MinWidth="280" MaxHeight="360" Effect="{StaticResource GlassShadow}"
                                        SnapsToDevicePixels="True" TextOptions.TextFormattingMode="Display" TextOptions.TextRenderingMode="Grayscale" TextOptions.TextHintingMode="Fixed">
                                    <ScrollViewer VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled">
                                        <StackPanel>
                                            <TextBlock x:Name="HubTitle" Text="播放设置" Margin="14,10,12,6" Foreground="#FF8C93A4" FontSize="11" FontWeight="SemiBold"/>
                                            <ItemsControl x:Name="HubRows">
                                                <ItemsControl.ItemTemplate>
                                                    <DataTemplate>
                                                        <Button HorizontalAlignment="Stretch" HorizontalContentAlignment="Stretch" Click="HubRow_Click" Tag="{Binding Kind}"
                                                                Margin="2,1" Padding="12,10" Cursor="Hand" FocusVisualStyle="{x:Null}">
                                                            <Button.Template>
                                                                <ControlTemplate TargetType="Button">
                                                                    <Border x:Name="Row" Background="Transparent" CornerRadius="10" Padding="{TemplateBinding Padding}">
                                                                        <Grid>
                                                                            <Grid.ColumnDefinitions><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                                                                            <TextBlock Text="{Binding Title}" Foreground="White" FontSize="14" VerticalAlignment="Center"/>
                                                                            <StackPanel Grid.Column="1" Orientation="Horizontal" VerticalAlignment="Center">
                                                                                <TextBlock Text="{Binding Current}" Foreground="#FF8C93A4" FontSize="12.5" Margin="0,0,8,0" MaxWidth="140" TextTrimming="CharacterEllipsis"/>
                                                                                <TextBlock Text="›" Foreground="#FF8C93A4" FontSize="14" FontWeight="Bold"/>
                                                                            </StackPanel>
                                                                        </Grid>
                                                                    </Border>
                                                                    <ControlTemplate.Triggers>
                                                                        <Trigger Property="IsMouseOver" Value="True">
                                                                            <Setter TargetName="Row" Property="Background" Value="#1AFFFFFF"/>
                                                                        </Trigger>
                                                                        <Trigger Property="IsEnabled" Value="False">
                                                                            <Setter Property="Opacity" Value="0.4"/>
                                                                        </Trigger>
                                                                    </ControlTemplate.Triggers>
                                                                </ControlTemplate>
                                                            </Button.Template>
                                                        </Button>
                                                    </DataTemplate>
                                                </ItemsControl.ItemTemplate>
                                            </ItemsControl>
                                            <StackPanel x:Name="SubHeaderRow" Orientation="Horizontal" Visibility="Collapsed" Margin="4,10,4,6">
                                                <Button Click="SubBack_Click" Width="30" Height="28" Cursor="Hand" FocusVisualStyle="{x:Null}" Background="Transparent" BorderThickness="0" Padding="0">
                                                    <TextBlock Text="‹" Foreground="White" FontSize="16" FontWeight="Bold" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                                                </Button>
                                                <TextBlock x:Name="SubTitle" Margin="8,0,0,0" Foreground="#FF8C93A4" FontSize="11" FontWeight="SemiBold" VerticalAlignment="Center"/>
                                            </StackPanel>
                                            <ItemsControl x:Name="SubOptions" Visibility="Collapsed">
                                                <ItemsControl.ItemTemplate>
                                                    <DataTemplate>
                                                        <Button HorizontalAlignment="Stretch" HorizontalContentAlignment="Stretch" Click="SubOption_Click" Tag="{Binding Index}"
                                                                Margin="2,1" Padding="12,10" Cursor="Hand" FocusVisualStyle="{x:Null}">
                                                            <Button.Template>
                                                                <ControlTemplate TargetType="Button">
                                                                    <Border x:Name="Row" Background="Transparent" CornerRadius="10" Padding="{TemplateBinding Padding}">
                                                                        <Grid>
                                                                            <Grid.ColumnDefinitions><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                                                                            <TextBlock Text="{Binding Display}" Foreground="White" FontSize="14" VerticalAlignment="Center" TextTrimming="CharacterEllipsis"/>
                                                                            <TextBlock Grid.Column="1" Text="✓" FontSize="14" FontWeight="Bold" Margin="12,0,2,0" VerticalAlignment="Center"
                                                                                       Foreground="{StaticResource AccentGradientBrush}" Visibility="Collapsed" x:Name="Check"/>
                                                                        </Grid>
                                                                    </Border>
                                                                    <ControlTemplate.Triggers>
                                                                        <Trigger Property="IsMouseOver" Value="True">
                                                                            <Setter TargetName="Row" Property="Background" Value="#1AFFFFFF"/>
                                                                        </Trigger>
                                                                        <DataTrigger Binding="{Binding Selected}" Value="True">
                                                                            <Setter TargetName="Check" Property="Visibility" Value="Visible"/>
                                                                            <Setter TargetName="Row" Property="Background" Value="#1E4D8DFF"/>
                                                                        </DataTrigger>
                                                                    </ControlTemplate.Triggers>
                                                                </ControlTemplate>
                                                            </Button.Template>
                                                        </Button>
                                                    </DataTemplate>
                                                </ItemsControl.ItemTemplate>
                                            </ItemsControl>
                                        </StackPanel>
                                    </ScrollViewer>
                                </Border>
                            </Popup>
                            <Button x:Name="EpisodeButton"'''
s = s.replace(old, hub, 1)
io.open(p, 'w', encoding='utf-8', newline='\n').write(s)
print('playerpage ok')
