import io

# ── C. 进度条悬停加粗 + 手柄放大 ──
p = 'Themes/PlayerControls.xaml'
s = io.open(p, encoding='utf-8-sig').read()

old = '''    <Style x:Key="LiquidPlayedTrackButton" TargetType="RepeatButton">
        <Setter Property="Focusable" Value="False"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="RepeatButton">
                    <Grid Height="20" Background="Transparent">
                        <Border Height="4" VerticalAlignment="Center" CornerRadius="2" Background="{StaticResource AccentGradientBrush}"/>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>'''
new = '''    <Style x:Key="LiquidPlayedTrackButton" TargetType="RepeatButton">
        <Setter Property="Focusable" Value="False"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="RepeatButton">
                    <Grid Height="20" Background="Transparent">
                        <Border x:Name="Fill" Height="4" VerticalAlignment="Center" CornerRadius="2" Background="{StaticResource AccentGradientBrush}"/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <DataTrigger Binding="{Binding IsMouseOver, RelativeSource={RelativeSource AncestorType=Slider}}" Value="True">
                            <DataTrigger.EnterActions>
                                <BeginStoryboard>
                                    <DoubleAnimation Storyboard.TargetName="Fill" Storyboard.TargetProperty="Height" To="7" Duration="0:0:0.12"/>
                                </BeginStoryboard>
                            </DataTrigger.EnterActions>
                            <DataTrigger.ExitActions>
                                <BeginStoryboard>
                                    <DoubleAnimation Storyboard.TargetName="Fill" Storyboard.TargetProperty="Height" To="4" Duration="0:0:0.15"/>
                                </BeginStoryboard>
                            </DataTrigger.ExitActions>
                        </DataTrigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>'''
assert old in s, 'played track not found'
s = s.replace(old, new)

old = '''    <Style x:Key="LiquidRemainingTrackButton" TargetType="RepeatButton">
        <Setter Property="Focusable" Value="False"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="RepeatButton">
                    <Grid Height="20" Background="Transparent">
                        <Border Height="4" VerticalAlignment="Center" CornerRadius="2" Background="#35FFFFFF"/>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>'''
new = '''    <Style x:Key="LiquidRemainingTrackButton" TargetType="RepeatButton">
        <Setter Property="Focusable" Value="False"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="RepeatButton">
                    <Grid Height="20" Background="Transparent">
                        <Border x:Name="Remain" Height="4" VerticalAlignment="Center" CornerRadius="2" Background="#35FFFFFF"/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <DataTrigger Binding="{Binding IsMouseOver, RelativeSource={RelativeSource AncestorType=Slider}}" Value="True">
                            <DataTrigger.EnterActions>
                                <BeginStoryboard>
                                    <DoubleAnimation Storyboard.TargetName="Remain" Storyboard.TargetProperty="Height" To="7" Duration="0:0:0.12"/>
                                </BeginStoryboard>
                            </DataTrigger.EnterActions>
                            <DataTrigger.ExitActions>
                                <BeginStoryboard>
                                    <DoubleAnimation Storyboard.TargetName="Remain" Storyboard.TargetProperty="Height" To="4" Duration="0:0:0.15"/>
                                </BeginStoryboard>
                            </DataTrigger.ExitActions>
                        </DataTrigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>'''
assert old in s, 'remaining track not found'
s = s.replace(old, new)

old = '''                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Dot" Property="Width" Value="15"/>
                            <Setter TargetName="Dot" Property="Height" Value="15"/>
                        </Trigger>
                        <Trigger Property="IsDragging" Value="True">
                            <Setter TargetName="Dot" Property="Width" Value="16"/>
                            <Setter TargetName="Dot" Property="Height" Value="16"/>
                        </Trigger>
                    </ControlTemplate.Triggers>'''
new = '''                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Dot" Property="Width" Value="15"/>
                            <Setter TargetName="Dot" Property="Height" Value="15"/>
                        </Trigger>
                        <Trigger Property="IsDragging" Value="True">
                            <Setter TargetName="Dot" Property="Width" Value="16"/>
                            <Setter TargetName="Dot" Property="Height" Value="16"/>
                        </Trigger>
                        <DataTrigger Binding="{Binding IsMouseOver, RelativeSource={RelativeSource AncestorType=Slider}}" Value="True">
                            <Setter TargetName="Dot" Property="Width" Value="15"/>
                            <Setter TargetName="Dot" Property="Height" Value="15"/>
                        </DataTrigger>
                    </ControlTemplate.Triggers>'''
assert old in s, 'thumb triggers not found'
s = s.replace(old, new)
io.open(p, 'w', encoding='utf-8-sig', newline='').write(s)
print('C ok')

# ── E. 移除与悬停展开冲突的代码侧音量宽度 ──
p = 'Views/Pages/PlayerPage.xaml.cs'
s = io.open(p, encoding='utf-8').read()
assert 'VolumeSlider.Width = compact' in s
s = s.replace('        VolumeSlider.Width = compact ? 112 : spacious ? 156 : 142;\n', '')
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('E ok')

# ── D. 双击全屏（单击延迟判定，YouTube 式）──
old = '''        _cursorTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, CursorTimer_Tick, Dispatcher);'''
assert old in s, 'cursor timer not found'
new = '''        _cursorTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, CursorTimer_Tick, Dispatcher);
        // YouTube 式双击全屏：单击的播放/暂停延迟 260ms 执行，第二击取消单击并切换全屏
        _pendingClickTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(260), DispatcherPriority.Input, (s, e) =>
        {
            _pendingClickTimer.Stop();
            if (!_closing) TogglePlayback(showGesture: true);
        }, Dispatcher);'''
s = s.replace(old, new)

old = '''    private bool _closeStarted;
'''
assert old in s, 'closeStarted not found'
s = s.replace(old, '''    private bool _closeStarted;
    private DispatcherTimer? _pendingClickTimer;
    private DateTime _lastVideoClickUtc = DateTime.MinValue;
''')

old = '''        _cursorTimer.Stop();
        _viewModel.Dispose();'''
assert old in s, 'closing stop not found'
s = s.replace(old, '''        _cursorTimer.Stop();
        _pendingClickTimer?.Stop();
        _viewModel.Dispose();''')
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('D core ok')

# CursorTimer_Tick 单击分支改造
p = 'Views/Pages/PlayerPage.Input.cs'
s = io.open(p, encoding='utf-8').read()
old = '''            if (overVideoHandle && !interactive && !overSeek && distanceSquared <= 100 && elapsed <= TimeSpan.FromMilliseconds(650))
            {
                TogglePlayback(showGesture: true);
                ShowPlaybackChrome();
            }
            _videoClickCandidate = false;'''
assert old in s, 'click branch not found'
new = '''            if (overVideoHandle && !interactive && !overSeek && distanceSquared <= 100 && elapsed <= TimeSpan.FromMilliseconds(650))
            {
                // YouTube 式单击/双击判定：单击 = 播放/暂停（260ms 延迟），双击 = 全屏切换
                var sinceLast = (DateTime.UtcNow - _lastVideoClickUtc).TotalMilliseconds;
                _lastVideoClickUtc = DateTime.UtcNow;
                if (sinceLast <= 320)
                {
                    _pendingClickTimer?.Stop();
                    ToggleFullscreen();
                }
                else
                {
                    _pendingClickTimer?.Stop();
                    _pendingClickTimer?.Start();
                }
                ShowPlaybackChrome();
            }
            _videoClickCandidate = false;'''
s = s.replace(old, new)
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('D input ok')
