import io

p = 'Views/Pages/DetailPage.xaml'
s = io.open(p, encoding='utf-8').read()

# ── 1. 更多信息：默认折叠 + 紧凑键值表（去掉巨大空卡片）──
old = '''                    <StackPanel x:Name="DetailInfoSection" Margin="0,28,0,0" Visibility="Collapsed">
                        <TextBlock Text="更多信息" Style="{StaticResource SectionTitle}" Foreground="White"/>
                        <ItemsControl x:Name="DetailInfoItemsControl">
                            <ItemsControl.ItemsPanel><ItemsPanelTemplate><WrapPanel/></ItemsPanelTemplate></ItemsControl.ItemsPanel>
                            <ItemsControl.ItemTemplate>
                                <DataTemplate>
                                    <Border Width="510" MinHeight="58" Background="#0DFFFFFF" BorderBrush="#20FFFFFF" BorderThickness="1" CornerRadius="13" Padding="14,10" Margin="0,0,12,10">
                                        <Grid>
                                            <Grid.ColumnDefinitions><ColumnDefinition Width="112"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                                            <TextBlock Text="{Binding Label}" Foreground="White" FontSize="12" VerticalAlignment="Top"/>
                                            <TextBlock Grid.Column="1" Text="{Binding Value}" Foreground="White" FontSize="12" TextWrapping="Wrap"/>
                                        </Grid>
                                    </Border>
                                </DataTemplate>
                            </ItemsControl.ItemTemplate>
                        </ItemsControl>
                    </StackPanel>'''
new = '''                    <StackPanel x:Name="DetailInfoSection" Margin="0,28,0,0" Visibility="Collapsed">
                        <Grid Margin="0,6,0,8">
                            <TextBlock Text="更多信息" Style="{StaticResource SectionTitle}" Foreground="White" Margin="0"/>
                            <ToggleButton x:Name="DetailInfoToggle" Style="{StaticResource TextButton}" HorizontalAlignment="Right"
                                          Width="38" Height="30" Padding="0" Click="DetailInfoToggle_Click" ToolTip="展开 / 收起">
                                <TextBlock x:Name="DetailInfoToggleIcon" Text="▸" FontSize="15" Foreground="#FF8C93A4"/>
                            </ToggleButton>
                        </Grid>
                        <ItemsControl x:Name="DetailInfoItemsControl" Visibility="Collapsed">
                            <ItemsControl.ItemTemplate>
                                <DataTemplate>
                                    <Border BorderBrush="#12FFFFFF" BorderThickness="0,0,0,1" Padding="2,8">
                                        <Grid>
                                            <Grid.ColumnDefinitions><ColumnDefinition Width="150"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                                            <TextBlock Text="{Binding Label}" Foreground="#FF8C93A4" FontSize="12" VerticalAlignment="Top"/>
                                            <TextBlock Grid.Column="1" Text="{Binding Value}" Foreground="#FFE3E9F0" FontSize="12.5" TextWrapping="Wrap"/>
                                        </Grid>
                                    </Border>
                                </DataTemplate>
                            </ItemsControl.ItemTemplate>
                        </ItemsControl>
                    </StackPanel>'''
assert old in s, 'info section not found'
s = s.replace(old, new)

# ── 2. 音轨/字幕：紧凑行（去大卡片、去大留白）──
old = '''                                        <Border Background="#A8101721" BorderBrush="#22FFFFFF" BorderThickness="1" CornerRadius="12" Padding="14,11" Margin="0,0,0,8">
                                            <StackPanel><TextBlock Text="{Binding Title}" FontWeight="SemiBold" Foreground="White"/><TextBlock Text="{Binding Subtitle}" Foreground="#FF909096" FontSize="12" Margin="0,3,0,0"/></StackPanel>
                                        </Border>'''
assert s.count(old) == 2
s = s.replace(old, '''                                        <Border Background="#14FFFFFF" BorderBrush="#1EFFFFFF" BorderThickness="1" CornerRadius="10" Padding="12,8" Margin="0,0,0,6">
                                            <StackPanel><TextBlock Text="{Binding Title}" FontWeight="SemiBold" FontSize="13.5" Foreground="White" TextTrimming="CharacterEllipsis"/><TextBlock Text="{Binding Subtitle}" Foreground="#FF909096" FontSize="11.5" Margin="0,2,0,0" TextTrimming="CharacterEllipsis"/></StackPanel>
                                        </Border>''')

