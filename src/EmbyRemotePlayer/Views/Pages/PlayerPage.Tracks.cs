using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// PlayerPage · 轨道与上报分部（partial）。
/// 音轨/字幕/速度/音量与静音，用户播放偏好策略加载，以及 Emby 播放进度上报
/// （Started / Progress / Stopped 的安全封装，失败永不中断播放）。
/// </summary>
public partial class PlayerPage
{
    private int _lastAudibleVolume = 80;

    private void ToggleMute()
    {
        _viewModel.Volume = _viewModel.Volume > 0 ? 0 : _lastAudibleVolume;
        _ = ReportProgressSafeAsync("VolumeChange");
        ShowPlaybackChrome();
    }

    private void UpdateMuteButton()
    {
        var volume = _viewModel.Volume;
        var muted = volume <= 0;
        _viewModel.IsMuted = muted;
        VolumeMuteCross.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        VolumeWaveSmall.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        VolumeWaveLarge.Visibility = !muted && volume >= 45 ? Visibility.Visible : Visibility.Collapsed;
        var label = muted ? "已静音 · 恢复音量（M）" : "静音（M）";
        MuteButton.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(MuteButton, label);
    }

    private void ApplyVolumeFromViewModel(double value)
    {
        if (_closing) return;
        var volume = value <= 0 ? 0 : Math.Clamp((int)Math.Round(value), 1, 100);
        if (volume == 0) _mediaPlayer.Mute = true;
        _mediaPlayer.Volume = volume;
        if (volume > 0)
        {
            _lastAudibleVolume = volume;
            _mediaPlayer.Mute = false;
        }
        UpdateMuteButton();
    }

    private void SavePreferredVolume()
    {
        // Muting is temporary: opening another video should not overwrite the audible preference with zero.
        _settings.PreferredVolume = _lastAudibleVolume;
        _saveSettings();
    }

    private bool _volumeInteraction;

