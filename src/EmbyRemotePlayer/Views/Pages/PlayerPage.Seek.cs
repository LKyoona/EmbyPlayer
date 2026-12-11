using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using LibVLCSharp.Shared;
using System.Windows.Controls.Primitives;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// PlayerPage · 进度管线分部（partial）。
/// 时间轴几何的唯一归属：WPF Track/Thumb 接管拖拽，点击轨道即时定位，
/// 直连流原生 Range Seek → Emby 时间戳流 → 本地兜底的三级跳转策略。
/// </summary>
public partial class PlayerPage
{
    private long? _queuedSeekTicks;
    private bool _seekPumpRunning;

    private void SeekRelative(int seconds)
    {
        var total = GetTotalTicks();
        var target = Math.Max(0, (_queuedSeekTicks ?? (_seekCommitInProgress ? _seekCommitTargetTicks : GetCurrentPositionTicks()))
            + seconds * TimeSpan.TicksPerSecond);
        if (total > 0) target = Math.Min(total, target);
        _ = SeekToAsync(target);
    }

    private void PositionThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (_closing) return;
        _isSeeking = true;
        _thumbSeekDrag = true;
        _seekDragTargetTicks = SecondsToTicks(PositionSlider.Value);
        _viewModel.BeginInteraction();
        UpdateSeekPreviewFromCurrentCursor(PositionSlider.Value);
    }

    private void PositionThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_thumbSeekDrag || !_isSeeking) return;
        _seekDragTargetTicks = SecondsToTicks(PositionSlider.Value);
        _viewModel.PositionSeconds = PositionSlider.Value;
        UpdateSeekPreviewFromCurrentCursor(PositionSlider.Value);
    }

    private void PositionThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_thumbSeekDrag || !_isSeeking) return;
        if (e.Canceled)
        {
            _thumbSeekDrag = false;
            _isSeeking = false;
            _viewModel.EndInteraction();
            HideSeekPreview();
            UiTimer_Tick(null, EventArgs.Empty);
            return;
        }
        _seekDragTargetTicks = SecondsToTicks(PositionSlider.Value);
        FinishSeekInteraction();
    }

    private void AttachSeekRailHandlers()
    {
        // Track clicks are handled on the actual RepeatButtons, not on the outer Slider.
        // This avoids WPF Slider class handling / mouse capture stealing the click before
        // our absolute timestamp seek is committed. Thumb dragging remains untouched.
        PositionSlider.ApplyTemplate();
        var track = PositionSlider.Template.FindName("PART_Track", PositionSlider) as Track;
        if (track is null)
        {
            LogService.Warning("Seek rail handlers were not attached because PART_Track was not found.");
            return;
        }

        var handler = new MouseButtonEventHandler(PositionRail_PreviewMouseLeftButtonDown);
        track.DecreaseRepeatButton?.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, handler, true);
        track.IncreaseRepeatButton?.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, handler, true);
    }

    private async void PositionRail_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing || PositionSlider.ActualWidth <= 1 || PositionSlider.Maximum <= PositionSlider.Minimum) return;

        // We are attached directly to the rail RepeatButtons. Mark this handled so their built-in
        // LargeChange command cannot alter the value after our absolute timestamp calculation.
        e.Handled = true;

        var point = e.GetPosition(PositionSlider);
        var value = GetSliderValueFromPointer(point);
        var target = SecondsToTicks(value);

        _thumbSeekDrag = false;
        _isSeeking = false;
        _seekDragTargetTicks = target;

        // Move the visible playhead synchronously without replacing the existing Binding.
        PositionSlider.SetCurrentValue(RangeBase.ValueProperty, value);
        _viewModel.PositionSeconds = value;
        UpdateSeekPreview(point, value);
        UpdatePlaybackTimestampBubble(value);
        ShowPlaybackChrome();

        LogService.Info($"Track click seek committed. target={FormatTime(target)} ticks={target}; current={FormatTime(GetCurrentPositionTicks())}; method={_method}; seekable={_mediaPlayer.IsSeekable}");

        // Await the exact same final seek pipeline used by Thumb.DragCompleted. No MouseUp,
        // RepeatButton command, capture, or Slider class handler participates in this path.
        _viewModel.BeginInteraction();
        try
        {
            await SeekToAsync(target);
        }
        finally
        {
            SeekPreviewBubble.Visibility = Visibility.Collapsed;
            SeekPreviewPointer.Visibility = Visibility.Collapsed;
            _viewModel.EndInteraction();
            ShowPlaybackChrome();
        }
    }

    private void PositionSlider_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (PositionSlider.ActualWidth <= 1) return;
        var point = e.GetPosition(PositionSlider);

        if (_thumbSeekDrag && _isSeeking)
        {
            UpdateSeekPreviewFromCurrentCursor(PositionSlider.Value);
        }
        else if (!_isSeeking)
        {
            // When the pointer is over the Thumb itself, the preview must describe the actual
            // playhead value rather than an arbitrary pixel inside the Thumb's hit target.
            // This keeps e.g. 01:54 stable instead of jumping several seconds/minutes.
            if (FindVisualParent<Thumb>(e.OriginalSource as DependencyObject) is not null
                && TryGetSeekThumbCenter(out var thumbCenter))
            {
                UpdateSeekPreview(thumbCenter, PositionSlider.Value);
            }
            else
            {
                UpdateSeekPreview(point, GetSliderValueFromPointer(point));
            }
        }
    }

    private void PositionSlider_MouseLeave(object sender, MouseEventArgs e) => HideSeekPreview();

    private void HideSeekPreview()
    {
        if (_isSeeking) return;
        SeekPreviewBubble.Visibility = Visibility.Collapsed;
        SeekPreviewPointer.Visibility = Visibility.Collapsed;
    }

    private void UpdateSeekFromTrackPointer(System.Windows.Point sliderPoint)
    {
        var value = GetSliderValueFromPointer(sliderPoint);
        _viewModel.PositionSeconds = value;
        _seekDragTargetTicks = SecondsToTicks(value);
        UpdateSeekPreviewFromCurrentCursor(value);
    }

    private double GetSliderValueFromPointer(System.Windows.Point sliderPoint)
    {
        var track = PositionSlider.Template.FindName("PART_Track", PositionSlider) as Track;
        if (track is null || track.ActualWidth <= 0)
        {
            var ratioFallback = Math.Clamp(sliderPoint.X / Math.Max(1, PositionSlider.ActualWidth), 0, 1);
            return PositionSlider.Minimum + ratioFallback * (PositionSlider.Maximum - PositionSlider.Minimum);
        }

        var pointOnTrack = PositionSlider.TranslatePoint(sliderPoint, track);
        var thumbWidth = track.Thumb?.ActualWidth > 0 ? track.Thumb.ActualWidth : 20.0;
        var usable = Math.Max(1.0, track.ActualWidth - thumbWidth);
        var centerX = Math.Clamp(pointOnTrack.X, thumbWidth / 2.0, track.ActualWidth - thumbWidth / 2.0);
        var ratio = Math.Clamp((centerX - thumbWidth / 2.0) / usable, 0.0, 1.0);
        return PositionSlider.Minimum + ratio * (PositionSlider.Maximum - PositionSlider.Minimum);
    }

    private bool TryGetSeekThumbCenter(out System.Windows.Point center)
    {
        center = default;
        try
        {
            var track = PositionSlider.Template.FindName("PART_Track", PositionSlider) as Track;
            var thumb = track?.Thumb;
            if (thumb is null || thumb.ActualWidth <= 0 || thumb.ActualHeight <= 0) return false;

            center = thumb.TranslatePoint(
                new System.Windows.Point(thumb.ActualWidth / 2.0, thumb.ActualHeight / 2.0),
                PositionSlider);
            return double.IsFinite(center.X) && double.IsFinite(center.Y);
        }
        catch
        {
            return false;
        }
    }

    private void UpdateSeekPreviewFromCurrentCursor(double seconds)
    {
        if (!GetCursorPos(out var point)) return;
        try
        {
            var local = PositionSlider.PointFromScreen(new System.Windows.Point(point.X, point.Y));
            local.X = Math.Clamp(local.X, 0, PositionSlider.ActualWidth);
            local.Y = PositionSlider.ActualHeight / 2.0;
            UpdateSeekPreview(local, seconds);
        }
        catch { }
    }

    private void UpdateSeekPreview(System.Windows.Point sliderPoint, double seconds)
    {
        var width = Math.Max(1.0, PositionSlider.ActualWidth);
        var pointerX = Math.Clamp(sliderPoint.X, 0.0, width);
        var targetTicks = SecondsToTicks(seconds);

        SeekPreviewText.Text = FormatTime(targetTicks);

        // Trickplay/章节缩略图（未就绪时自动只显示时间）
        var thumb = ResolveSeekPreviewThumb(seconds);
        if (thumb is not null)
        {
            SeekPreviewImage.Source = thumb;
            SeekPreviewImage.Visibility = Visibility.Visible;
        }
        else
        {
            SeekPreviewImage.Source = null;
            SeekPreviewImage.Visibility = Visibility.Collapsed;
        }

        SeekPreviewBubble.Visibility = Visibility.Visible;
        SeekPreviewPointer.Visibility = Visibility.Visible;
        UpdatePlaybackTimestampBubble(_isSeeking ? seconds : null);
        SeekPreviewBubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var bubbleWidth = Math.Max(60.0, SeekPreviewBubble.DesiredSize.Width);
        var bubbleHeight = SeekPreviewBubble.DesiredSize.Height;
        var bubbleLeft = Math.Clamp(pointerX - bubbleWidth / 2.0, 0.0, Math.Max(0.0, width - bubbleWidth));
        Canvas.SetLeft(SeekPreviewBubble, bubbleLeft);
        // 气泡锚定在进度条上方：随高度（含缩略图）动态抬高
        Canvas.SetTop(SeekPreviewBubble, -(bubbleHeight + 12));
        Canvas.SetLeft(SeekPreviewPointer, Math.Clamp(pointerX - 5.0, 0.0, Math.Max(0.0, width - 10.0)));
    }

    private void UpdatePlaybackTimestampBubble(double? overrideSeconds = null)
    {
        if (_closing || PlaybackTimestampBubble is null || PlaybackTimestampCanvas is null || PositionSlider is null) return;
        try
        {
            var min = PositionSlider.Minimum;
            var max = Math.Max(min + 0.001, PositionSlider.Maximum);
            var value = Math.Clamp(overrideSeconds ?? _viewModel.PositionSeconds, min, max);
            var ratio = Math.Clamp((value - min) / (max - min), 0.0, 1.0);

            var track = PositionSlider.Template.FindName("PART_Track", PositionSlider) as Track;
            double centerX;
            if (track is not null && track.ActualWidth > 0)
            {
                var thumbWidth = track.Thumb?.ActualWidth > 0 ? track.Thumb.ActualWidth : 44.0;
                var usable = Math.Max(1.0, track.ActualWidth - thumbWidth);
                var centerOnTrack = thumbWidth / 2.0 + ratio * usable;
                centerX = track.TranslatePoint(new System.Windows.Point(centerOnTrack, track.ActualHeight / 2.0), PlaybackTimestampCanvas).X;
            }
            else
            {
                centerX = ratio * Math.Max(1.0, PositionSlider.ActualWidth);
            }

            PlaybackTimestampBubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var bubbleWidth = Math.Max(84.0, PlaybackTimestampBubble.DesiredSize.Width);
            Canvas.SetLeft(PlaybackTimestampBubble, Math.Clamp(centerX - bubbleWidth / 2.0, 0.0, Math.Max(0.0, PositionSlider.ActualWidth - bubbleWidth)));
        }
        catch { }
    }

    private void FinishSeekInteraction()
    {
        if (!_isSeeking) return;
        var target = Math.Max(0, _seekDragTargetTicks);
        _thumbSeekDrag = false;
        _isSeeking = false;
        if (PositionSlider.IsMouseCaptured) PositionSlider.ReleaseMouseCapture();
        SeekPreviewBubble.Visibility = Visibility.Collapsed;
        SeekPreviewPointer.Visibility = Visibility.Collapsed;
        _viewModel.EndInteraction();
        LogService.Info($"Thumb drag seek committed. target={FormatTime(target)} ticks={target}; current={FormatTime(GetCurrentPositionTicks())}; method={_method}; seekable={_mediaPlayer.IsSeekable}");
        _ = SeekToAsync(target);
        ShowPlaybackChrome();
    }

    private static long SecondsToTicks(double seconds) =>
        (long)(Math.Max(0, seconds) * TimeSpan.TicksPerSecond);

    private static T? FindVisualParent<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private async Task SeekToAsync(long targetTicks)
    {
        if (_closing || (!_playingObserved && !_seekPumpRunning) || _switchingMediaSource || _switchingEpisode || _failureHandling) return;
        var total = GetTotalTicks();
        _queuedSeekTicks = Math.Clamp(targetTicks, 0, total > 0 ? total : long.MaxValue);
        ++_seekOperationGeneration;
        _seekCommitInProgress = true;
        _seekCommitTargetTicks = _queuedSeekTicks.Value;
        _viewModel.PositionSeconds = TimeSpan.FromTicks(_seekCommitTargetTicks).TotalSeconds;
        UpdatePlaybackTimestampBubble(_viewModel.PositionSeconds);
        if (_seekPumpRunning) return;

        _seekPumpRunning = true;
        try
        {
            // A timestamp stream must be restarted on each commit. Let a burst of keyboard
            // repeats settle before committing it; direct streams can seek immediately.
            while (!_closing && !_switchingMediaSource && !_switchingEpisode && !_failureHandling && _queuedSeekTicks is not null)
            {
                var generation = _seekOperationGeneration;
                if (_method == PlaybackMethod.Transcode || !_mediaPlayer.IsSeekable)
                {
                    await Task.Delay(160);
                    if (_closing || _switchingMediaSource || _switchingEpisode || _failureHandling) break;
                    if (generation != _seekOperationGeneration) continue;
                }
                var target = _queuedSeekTicks.Value;
                _queuedSeekTicks = null;
                await CommitSeekAsync(target, generation);
            }
        }
        finally
        {
            _queuedSeekTicks = null;
            _seekPumpRunning = false;
            _seekCommitInProgress = false;
            if (!_closing) UiTimer_Tick(null, EventArgs.Empty);
        }
    }

    private async Task CommitSeekAsync(long targetTicks, int generation)
    {
        var mediaGeneration = _mediaGeneration;
        bool Superseded() => _closing || generation != _seekOperationGeneration || mediaGeneration != _mediaGeneration
            || _switchingMediaSource || _switchingEpisode || _failureHandling;

        try
        {
            // For an existing timestamp/HLS stream, start a new Emby stream at the requested
            // absolute timestamp instead of trying to seek inside the current segment timeline.
            if (_method == PlaybackMethod.Transcode)
            {
                ShowLoading("正在跳转…", $"重新请求时间片 · {FormatTime(targetTicks)}");
                await SwitchToCompatibilityTranscodeAsync(targetTicks, Superseded, preservePause: true);
                return;
            }

            // Direct media traffic is performed by LibVLC itself. Its HTTP Range requests do not
            // pass through EmbyApiClient, so they are not listed in our managed Network Inspector.
            // Try the native Range seek first because it preserves DirectPlay quality.
            if (_mediaPlayer.IsSeekable)
            {
                try
                {
                    _mediaPlayer.Time = targetTicks / TimeSpan.TicksPerMillisecond;

                    long actualTicks = 0;
                    for (var attempt = 0; attempt < 10; attempt++)
                    {
                        await Task.Delay(100);
                        if (Superseded()) return;
                        actualTicks = Math.Max(0, _mediaPlayer.Time) * TimeSpan.TicksPerMillisecond;
                        if (Math.Abs(actualTicks - targetTicks) <= TimeSpan.FromSeconds(2).Ticks)
                        {
                            _lastPositionTicks = actualTicks;
                            _ = ReportProgressSafeAsync("TimeUpdate");
                            return;
                        }
                    }
                    LogService.Warning($"Native seek did not land within 1s. target={targetTicks}; actual={actualTicks}. Switching to Emby timestamp stream.");
                }
                catch (Exception ex)
                {
                    LogService.Warning("Native direct-stream seek failed; switching to Emby timestamp stream.", ex);
                }
            }

            // Some remote containers report IsSeekable=true but ignore the actual byte-range seek.
            // In that case explicitly request a new HLS stream with StartTimeTicks so the server
            // begins producing media at the exact requested point.
            if (Superseded()) return;
            if (CanTryCompatibilityTranscode())
            {
                try
                {
                    ShowLoading("正在跳转…", $"重新请求时间片 · {FormatTime(targetTicks)}");
                    await SwitchToCompatibilityTranscodeAsync(targetTicks, Superseded, preservePause: true);
                    return;
                }
                catch (Exception ex)
                {
                    LogService.Warning("Timestamp compatibility seek failed.", ex);
                }
            }

            // Last local fallback for servers that refuse the timestamp endpoint.
            if (Superseded()) return;
            _mediaPlayer.Time = targetTicks / TimeSpan.TicksPerMillisecond;
            await Task.Delay(250);
            if (Superseded()) return;
            var finalTicks = Math.Max(0, _mediaPlayer.Time) * TimeSpan.TicksPerMillisecond;
            if (Math.Abs(finalTicks - targetTicks) <= TimeSpan.FromSeconds(2).Ticks)
            {
                _lastPositionTicks = finalTicks;
                _ = ReportProgressSafeAsync("TimeUpdate");
                HideLoading();
                return;
            }

            ShowError("当前媒体源没有接受指定时间跳转，服务器也未提供可用的时间戳流。");
        }
        catch (Exception ex)
        {
            if (!_closing && generation == _seekOperationGeneration)
                ShowError("当前媒体流不支持跳转到指定时间：" + ex.Message);
        }
    }

    private void SeekAbsoluteTicks(long targetTicks)
    {
        _ = SeekToAsync(Math.Max(0, targetTicks));
    }

    private void SeekToPercentage(int digit)
    {
        var total = GetTotalTicks();
        if (total <= 0) return;
        var ratio = Math.Clamp(digit / 10d, 0d, 0.9d);
        SeekAbsoluteTicks((long)(total * ratio));
    }
}
