using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Controls.Primitives;
using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// PlayerPage · 输入与全屏分部（partial）。
/// Win32 互操作（光标轮询 / 物理全屏 / 点击命中）、卡死捕获释放、
/// 选择器弹层互斥管理、键盘快捷键与亮度调节。
/// </summary>
public partial class PlayerPage
{
    private void PlayerSurface_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        ShowPlaybackChrome();
    }

    private bool _routedPlaybackPress;
    private Point _routedPlaybackOrigin;

    private void PlaybackSurface_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _keyboardNavigatingControls = false;
        _routedPlaybackPress = false;
        if (_closing || !_playingObserved || _isSeeking || e.Handled || IsPlaybackControlEvent(e.OriginalSource)) return;
        if (sender is not UIElement surface || !surface.CaptureMouse()) return;

        // WPF receives clicks on the transparent overlay, including the spaces between controls.
        // Own this press through release so the HWND polling fallback cannot toggle it again.
        _routedPlaybackPress = true;
        _routedPlaybackOrigin = e.GetPosition(this);
        _videoClickCandidate = false;
        _lastLeftButtonDown = true;
        e.Handled = true;
    }

    private void PlaybackSurface_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_routedPlaybackPress) return;
        _routedPlaybackPress = false;
        _lastLeftButtonDown = false;
        _videoClickCandidate = false;
        if (sender is not UIElement surface) return;
        if (surface.IsMouseCaptured) surface.ReleaseMouseCapture();
        var hit = surface.InputHitTest(e.GetPosition(surface));
        if (_closing || _isSeeking || hit is null || IsPlaybackControlEvent(hit)) return;

        var delta = e.GetPosition(this) - _routedPlaybackOrigin;
        if (delta.LengthSquared > 100) return;
        e.Handled = true;
        TogglePlayback(showGesture: true);
        ShowPlaybackChrome();
    }

    private void PlaybackSurface_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_routedPlaybackPress || !ReferenceEquals(sender, e.OriginalSource)) return;
        _routedPlaybackPress = false;
        _videoClickCandidate = false;
        _lastLeftButtonDown = (GetAsyncKeyState(VkLeftButton) & 0x8000) != 0;
    }

    private bool IsPlaybackControlEvent(object? target)
    {
        if (SettingsHubPopup.IsOpen || IsAnySelectorPopupOpen()) return true;
        if (Mouse.Captured is ButtonBase or Thumb or Slider or ComboBox) return true;
        for (var source = target as DependencyObject; source is not null;)
        {
            // Routed events already identify the actual target, including templated glyphs.
            // Do not re-hit-test them against physical pixels or neighbouring control bounds.
            if (source is ButtonBase or Slider or ComboBox || ReferenceEquals(source, EpisodePanel)) return true;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private void CursorTimer_Tick(object? sender, EventArgs e)
    {
        if (_closing || !IsVisible || !GetCursorPos(out var point)) return;

        var leftDown = (GetAsyncKeyState(VkLeftButton) & 0x8000) != 0;
        var moved = !_hasCursorPosition || point.X != _lastCursorPosition.X || point.Y != _lastCursorPosition.Y;
        _lastCursorPosition = point;
        _hasCursorPosition = true;

        System.Windows.Point local;
        try { local = PointFromScreen(new System.Windows.Point(point.X, point.Y)); }
        catch { _lastLeftButtonDown = leftDown; return; }

        var inside = local.X >= 0 && local.Y >= 0 && local.X <= ActualWidth && local.Y <= ActualHeight;
        if (inside && moved) ShowPlaybackChrome();
        if (!moved && !leftDown && !_lastLeftButtonDown && !_isSeeking) return;

        // The OS cursor poll is only a preview/visibility fallback. It never writes Slider.Value;
        // WPF Track/Thumb remains the single owner of seek geometry so the thumb cannot "fly".
        System.Windows.Point seekPoint = default;
        var overSeek = ControlsPanel.IsHitTestVisible && TryGetSeekPointer(point, out seekPoint);
        if (_isSeeking && ControlsPanel.Opacity > 0.05)
        {
            // During an active drag the timestamp follows the OS cursor horizontally even when the
            // pointer slips a few pixels above/below the thin rail. Slider.Value still comes only
            // from WPF Track/Thumb, so preview tracking cannot move the thumb.
            try
            {
                // GetCursorPos is in physical pixels. PointFromScreen converts it to WPF DIPs
                // for the monitor's current DPI before it is mixed with ActualWidth/Track geometry.
                var localSeek = PositionSlider.PointFromScreen(new System.Windows.Point(point.X, point.Y));
                seekPoint = new System.Windows.Point(
                    Math.Clamp(localSeek.X, 0, PositionSlider.ActualWidth),
                    PositionSlider.ActualHeight / 2.0);
                UpdateSeekPreview(seekPoint, PositionSlider.Value);
            }
            catch { }
        }
        else if (!overSeek)
        {
            // Normal hover preview is owned by WPF PositionSlider_PreviewMouseMove. Keeping the
            // 60 Hz Win32 cursor poll out of that path prevents two coordinate sources from
            // alternately overwriting the preview bubble and causing visible jitter.
            SeekPreviewBubble.Visibility = Visibility.Collapsed;
            SeekPreviewPointer.Visibility = Visibility.Collapsed;
        }

        if (_routedPlaybackPress)
        {
            _lastLeftButtonDown = leftDown;
            return;
        }

        // Toggle playback anywhere inside the visible VideoView picture surface, including areas
        // where WPF's transparent overlay is the OS hit window. Interactive chrome is excluded
        // explicitly. This is more reliable than requiring WindowFromPoint() to hit LibVLC's child
        // HWND, which caused valid picture clicks to be ignored in some regions.
        var interactive = inside && IsScreenPointOverInteractiveChrome(point);
        var overVideoHandle = inside && IsScreenPointOverVideoSurface(point);
        if (leftDown && !_lastLeftButtonDown)
        {
            _videoClickCandidate = overVideoHandle && !interactive && !overSeek && !_isSeeking && _playingObserved;
            if (_videoClickCandidate)
            {
                _videoClickDownPoint = point;
                _videoClickDownUtc = DateTime.UtcNow;
            }
        }
        else if (!leftDown && _lastLeftButtonDown && _videoClickCandidate)
        {
            var dx = point.X - _videoClickDownPoint.X;
            var dy = point.Y - _videoClickDownPoint.Y;
            var distanceSquared = dx * dx + dy * dy;
            var elapsed = DateTime.UtcNow - _videoClickDownUtc;
            if (overVideoHandle && !interactive && !overSeek && distanceSquared <= 100 && elapsed <= TimeSpan.FromMilliseconds(650))
            {
                TogglePlayback(showGesture: true);
                ShowPlaybackChrome();
            }
            _videoClickCandidate = false;
        }
        else if (!overVideoHandle || interactive || overSeek)
        {
            _videoClickCandidate = false;
        }

        _lastLeftButtonDown = leftDown;
    }

    private bool TryGetSeekPointer(NativePoint screenPoint, out System.Windows.Point localPoint)
    {
        localPoint = default;
        if (PositionSlider is null || PositionSlider.ActualWidth <= 0 || PositionSlider.ActualHeight <= 0) return false;
        try
        {
            // screenPoint is a physical-pixel Win32 coordinate. Always convert through WPF so
            // 125%/150%/200% DPI scaling cannot skew the seek ratio.
            var local = PositionSlider.PointFromScreen(new System.Windows.Point(screenPoint.X, screenPoint.Y));
            if (local.X < 0 || local.X > PositionSlider.ActualWidth
                || local.Y < -5 || local.Y > PositionSlider.ActualHeight + 5) return false;

            localPoint = new System.Windows.Point(
                Math.Clamp(local.X, 0, PositionSlider.ActualWidth),
                Math.Clamp(local.Y, 0, PositionSlider.ActualHeight));
            return true;
        }
        catch { return false; }
    }

    private bool IsScreenPointOverVideoSurface(NativePoint screenPoint)
    {
        if (!IsVisible || VideoView is null || VideoView.ActualWidth <= 0 || VideoView.ActualHeight <= 0) return false;

        var owner = OwnerWindow;
        if (owner is null) return false;
        var playerHwnd = new WindowInteropHelper(owner).Handle;
        if (playerHwnd == IntPtr.Zero || GetForegroundWindow() != playerHwnd) return false;

        // VideoView defines the legal gesture rectangle. The global mouse poll can never control
        // playback from another app because the player must be foreground and the point must be
        // inside this exact screen-space rectangle.
        return IsScreenPointOverElement(VideoView, screenPoint);
    }

    private bool IsScreenPointOverInteractiveChrome(NativePoint screenPoint)
    {
        if (SettingsHubPopup.IsOpen || IsAnySelectorPopupOpen()) return true;
        if (EpisodePanel.Visibility == Visibility.Visible && IsScreenPointOverElement(EpisodePanel, screenPoint)) return true;

        // Panel bounds include transparent gaps, timestamps and decorative text. Reserve
        // only actual controls so blank space remains part of the playback surface.
        if (ControlsPanel.IsHitTestVisible &&
            (GetPlayerButtonAtScreenPoint(screenPoint, padding: 0) is not null
                || GetSelectorAtScreenPoint(screenPoint, padding: 0) is not null
                || IsScreenPointOverElement(VolumeSlider, screenPoint))) return true;

        return TitleBarPanel.IsHitTestVisible &&
            (IsScreenPointOverElement(PlayerBackButton, screenPoint)
                || IsScreenPointOverElement(PlayerMinimizeButton, screenPoint)
                || IsScreenPointOverElement(MaximizeRestoreButton, screenPoint)
                || IsScreenPointOverElement(PlayerCloseButton, screenPoint));
    }

    private static bool IsScreenPointOverElement(FrameworkElement element, NativePoint point, double padding = 0)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        try
        {
            // GetCursorPos is physical pixels while WPF element sizes are DIPs. Convert the point
            // through the element before comparing bounds; otherwise DPI scaling truncates the
            // right/bottom portion of VideoView and makes picture clicks appear randomly dead.
            var local = element.PointFromScreen(new System.Windows.Point(point.X, point.Y));
            return local.X >= -padding && local.X <= element.ActualWidth + padding
                   && local.Y >= -padding && local.Y <= element.ActualHeight + padding;
        }
        catch { return false; }
    }

    private void ShowPlaybackChrome() => _viewModel.NotifyPointerActivity();

    private void SelectorComboBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ComboBox combo) return;
        ShowPlaybackChrome();

        // Only one transient layer may exist at a time. Opening any selector must collapse the
        // episode panel first, then close sibling selectors before opening the requested one.
        if (EpisodePanel.Visibility == Visibility.Visible)
            SetEpisodePanelOpen(false);

        CloseSelectorPopupsExcept(combo);
        if (!combo.IsDropDownOpen)
        {
            combo.SetCurrentValue(ComboBox.IsDropDownOpenProperty, true);
            e.Handled = true;
        }
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _keyboardNavigatingControls = false;
        if (IsAnySelectorPopupOpen())
        {
            HandleClickWithSelectorOpen(e);
            return;
        }

        // A closed selector ComboBox can keep the mouse capture after its popup was dismissed
        // programmatically (e.g. switch or dismissal clicks). While captured, every physical
        // click routes into that dead ComboBox — fullscreen/selector buttons appear unresponsive
        // "for a while". Detect, release, and re-dispatch this click to the real target so the
        // user never needs a spare click to revive the player.
        if (TryReleaseStuckMouseCapture() && GetCursorPos(out var revive))
        {
            var selector = GetSelectorAtScreenPoint(revive);
            if (selector is not null)
            {
                e.Handled = true;
                if (EpisodePanel.Visibility == Visibility.Visible) SetEpisodePanelOpen(false);
                selector.SetCurrentValue(ComboBox.IsDropDownOpenProperty, true);
                ShowPlaybackChrome();
                return;
            }

            var button = GetPlayerButtonAtScreenPoint(revive);
            if (button is not null)
            {
                e.Handled = true;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => RaisePlayerButtonClick(button)));
                return;
            }
        }
    }

    private void HandleClickWithSelectorOpen(MouseButtonEventArgs e)
    {
        if (!GetCursorPos(out var cursor)) return;

        // A native WPF ComboBox captures the mouse while its popup is open. Because of that,
        // e.OriginalSource can still point at the old ComboBox even when the physical cursor is
        // over another player control. Hit-test the real screen position instead of trusting the
        // routed source. This preserves native ComboBox capture (menus stay open) while still
        // allowing one physical click to close the old menu and activate the new target.
        var targetSelector = GetSelectorAtScreenPoint(cursor);
        if (targetSelector is not null)
        {
            var shouldOpen = !targetSelector.IsDropDownOpen;
            if (EpisodePanel.Visibility == Visibility.Visible)
                SetEpisodePanelOpen(false);
            CloseSelectorPopupsExcept(null);
            if (shouldOpen)
                targetSelector.SetCurrentValue(ComboBox.IsDropDownOpenProperty, true);
            e.Handled = true;
            ShowPlaybackChrome();
            return;
        }

        var targetButton = GetPlayerButtonAtScreenPoint(cursor);
        if (targetButton is not null)
        {
            CloseSelectorPopupsExcept(null);
            e.Handled = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => RaisePlayerButtonClick(targetButton)));
            return;
        }

        // Clicking elsewhere only dismisses the current selector. Because the old ComboBox still
        // owns native mouse capture during this preview event, letting the routed event continue
        // would reach that same ComboBox and reopen it. Consume this dismissal click explicitly.
        CloseSelectorPopupsExcept(null);
        e.Handled = true;
    }

    private void RaisePlayerButtonClick(Button button)
    {
        if (_closing || !button.IsEnabled || button.Visibility != Visibility.Visible) return;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        var command = button.Command;
        var parameter = button.CommandParameter;
        if (command is not null && command.CanExecute(parameter)) command.Execute(parameter);
    }

    /// <summary>
    /// Releases mouse captures that would otherwise eat clicks: a player selector ComboBox
    /// holding capture while its popup is already closed, or any capture whose owner is far
    /// from the physical cursor (e.g. a seek thumb whose mouse-up was swallowed by the
    /// LibVLC child HWND). Returns true when a stuck capture was released.
    /// </summary>
    private bool TryReleaseStuckMouseCapture()
    {
        if (Mouse.Captured is ComboBox { IsDropDownOpen: false } combo && IsPlayerSelector(combo))
        {
            Mouse.Capture(null);
            return true;
        }

        if (Mouse.Captured is not FrameworkElement captured) return false;
        if (!GetCursorPos(out var cursor)) return false;

        try
        {
            var local = captured.PointFromScreen(new System.Windows.Point(cursor.X, cursor.Y));
            var bounds = new Rect(-80, -80, captured.ActualWidth + 160, captured.ActualHeight + 160);
            if (bounds.Contains(local)) return false;
        }
        catch { }

        Mouse.Capture(null);
        return true;
    }

    private ComboBox? GetSelectorAtScreenPoint(NativePoint point, double padding = 2)
    {
        foreach (var combo in new[] { AudioTracksComboBox, SubtitleTracksComboBox, SpeedComboBox, MediaVersionsComboBox })
        {
            if (combo.Visibility == Visibility.Visible && combo.IsEnabled && IsScreenPointOverElement(combo, point, padding))
                return combo;
        }
        return null;
    }

    private Button? GetPlayerButtonAtScreenPoint(NativePoint point, double padding = 2)
    {
        if (TitleBarPanel.IsHitTestVisible && IsScreenPointOverElement(PlayerBackButton, point, padding))
            return PlayerBackButton;

        if (!ControlsPanel.IsHitTestVisible) return null;
        foreach (var button in new Button[]
                 {
                     PlayPauseButton, SeekBackwardButton, SeekForwardButton, MuteButton,
                     SettingsHubButton, EpisodeButton, TranscodeButton, FullscreenButton
                 })
        {
            if (button.Visibility == Visibility.Visible && button.IsEnabled && IsScreenPointOverElement(button, point, padding))
                return button;
        }
        return null;
    }

    private bool IsPlayerSelector(ComboBox? combo) =>
        ReferenceEquals(combo, AudioTracksComboBox)
        || ReferenceEquals(combo, SubtitleTracksComboBox)
        || ReferenceEquals(combo, SpeedComboBox)
        || ReferenceEquals(combo, MediaVersionsComboBox);

    private void CloseSelectorPopupsExcept(ComboBox? keepOpen)
    {
        foreach (var combo in new[] { AudioTracksComboBox, SubtitleTracksComboBox, SpeedComboBox, MediaVersionsComboBox })
        {
            if (!ReferenceEquals(combo, keepOpen) && combo.IsDropDownOpen)
                combo.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);
        }
    }

    private void RightControlsGroup_MouseEnter(object sender, MouseEventArgs e)
    {
        // Do not let the 3-second auto-hide timer remove a control while the user is aiming at it.
        _viewModel.KeepControlsVisible();
    }

    private void RightControlsGroup_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!IsAnySelectorPopupOpen()) _viewModel.NotifyPointerActivity();
    }

    private void InteractivePopup_Opened(object? sender, EventArgs e)
    {
        _viewModel.BeginInteraction();
        if (sender is ComboBox combo)
        {
            // Keep WPF's native mouse capture intact. Releasing it here causes ComboBox to treat
            // the popup as dismissed immediately on some Windows/WPF versions.
            AlignSelectorPopup(combo);
        }
    }

    private static void AlignSelectorPopup(ComboBox combo)
    {
        try
        {
            combo.ApplyTemplate();
            if (combo.Template.FindName("PART_Popup", combo) is not Popup popup || popup.Child is not FrameworkElement surface)
                return;

            // 菜单右对齐锚定：右侧簇的菜单若按默认左对齐弹出会超出窗口右缘（倍速菜单实测被裁切）。
            // 等布局量出菜单宽度后，把水平偏移钳到「菜单右缘 ≈ 按钮右缘」。
            popup.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                try { popup.HorizontalOffset = Math.Min(0, combo.ActualWidth - popup.ActualWidth + 24); }
                catch { }
            }));

            surface.BeginAnimation(UIElement.OpacityProperty, null);
            surface.Opacity = 1;

        }
        catch
        {
            // The selector remains fully usable even if the short composition animation is unavailable.
        }
    }

    private void InteractivePopup_Closed(object? sender, EventArgs e)
    {
        _viewModel.EndInteraction();
        _keyboardNavigatingControls = false;
        if (!_closing && !IsAnySelectorPopupOpen()) PlaybackSurface.Focus();
        _viewModel.NotifyPointerActivity();
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen) EnterTrueFullscreen();
        else ExitTrueFullscreen();
        _viewModel.NotifyPointerActivity();
    }

    private void EnterTrueFullscreen()
    {
        var owner = OwnerWindow;
        if (owner is null) return;
        var handle = new WindowInteropHelper(owner).Handle;
        if (handle == IntPtr.Zero) return;

        var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
        var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return;

        _previousWindowStyle = owner.WindowStyle;
        _previousWindowState = owner.WindowState;
        _previousResizeMode = owner.ResizeMode;
        _previousTopmost = owner.Topmost;
        _previousWindowChrome = WindowChrome.GetWindowChrome(owner);
        _hasPreviousNativeWindowRect = GetWindowRect(handle, out _previousNativeWindowRect);

        // 嵌入式播放：全屏对象是宿主壳窗口。避免 WPF Width/Height/WindowState 动画，
        // 直接以物理像素移动 HWND，保证 DPI 缩放下不留任务栏条。
        if (owner.WindowState != WindowState.Normal)
            owner.WindowState = WindowState.Normal;

        WindowChrome.SetWindowChrome(owner, CreateFullscreenChrome());
        owner.ResizeMode = ResizeMode.NoResize;
        owner.Topmost = true;
        _isFullscreen = true;
        _viewModel.IsFullscreen = true;

        ApplyMonitorBounds(handle, info.rcMonitor, topmost: true);
        owner.Activate();
        SetForegroundWindow(handle);
        // WindowChrome updates can post a non-client recalculation. Re-assert the exact monitor
        // bounds on the next render pass without changing WPF layout state again.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || !_isFullscreen) return;
            // Only touch the HWND again when WindowChrome/DPI really changed its physical bounds.
            // Avoiding a redundant second resize keeps fullscreen entry to one compositor frame.
            if (!GetWindowRect(handle, out var actual) || !NativeRectEquals(actual, info.rcMonitor))
                ApplyMonitorBounds(handle, info.rcMonitor, topmost: true);
        }), DispatcherPriority.Render);
    }

    private void ExitTrueFullscreen()
    {
        var owner = OwnerWindow;
        if (owner is null) return;
        var handle = new WindowInteropHelper(owner).Handle;
        if (handle == IntPtr.Zero) return;

        _isFullscreen = false;
        _viewModel.IsFullscreen = false;
        WindowChrome.SetWindowChrome(owner, _previousWindowChrome);
        owner.ResizeMode = _previousResizeMode;
        owner.Topmost = _previousTopmost;

        if (_hasPreviousNativeWindowRect)
        {
            var rect = _previousNativeWindowRect;
            SetWindowPos(handle, _previousTopmost ? HwndTopmost : HwndNotTopmost,
                rect.Left, rect.Top, Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top),
                SwpFrameChanged | SwpShowWindow | SwpNoOwnerZOrder);
        }

        if (_previousWindowState == WindowState.Maximized)
            owner.WindowState = WindowState.Maximized;
    }

    private static void ApplyMonitorBounds(IntPtr handle, NativeRect rect, bool topmost)
    {
        SetWindowPos(handle, topmost ? HwndTopmost : HwndNotTopmost,
            rect.Left, rect.Top, Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top),
            SwpFrameChanged | SwpShowWindow | SwpNoOwnerZOrder);
    }

    private static bool NativeRectEquals(NativeRect a, NativeRect b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    // WindowChrome is dispatcher-affine. Construct it here on the owner UI thread,
    // rather than during PlayerPage type initialization.
    private static WindowChrome CreateFullscreenChrome() => new()
    {
        CaptionHeight = 0,
        ResizeBorderThickness = new Thickness(0),
        GlassFrameThickness = new Thickness(0),
        CornerRadius = new CornerRadius(0),
        UseAeroCaptionButtons = false
    };

    private bool _keyboardNavigatingControls;

    private void ReturnFocusAfterPointerRelease(object sender, MouseButtonEventArgs e)
    {
        // Let WPF finish Click and release slider capture before returning keyboard focus.
        var focused = Keyboard.FocusedElement;
        if (_closing || _keyboardNavigatingControls || !PlaybackSurface.IsKeyboardFocusWithin || PlaybackSurface.IsKeyboardFocused) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!_closing && !_keyboardNavigatingControls && IsVisible && PlaybackSurface.IsKeyboardFocusWithin
                && !SettingsHubPopup.IsOpen && !IsAnySelectorPopupOpen()
                && ReferenceEquals(Keyboard.FocusedElement, focused))
                PlaybackSurface.Focus();
        }));
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e) => HandlePlaybackKey(e);

    internal void HandlePlaybackKey(KeyEventArgs e)
    {
        if (_closing || e.Handled) return;
        var modifiers = Keyboard.Modifiers;
        if (e.Key == Key.Tab && (modifiers & ~ModifierKeys.Shift) == 0)
        {
            _keyboardNavigatingControls = true;
            ShowPlaybackChrome();
        }

        // A menu owns its keys until it closes; a held Escape must not dismiss another layer.
        if (SettingsHubPopup.IsOpen || IsAnySelectorPopupOpen())
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (!e.IsRepeat)
                {
                    if (SettingsHubPopup.IsOpen) CloseSettingsHub();
                    else CloseSelectorPopups();
                    ShowPlaybackChrome();
                }
            }
            else if (SettingsHubPopup.IsOpen && modifiers == ModifierKeys.None && e.Key is Key.Return or Key.Up or Key.Down)
            {
                e.Handled = true;
                HandleSettingsMenuNavigation(e);
            }
            else if (SettingsHubPopup.IsOpen && !HubSurface.IsKeyboardFocusWithin && e.Key == Key.Space)
            {
                e.Handled = true; // A still-focused launcher must not re-toggle the popup during focus handoff.
            }
            return;
        }

        if (modifiers == ModifierKeys.None && e.Key is Key.Space or Key.M)
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                if (e.Key == Key.Space) _viewModel.TogglePlaybackCommand.Execute(null);
                else _viewModel.ToggleMuteCommand.Execute(null);
                ShowPlaybackChrome();
            }
            return;
        }

        if (_keyboardNavigatingControls && PlaybackSurface.IsKeyboardFocusWithin && modifiers == ModifierKeys.None)
        {
            if (e.Key == Key.Return && Keyboard.FocusedElement is Button focusedButton)
            {
                e.Handled = true;
                if (!e.IsRepeat) RaisePlayerButtonClick(focusedButton);
                return;
            }
            if (VolumeSlider.IsKeyboardFocusWithin && e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)
                return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (e.IsRepeat) return;
            if (EpisodePanel.Visibility == Visibility.Visible)
            {
                SetEpisodePanelOpen(false);
                e.Handled = true;
            }
            else if (_isFullscreen)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
            else
            {
                Shell?.ClosePlayer();
                e.Handled = true;
            }
            if (e.Handled) ShowPlaybackChrome();
            return;
        }

        if (e.Key == Key.F12)
        {
            DebugConsoleWindow.ShowFor(Shell!);
            e.Handled = true;
            ShowPlaybackChrome();
            return;
        }

        var shift = (modifiers & ModifierKeys.Shift) != 0;
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return;

        // YouTube-style speed stepping uses Shift+, / Shift+. (< / >).
        if (shift && e.Key == Key.OemComma)
        {
            StepPlaybackSpeed(-1);
            e.Handled = true;
        }
        else if (shift && e.Key == Key.OemPeriod)
        {
            StepPlaybackSpeed(1);
            e.Handled = true;
        }
        else if (shift && e.Key == Key.N && _nextEpisode is not null)
        {
            _ = SwitchEpisodeAsync(_nextEpisode);
            e.Handled = true;
        }
        else if (shift && e.Key == Key.P && _previousEpisode is not null)
        {
            _ = SwitchEpisodeAsync(_previousEpisode);
            e.Handled = true;
        }
        else if (shift && e.Key == Key.Up)
        {
            AdjustVideoBrightness(0.05f);
            e.Handled = true;
        }
        else if (shift && e.Key == Key.Down)
        {
            AdjustVideoBrightness(-0.05f);
            e.Handled = true;
        }
        else if (!shift)
        {
            switch (e.Key)
            {
                // Enter and K also toggle playback outside selector menus.
                case Key.Return:
                case Key.K:
                    if (!e.IsRepeat) _viewModel.TogglePlaybackCommand.Execute(null);
                    e.Handled = true;
                    break;

                // Netflix uses arrows for ±10s; YouTube uses J/L for the same 10-second jump.
                case Key.Left:
                case Key.J:
                    SeekRelative(-10);
                    e.Handled = true;
                    break;
                case Key.Right:
                case Key.L:
                    SeekRelative(10);
                    e.Handled = true;
                    break;

                case Key.Up:
                    _viewModel.Volume = Math.Min(100, _viewModel.Volume + 5);
                    e.Handled = true;
                    break;
                case Key.Down:
                    _viewModel.Volume = Math.Max(0, _viewModel.Volume - 5);
                    e.Handled = true;
                    break;
                case Key.F:
                case Key.F11:
                    if (!e.IsRepeat) ToggleFullscreen();
                    e.Handled = true;
                    break;

                case Key.C:
                    if (!e.IsRepeat) ToggleSubtitlesFromKeyboard();
                    e.Handled = true;
                    break;

                case Key.Home:
                    SeekAbsoluteTicks(0);
                    e.Handled = true;
                    break;
                case Key.End:
                {
                    var total = GetTotalTicks();
                    if (total > 0) SeekAbsoluteTicks(Math.Max(0, total - TimeSpan.FromSeconds(1).Ticks));
                    e.Handled = total > 0;
                    break;
                }
                default:
                {
                    var digit = GetSeekDigit(e.Key);
                    if (digit >= 0)
                    {
                        SeekToPercentage(digit);
                        e.Handled = true;
                    }
                    break;
                }
            }
        }

        if (e.Handled) ShowPlaybackChrome();
    }

    private static int GetSeekDigit(Key key) => key switch
    {
        Key.D0 or Key.NumPad0 => 0,
        Key.D1 or Key.NumPad1 => 1,
        Key.D2 or Key.NumPad2 => 2,
        Key.D3 or Key.NumPad3 => 3,
        Key.D4 or Key.NumPad4 => 4,
        Key.D5 or Key.NumPad5 => 5,
        Key.D6 or Key.NumPad6 => 6,
        Key.D7 or Key.NumPad7 => 7,
        Key.D8 or Key.NumPad8 => 8,
        Key.D9 or Key.NumPad9 => 9,
        _ => -1
    };

    private void StepPlaybackSpeed(int direction)
    {
        var options = SpeedComboBox.Items.Cast<SpeedOption>().OrderBy(option => option.Value).ToList();
        if (options.Count == 0) return;
        var current = SpeedComboBox.SelectedItem as SpeedOption;
        var index = current is null ? options.FindIndex(option => option.Value >= 1.0) : options.IndexOf(current);
        if (index < 0) index = 0;
        var targetIndex = Math.Clamp(index + Math.Sign(direction), 0, options.Count - 1);
        if (targetIndex == index) return;
        SpeedComboBox.SelectedItem = options[targetIndex];
    }

    private void ToggleSubtitlesFromKeyboard()
    {
        if (SubtitleTracksComboBox.Visibility != Visibility.Visible) return;
        var options = SubtitleTracksComboBox.Items.Cast<TrackOption>().ToList();
        if (options.Count == 0) return;
        var current = SubtitleTracksComboBox.SelectedItem as TrackOption;
        TrackOption? target;
        if (current is null || current.Id == -1)
            target = options.FirstOrDefault(option => option.Id != -1);
        else
            target = options.FirstOrDefault(option => option.Id == -1);
        if (target is not null) SubtitleTracksComboBox.SelectedItem = target;
    }

    private bool IsAnySelectorPopupOpen() =>
        AudioTracksComboBox.IsDropDownOpen || SubtitleTracksComboBox.IsDropDownOpen || SpeedComboBox.IsDropDownOpen || MediaVersionsComboBox.IsDropDownOpen;

    private void CloseSelectorPopups()
    {
        AudioTracksComboBox.IsDropDownOpen = false;
        SubtitleTracksComboBox.IsDropDownOpen = false;
        SpeedComboBox.IsDropDownOpen = false;
        MediaVersionsComboBox.IsDropDownOpen = false;
    }

    private const int VkLeftButton = 0x01;
    private const uint MonitorDefaultToNearest = 2;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }
}