    private void VolumeSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_volumeInteraction)
        {
            _volumeInteraction = true;
            _viewModel.BeginInteraction();
        }
        ShowPlaybackChrome();
    }

    private async void VolumeSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndVolumeInteraction();
        SavePreferredVolume();
        ShowPlaybackChrome();
        await ReportProgressSafeAsync("VolumeChange");
    }

    private void VolumeSlider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        EndVolumeInteraction();
        ShowPlaybackChrome();
    }

    private void EndVolumeInteraction()
    {
        if (!_volumeInteraction) return;
        _volumeInteraction = false;
        _viewModel.EndInteraction();
    }

    private void VolumeSlider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var step = Math.Abs(e.Delta) >= 120 ? 5 : Math.Max(1, (int)Math.Round(Math.Abs(e.Delta) / 24d));
        _viewModel.Volume = Math.Clamp(_viewModel.Volume + (e.Delta > 0 ? step : -step), 0, 100);
        SavePreferredVolume();
        ShowPlaybackChrome();
        e.Handled = true;
    }

    private void RefreshTracks()
    {
        try
        {
            _updatingAudioTracks = true;
            var embyAudio = _plan.MediaSource.MediaStreams.Where(s => string.Equals(s.Type, "Audio", StringComparison.OrdinalIgnoreCase)).OrderBy(s => s.Index).ToList();
            var audio = _mediaPlayer.AudioTrackDescription.Select((track, index) =>
            {
                var stream = index < embyAudio.Count ? embyAudio[index] : null;
                var name = !string.IsNullOrWhiteSpace(stream?.DisplayTitle) ? stream!.DisplayTitle! : !string.IsNullOrWhiteSpace(track.Name) ? track.Name! : $"音轨 {track.Id}";
                return new TrackOption(track.Id, name, stream?.Index);
            }).ToList();
            AudioTracksComboBox.ItemsSource = audio;
            var selected = audio.FirstOrDefault(t => t.EmbyStreamIndex == _selectedAudioStreamIndex) ?? audio.FirstOrDefault(t => t.Id == _mediaPlayer.AudioTrack) ?? audio.FirstOrDefault();
            AudioTracksComboBox.SelectedItem = selected;
            if (selected?.EmbyStreamIndex is int streamIndex) _selectedAudioStreamIndex = streamIndex;
            AudioTracksComboBox.Visibility = Math.Max(audio.Count, embyAudio.Count) > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { LogService.Warning("Unable to enumerate audio tracks.", ex); }
        finally { _updatingAudioTracks = false; }

        try
        {
            _updatingSubtitleTracks = true;
            var embySubs = _plan.MediaSource.MediaStreams.Where(s => string.Equals(s.Type, "Subtitle", StringComparison.OrdinalIgnoreCase)).OrderBy(s => s.Index).ToList();
            var subtitleIndex = 0;
            var subtitles = _mediaPlayer.SpuDescription.Select(track =>
            {
                if (track.Id == -1) return new TrackOption(-1, "关闭字幕", null);
                var stream = subtitleIndex < embySubs.Count ? embySubs[subtitleIndex++] : null;
                var name = !string.IsNullOrWhiteSpace(stream?.DisplayTitle) ? stream!.DisplayTitle! : !string.IsNullOrWhiteSpace(track.Name) ? track.Name! : $"字幕 {track.Id}";
                return new TrackOption(track.Id, name, stream?.Index);
            }).ToList();
            if (subtitles.All(t => t.Id != -1)) subtitles.Insert(0, new TrackOption(-1, "关闭字幕", null));
            SubtitleTracksComboBox.ItemsSource = subtitles;
            var selected = _selectedSubtitleStreamIndex is int wanted ? subtitles.FirstOrDefault(t => t.EmbyStreamIndex == wanted) : subtitles.FirstOrDefault(t => t.Id == -1);
            selected ??= subtitles.FirstOrDefault(t => t.Id == _mediaPlayer.Spu) ?? subtitles.FirstOrDefault();
            SubtitleTracksComboBox.SelectedItem = selected;
            _selectedSubtitleStreamIndex = selected?.Id == -1 ? null : selected?.EmbyStreamIndex ?? _selectedSubtitleStreamIndex;
            SubtitleTracksComboBox.Visibility = embySubs.Count > 0 || subtitles.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { LogService.Warning("Unable to enumerate subtitle tracks.", ex); }
        finally { _updatingSubtitleTracks = false; }
    }

    private async void AudioTracksComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingAudioTracks || AudioTracksComboBox.SelectedItem is not TrackOption option) return;
        _mediaPlayer.SetAudioTrack(option.Id);
        if (option.EmbyStreamIndex is int streamIndex) _selectedAudioStreamIndex = streamIndex;
        await ReportProgressSafeAsync("AudioTrackChange");
        ShowPlaybackChrome();
    }

    private async void SubtitleTracksComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSubtitleTracks || SubtitleTracksComboBox.SelectedItem is not TrackOption option) return;
        _mediaPlayer.SetSpu(option.Id);
        _selectedSubtitleStreamIndex = option.Id == -1 ? null : option.EmbyStreamIndex;
        await ReportProgressSafeAsync("SubtitleTrackChange");
        ShowPlaybackChrome();
    }

    private void SpeedComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpeedComboBox.SelectedItem is not SpeedOption option) return;
        _settings.PlaybackSpeed = option.Value;
        SpeedComboBox.Tag = option.Value == 1.0 ? "1.0×" : $"{option.Value:0.##}×";
        if (_settings.RememberPlaybackSpeed) _saveSettings();
        ApplyPlaybackSpeed();
        ShowPlaybackChrome();
    }

    private void ApplyPlaybackSpeed()
    {
        if (SpeedComboBox.SelectedItem is SpeedOption option) _mediaPlayer.SetRate((float)option.Value);
    }

    private async Task LoadUserPlaybackPreferencesAsync()
    {
        try
        {
            var cached = _api.CurrentUser;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var user = cached ?? await _api.GetCurrentUserAsync(timeout.Token).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                _autoPlayNextEpisode = user.Configuration?.EnableNextEpisodeAutoPlay ?? true;
                _allowTranscodingByPolicy = user.Policy?.EnableVideoPlaybackTranscoding != false;
                ApplyCapabilityVisibility();
            });
        }
        catch (Exception ex) { LogService.Warning("Unable to load playback preferences; using media capabilities only.", ex); }
    }

    private Task ReportStartedSafeAsync() => SafeReportAsync(() => _api.ReportPlaybackStartedAsync(CreateReport()));
    private Task ReportProgressSafeAsync(string eventName) => _closing ? Task.CompletedTask : SafeReportAsync(() => _api.ReportPlaybackProgressAsync(CreateReport(eventName)));

    private async Task ReportStoppedSafeAsync(PlaybackPlan plan, long positionTicks, PlaybackMethod method)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await _api.ReportPlaybackStoppedAsync(new PlaybackReport(plan.Item.Id, plan.MediaSource.Id ?? plan.Item.Id, plan.PlaySessionId,
                Math.Max(0, positionTicks), false, _viewModel.IsMuted, _viewModel.IsMuted ? 0 : _lastAudibleVolume, method, "Stop",
                _selectedAudioStreamIndex, _selectedSubtitleStreamIndex), timeout.Token);
        }
        catch { }
    }

    private static async Task SafeReportAsync(Func<Task> action)
    {
        try { await action(); } catch { }
    }

    private PlaybackReport CreateReport(string? eventName = null) => new(
        _plan.Item.Id,
        _plan.MediaSource.Id ?? _plan.Item.Id,
        _plan.PlaySessionId,
        GetCurrentPositionTicks(),
        _pauseRequested,
        _viewModel.IsMuted,
        _viewModel.IsMuted ? 0 : _lastAudibleVolume,
        _method,
        eventName,
        _selectedAudioStreamIndex,
        _selectedSubtitleStreamIndex);
}