# ── 3. 技术面板收紧：更窄、更密、更轻 ──
old = '''                    <Border Margin="0,18,0,0" MaxWidth="900" HorizontalAlignment="Left" Background="#B8101721" BorderBrush="#26FFFFFF" BorderThickness="1" CornerRadius="18" Padding="22">
                        <Grid>
                            <Grid.ColumnDefinitions><ColumnDefinition Width="1.05*"/><ColumnDefinition Width="0.95*"/></Grid.ColumnDefinitions>
                            <StackPanel>
                                <TextBlock Text="视频" FontSize="15" FontWeight="SemiBold" Foreground="White"/>
                                <TextBlock x:Name="DetailVideoText" Foreground="#FFBDBDC2" FontSize="13" LineHeight="23" Margin="0,8,22,0"/>
                            </StackPanel>
                            <StackPanel Grid.Column="1">
                                <TextBlock Text="文件 / 播放能力" FontSize="15" FontWeight="SemiBold" Foreground="White"/>
                                <TextBlock x:Name="DetailTechnicalText" Foreground="#FFBDBDC2" FontSize="13" LineHeight="23" Margin="0,8,0,0" TextWrapping="Wrap"/>
                            </StackPanel>
                        </Grid>
                    </Border>'''
new = '''                    <Border Margin="0,16,0,0" MaxWidth="780" HorizontalAlignment="Left" Background="#0DFFFFFF" BorderBrush="#1AFFFFFF" BorderThickness="1" CornerRadius="12" Padding="18,14">
                        <Grid>
                            <Grid.ColumnDefinitions><ColumnDefinition Width="0.9*"/><ColumnDefinition Width="1.1*"/></Grid.ColumnDefinitions>
                            <StackPanel>
                                <TextBlock Text="视频规格" FontSize="13.5" FontWeight="SemiBold" Foreground="White"/>
                                <TextBlock x:Name="DetailVideoText" Foreground="#FFA9B3C0" FontSize="12.5" LineHeight="21" Margin="0,6,18,0"/>
                            </StackPanel>
                            <StackPanel Grid.Column="1">
                                <TextBlock Text="文件 / 播放能力" FontSize="13.5" FontWeight="SemiBold" Foreground="White"/>
                                <TextBlock x:Name="DetailTechnicalText" Foreground="#FFA9B3C0" FontSize="12.5" LineHeight="21" Margin="0,6,0,0" TextWrapping="Wrap"/>
                            </StackPanel>
                        </Grid>
                    </Border>'''
assert old in s, 'tech panel not found'
s = s.replace(old, new)

# ── 4. 媒体版本下拉收窄对齐 ──
s = s.replace('<ComboBox x:Name="MediaSourceComboBox" MinHeight="50" MaxWidth="900" HorizontalAlignment="Left"',
              '<ComboBox x:Name="MediaSourceComboBox" MinHeight="48" MaxWidth="780" HorizontalAlignment="Left"')
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('xaml ok')

# ── 5. 字幕副行去重（External · External 之类）──
p = 'Views/Pages/DetailPage.xaml.cs'
s = io.open(p, encoding='utf-8').read()
old = '''        if (stream.IsHearingImpaired) parts.Add("听障");
        return string.Join(" · ", parts);'''
new = '''        if (stream.IsHearingImpaired) parts.Add("听障");
        return string.Join(" · ", parts.Distinct());'''
assert old in s
s = s.replace(old, new)

# ── 6. 折叠交互 + 填充时重置为收起态 ──
old = '''        DetailInfoItemsControl.ItemsSource = infoRows;
        DetailInfoSection.Visibility = infoRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;'''
assert old in s
new = '''        DetailInfoItemsControl.ItemsSource = infoRows;
        DetailInfoItemsControl.Visibility = Visibility.Collapsed;
        DetailInfoToggleIcon.Text = "▸";
        DetailInfoSection.Visibility = infoRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;'''
s = s.replace(old, new)

old = '''    private void ShowDetailError(string message)
    {
        DetailErrorText.Text = message;
        DetailErrorText.Visibility = Visibility.Visible;
    }'''
new = '''    private void ShowDetailError(string message)
    {
        DetailErrorText.Text = message;
        DetailErrorText.Visibility = Visibility.Visible;
    }

    private void DetailInfoToggle_Click(object sender, RoutedEventArgs e)
    {
        var open = DetailInfoItemsControl.Visibility != Visibility.Visible;
        DetailInfoItemsControl.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        DetailInfoToggleIcon.Text = open ? "▾" : "▸";
    }'''
assert old in s
s = s.replace(old, new)
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('cs ok')
