using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using EmbyRemotePlayer.ViewModels;
using LibVLCSharp.Shared;
using System.Windows.Media.Animation;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// PlayerPage · 播放分部（partial）。
/// 媒体流生命周期（DirectPlay → 软解 → HLS 兼容流的恢复链）、LibVLC 事件桥接、
/// 缓冲可视化、实时网速遥测、媒体版本切换与播放/暂停手势。
/// </summary>
public partial class PlayerPage
{
    private void ConfigureMediaVersionSelector()
    {
        if (MediaVersionsComboBox is null) return;
        try
        {
            _updatingMediaVersions = true;
            var sources = (_plan.AvailableMediaSources ?? Array.Empty<MediaSourceInfo>())
                .Where(source => source is not null)
                .ToList();
            var options = sources.Select(source => new MediaSourceOption(source)).ToList();
            MediaVersionsComboBox.ItemsSource = options;
            var selected = options.FirstOrDefault(option => MediaSourceMatches(option.Source, _plan.MediaSource))
                           ?? options.FirstOrDefault();
            MediaVersionsComboBox.SelectedItem = selected;
            MediaVersionsComboBox.Tag = "版本";
            MediaVersionsComboBox.Visibility = options.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _updatingMediaVersions = false; }
    }

    private static bool MediaSourceMatches(MediaSourceInfo left, MediaSourceInfo right)
    {
        if (!string.IsNullOrWhiteSpace(left.Id) && !string.IsNullOrWhiteSpace(right.Id))
            return string.Equals(left.Id, right.Id, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(left.Path) && !string.IsNullOrWhiteSpace(right.Path))
            return string.Equals(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);
        return string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase)
               && string.Equals(left.Container, right.Container, StringComparison.OrdinalIgnoreCase)
               && left.Bitrate == right.Bitrate;
    }

    private static MediaSourceInfo? FindEquivalentMediaSource(IEnumerable<MediaSourceInfo> sources, MediaSourceInfo requested)
        => sources.FirstOrDefault(source => MediaSourceMatches(source, requested));

    private static MediaStreamInfo? FindSelectedStream(MediaSourceInfo source, string type, int? streamIndex)
        => streamIndex is int wanted
            ? source.MediaStreams.FirstOrDefault(stream => stream.Index == wanted && string.Equals(stream.Type, type, StringComparison.OrdinalIgnoreCase))
            : null;

    private static int? MatchStreamIndex(MediaSourceInfo source, string type, MediaStreamInfo? previous, int? fallback)
    {
        var streams = source.MediaStreams.Where(stream => string.Equals(stream.Type, type, StringComparison.OrdinalIgnoreCase)).ToList();
        if (previous is null) return fallback;

        var exactTitle = streams.FirstOrDefault(stream =>
            !string.IsNullOrWhiteSpace(previous.DisplayTitle)
            && string.Equals(stream.DisplayTitle, previous.DisplayTitle, StringComparison.OrdinalIgnoreCase));
        if (exactTitle is not null) return exactTitle.Index;

        var semantic = streams.FirstOrDefault(stream =>
            string.Equals(stream.Language, previous.Language, StringComparison.OrdinalIgnoreCase)
            && string.Equals(stream.Codec, previous.Codec, StringComparison.OrdinalIgnoreCase)
            && (previous.Channels is null || stream.Channels == previous.Channels));
        return semantic?.Index ?? fallback;
    }

    private static bool IsEpisode(EmbyItem item) =>
        string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase)
        || !string.IsNullOrWhiteSpace(item.SeriesId)
        || (!string.IsNullOrWhiteSpace(item.SeriesName) && (item.IndexNumber.HasValue || item.ParentIndexNumber.HasValue));

    private void ApplyCapabilityVisibility()
    {
        var streams = _plan.MediaSource.MediaStreams ?? [];
        var audioCount = streams.Count(stream => string.Equals(stream.Type, "Audio", StringComparison.OrdinalIgnoreCase));
        var subtitleCount = streams.Count(stream => string.Equals(stream.Type, "Subtitle", StringComparison.OrdinalIgnoreCase));
        AudioTracksComboBox.Visibility = audioCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        SubtitleTracksComboBox.Visibility = subtitleCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        TranscodeButton.Visibility = CanUseTranscoding() && _plan.DirectPlaySupported ? Visibility.Visible : Visibility.Collapsed;
        PreviousEpisodeButton.Visibility = _previousEpisode is null ? Visibility.Collapsed : Visibility.Visible;
        NextEpisodeButton.Visibility = _nextEpisode is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool CanUseTranscoding() => _allowTranscodingByPolicy &&
        (_plan.MediaSource.SupportsTranscoding || !string.IsNullOrWhiteSpace(_plan.MediaSource.TranscodingUrl)) &&
        _plan.TranscodeUri is not null;

    // Compatibility fallback is intentionally broader than the manual "quality" button.
    // Older Emby servers sometimes omit capability flags while their generic HLS endpoint works.
    private bool CanTryCompatibilityTranscode() => _plan.TranscodeUri is not null;

    private void StartCurrentPlan(long absoluteStartTicks)
    {
        // Keep v0.5 behaviour: when the server explicitly says direct playback is unavailable,
        // prefer the compatible HLS path. Otherwise let LibVLC decode the original stream first.
        if (!_plan.DirectPlaySupported && _plan.TranscodingSupported && _plan.TranscodeUri is not null)
            StartMedia(_api.BuildTranscodeUri(_plan, absoluteStartTicks), PlaybackMethod.Transcode, absoluteStartTicks);
        else
            StartMedia(_plan.DirectUri, GetDirectMethod(), absoluteStartTicks);
    }

    private CachedMediaInput? _cachedInput;
    private Uri? _cacheBypassUri;

    private bool CanCacheDirectMedia(Uri uri, PlaybackMethod method) =>
        method != PlaybackMethod.Transcode && uri != _cacheBypassUri
        && uri.Scheme is "http" or "https"
        && _plan.MediaSource.Container?.ToLowerInvariant() is "mp4" or "mkv" or "mov" or "avi" or "webm" or "m4v";

    private void ReleaseCachedInput()
    {
        if (_cachedInput is not { } input) return;
        _cachedInput = null;
        LogService.Info($"Direct media cache closed: reused ranges={input.CacheHits}; network bytes={input.NetworkBytes}.");
        input.Dispose();
    }

    private void StartMedia(Uri uri, PlaybackMethod method, long absoluteStartTicks)
    {
        _mediaGeneration++;
        _playingObserved = false;
        _pauseRequested = _pauseAfterMediaStart;
        _bufferingPercent = 0f;
        _defaultExternalSubtitleAttached = false;
        ResetNetworkTelemetry();
        ErrorBanner.Visibility = Visibility.Collapsed;
        _startupTimer.Stop();
        // Stop() can deliver a delayed EndReached/EncounteredError from the previous Media.
        // Do not let that stale native callback advance the fallback chain for the new stream.
        _acceptFailureEventsAfterUtc = DateTime.UtcNow.AddMilliseconds(850);
        _deferredFailureGeneration = -1;
        if (_media is not null)
        {
            _cachedInput?.Cancel();
            _mediaPlayer.Stop();
            _mediaPlayer.Media = null;
            _media.Dispose();
            ReleaseCachedInput();
        }
        _lastPositionTicks = Math.Max(0, absoluteStartTicks);
        // FromLocation explicitly routes through VLC's network access layer. The Uri
        // convenience overload has historically been ambiguous about file-vs-network
        // handling and rendered UNC-ish MRLs for http URLs in some 3.x builds.
        if (CanCacheDirectMedia(uri, method))
        {
            _cachedInput = new CachedMediaInput(uri, _plan.MediaSource.RequiredHttpHeaders);
            _media = new Media(_libVlc, _cachedInput);
        }
        else _media = new Media(_libVlc, uri.AbsoluteUri, FromType.FromLocation);

        _activeNetworkCachingMilliseconds = GetAdaptiveNetworkCachingMilliseconds(method);
        _media.AddOption($":network-caching={_activeNetworkCachingMilliseconds}");
        _media.AddOption(":http-reconnect");
        // NOTE: ":http-continuous" is deliberately NOT set. It forces VLC to hold one
        // persistent connection for the whole file; CDN-fronted Emby proxies (nginx +
        // hijack edge like LongEmby) close that long-lived range stream after the first
        // response and VLC then hangs in Opening forever — observed as "cannot play
        // anything" on 0.9.0.0. http-reconnect already recovers dropped connections.
        _media.AddOption(":http-forward-cookies");
        ApplyMediaHttpHeaders(_media);
        if (_forceSoftwareDecode)
        {
            // Per-media override: if a GPU/driver cannot decode this specific file, retry it
            // with FFmpeg software decoding without changing the user's global preference.
            _media.AddOption(":avcodec-hw=none");
        }

        _method = method;
        _activeMediaUri = uri;
        lock (_vlcErrorGate) _recentVlcErrors.Clear();
        NetworkDebugService.LogPlayerStream(uri, method.ToString());
        _streamBaseTicks = method == PlaybackMethod.Transcode ? Math.Max(0, absoluteStartTicks) : 0;
        _pendingSeekTicks = method == PlaybackMethod.Transcode ? 0 : Math.Max(0, absoluteStartTicks);
        ModeText.Text = method == PlaybackMethod.Transcode ? "转码" : method == PlaybackMethod.DirectStream ? "直连" : "原画";
        ModeText.ToolTip = _cachedInput is null ? null : "直连内存缓存：最多 96 MiB，退出播放后释放";
        ShowLoading(method == PlaybackMethod.Transcode ? "正在准备兼容播放…" : "正在加载视频…",
            $"{ModeText.Text} · 正在建立媒体流");

        _mediaPlayer.Media = _media;
        // Do not attach any network subtitle before Play(). Even a single slow subtitle endpoint
        // can delay the video decoder. The preferred subtitle is attached after Playing.
        if (!_mediaPlayer.Play()) throw new InvalidOperationException("LibVLC 无法启动该媒体流。");
        _startupTimer.Start();
    }

    private void ApplyMediaHttpHeaders(Media media)
    {
        var headers = _plan.MediaSource.RequiredHttpHeaders;

        // IMPORTANT: never default to a browser-shaped User-Agent. CDN-fronted Emby proxies
        // (LongEmby hijack edge) reject or abruptly close streams whose UA looks like a
        // browser — the same policy that 402/302s browser playback. Only send a UA when the
        // media source itself demands one (signed .strm providers), otherwise let VLC's own
        // identity through: this server accepts it and streams stay alive.
        var userAgent = GetRequiredHeader(headers, "User-Agent");
        if (!string.IsNullOrWhiteSpace(userAgent))
            media.AddOption($":http-user-agent={SanitizeVlcOption(userAgent!)}");

        // Same rule for Referer: only attach when explicitly required by the media source.
        var referer = GetRequiredHeader(headers, "Referer");
        if (!string.IsNullOrWhiteSpace(referer))
            media.AddOption($":http-referrer={SanitizeVlcOption(referer!)}");

        // LibVLC exposes a dedicated option for the header most commonly required
        // by signed .strm sources. Preserve any Cookie value for providers that
        // bind the signed stream to the Emby session.
        var cookie = GetRequiredHeader(headers, "Cookie");
        if (!string.IsNullOrWhiteSpace(cookie))
            media.AddOption($":http-cookie={SanitizeVlcOption(cookie)}");
    }

    private static string? GetRequiredHeader(IReadOnlyDictionary<string, string>? headers, string name)
    {
        if (headers is null) return null;
        foreach (var pair in headers)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pair.Value))
                return pair.Value;
        }
        return null;
    }

    private static string SanitizeVlcOption(string value) =>
        value.Replace("\r", string.Empty, StringComparison.Ordinal)
             .Replace("\n", string.Empty, StringComparison.Ordinal)
             .Trim();

    private int GetAdaptiveNetworkCachingMilliseconds(PlaybackMethod method)
    {
        // Respect the user's configured cache window. The previous forced floors (3s direct /
        // 4.5s transcode) added a fixed multi-second prebuffer on every startup even on fast
        // links; the setting itself is already clamped to 500-15000 ms.
        return Math.Clamp(_settings.NetworkCachingMilliseconds, 500, 15000);
    }

    private void AttachDefaultExternalSubtitle()
    {
        if (_defaultExternalSubtitleAttached) return;
        try
        {
            var subtitles = _plan.MediaSource.MediaStreams
                .Where(stream => string.Equals(stream.Type, "Subtitle", StringComparison.OrdinalIgnoreCase)
                                 && stream.IsExternal
                                 && !string.IsNullOrWhiteSpace(stream.DeliveryUrl))
                .ToList();
            if (subtitles.Count == 0) return;

            var preferredIndex = _plan.MediaSource.DefaultSubtitleStreamIndex;
            var preferred = subtitles.FirstOrDefault(stream => stream.Index == preferredIndex)
                            ?? subtitles.FirstOrDefault(stream => stream.IsDefault);
            if (preferred?.DeliveryUrl is null) return;

            var subtitleUri = _api.ResolveMediaUri(preferred.DeliveryUrl);
            if (_mediaPlayer.AddSlave(MediaSlaveType.Subtitle, subtitleUri.ToString(), true))
            {
                _selectedSubtitleStreamIndex = preferred.Index;
                _defaultExternalSubtitleAttached = true;
            }
        }
        catch (Exception ex)
        {
            // Subtitle failure is non-fatal. The video must continue to start/play.
            LogService.Warning("Unable to attach default external subtitle.", ex);
        }
    }

    private void MediaPlayer_Opening(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing) return;
            ShowLoading("正在连接媒体…", $"{ModeText.Text} · 建立流连接");
        }));
    }

    private void MediaPlayer_Buffering(object? sender, MediaPlayerBufferingEventArgs e)
    {
        var cache = float.IsFinite(e.Cache) ? Math.Clamp(e.Cache, 0f, 100f) : 0f;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing) return;
            _bufferingPercent = cache;
            UpdateBufferVisualization();
            if (cache < 99.5f && (!_playingObserved || !_seekCommitInProgress))
                ShowLoading("正在缓冲…", "网络波动，正在补充播放数据", cache);
            else if (cache >= 99.5f && _playingObserved)
                HideLoading();
        }));
    }

    private void MediaPlayer_Playing(object? sender, EventArgs e)
    {
        var generation = _mediaGeneration;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(async () =>
        {
            if (_closing || generation != _mediaGeneration) return;
            var firstPlay = !_playingObserved;
            _playingObserved = true;
            _bufferingPercent = 100f;
            _startupTimer.Stop();
            SetPlayPauseVisual(isPlaying: !_pauseRequested);
            HideLoading();
            UpdateBufferVisualization();
            if (!firstPlay) return;

            ApplyVolumeFromViewModel(_viewModel.Volume);
            ApplyPlaybackSpeed();
            if (_pendingSeekTicks > 0)
            {
                var target = _pendingSeekTicks;
                var seekGeneration = _seekOperationGeneration;
                _pendingSeekTicks = 0;
                await Task.Delay(150);
                if (_closing || generation != _mediaGeneration) return;
                if (seekGeneration == _seekOperationGeneration)
                    _mediaPlayer.Time = target / TimeSpan.TicksPerMillisecond;
            }
            if (_pauseAfterMediaStart)
            {
                _pauseAfterMediaStart = false;
                if (_pauseRequested) _mediaPlayer.SetPause(true);
            }
            AttachDefaultExternalSubtitle();
            RefreshTracks();
            _ = RefreshTracksLaterAsync(generation);
            if (!_startedReported)
            {
                _startedReported = true;
                _ = ReportStartedSafeAsync();
            }
        }));
    }

    private async Task RefreshTracksLaterAsync(int generation)
    {
        await Task.Delay(450);
        if (!_closing && generation == _mediaGeneration && !_pauseRequested) RefreshTracks();
    }

    private void MediaPlayer_Paused(object? sender, EventArgs e)
    {
        var generation = _mediaGeneration;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!_closing && generation == _mediaGeneration && _pauseRequested)
                SetPlayPauseVisual(isPlaying: false);
        }));
    }

    private void MediaPlayer_TimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        if (_closing || _isSeeking || _seekCommitInProgress) return;
        var ticks = Math.Max(0, e.Time) * TimeSpan.TicksPerMillisecond;
        _lastPositionTicks = _method == PlaybackMethod.Transcode ? _streamBaseTicks + ticks : ticks;
    }

    private void MediaPlayer_LengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        var total = Math.Max(0, e.Length) * TimeSpan.TicksPerMillisecond + (_method == PlaybackMethod.Transcode ? _streamBaseTicks : 0);
        if (total <= 0) return;
        _runtimeTotalTicks = Math.Max(_runtimeTotalTicks, total);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var effective = GetTotalTicks();
            _viewModel.DurationSeconds = Math.Max(1, TimeSpan.FromTicks(effective).TotalSeconds);
        }));
    }

    private void MediaPlayer_EndReached(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(async () =>
    {
        if (_closing || _switchingEpisode || _switchingMediaSource) return;
        if (_cachedInput?.ReadFailed == true)
        {
            await HandlePlaybackFailureAsync("Cached media read failed. ");
            return;
        }
        if (DateTime.UtcNow < _acceptFailureEventsAfterUtc)
        {
            DeferStartupFailure("媒体流在开始前意外结束。", _mediaGeneration);
            return;
        }

        // LibVLC can report EndReached for a rejected/empty HTTP stream before it ever
        // reports Playing. Treat that as a startup failure so the recovery chain can
        // try software decoding and the compatibility stream instead of closing the
        // player as though a 20-minute episode completed in zero seconds.
        var currentTicks = GetCurrentPositionTicks();
        var totalTicks = GetTotalTicks();
        var reachedRealEnd = totalTicks <= TimeSpan.FromSeconds(30).Ticks
                             || currentTicks >= totalTicks - TimeSpan.FromSeconds(15).Ticks
                             || (totalTicks > 0 && currentTicks / (double)totalTicks >= 0.95);
        if (!_playingObserved || !reachedRealEnd)
        {
            await HandlePlaybackFailureAsync("媒体流在开始前意外结束。");
            return;
        }

        _lastPositionTicks = GetTotalTicks();
        if (_autoPlayNextEpisode && _nextEpisode is not null) await SwitchEpisodeAsync(_nextEpisode);
        else Close();
    }));

    private void MediaPlayer_EncounteredError(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(async () =>
    {
        if (_closing || _switchingMediaSource) return;
        if (DateTime.UtcNow < _acceptFailureEventsAfterUtc)
        {
            DeferStartupFailure("播放器无法读取当前媒体流。", _mediaGeneration);
            return;
        }
        await HandlePlaybackFailureAsync("播放器无法读取当前媒体流。");
    }));

    private async void DeferStartupFailure(string reason, int generation)
    {
        try
        {
            if (_deferredFailureGeneration == generation) return;
            _deferredFailureGeneration = generation;
            var remaining = _acceptFailureEventsAfterUtc - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining + TimeSpan.FromMilliseconds(40));
            if (_closing || generation != _mediaGeneration || _playingObserved) return;
            await HandlePlaybackFailureAsync(reason);
        }
        catch (Exception ex)
        {
            LogService.Warning("DeferStartupFailure failed.", ex);
        }
    }

    private async void StartupTimer_Tick(object? sender, EventArgs e)
    {
        _startupTimer.Stop();
        if (!_playingObserved) await HandlePlaybackFailureAsync("媒体加载超时。 ");
    }

    private async Task HandlePlaybackFailureAsync(string reason)
    {
        if (_closing || _failureHandling) return;
        _failureHandling = true;
        try
        {
            var resume = _playingObserved ? GetCurrentPositionTicks() : Math.Max(GetCurrentPositionTicks(), _plan.ResumePositionTicks);
            if (_cachedInput is not null && _activeMediaUri is { } directUri)
            {
                _cacheBypassUri = directUri;
                _pauseAfterMediaStart = _pauseRequested;
                LogService.Info("Direct media cache bypassed; retrying original VLC HTTP input.");
                StartMedia(directUri, _method, resume);
                return;
            }

            // Stage 1: hardware decode can fail on individual HEVC/10-bit/HDR/old GPU drivers.
            // Retry the original stream with software decoding before asking Emby to transcode.
            if (_method != PlaybackMethod.Transcode && _settings.HardwareDecoding && !_softwareDecodeFallbackAttempted)
            {
                _softwareDecodeFallbackAttempted = true;
                _forceSoftwareDecode = true;
                ShowLoading("正在切换解码器…", "硬件解码不可用，改用软件解码");
                StartMedia(_plan.DirectUri, GetDirectMethod(), resume);
                return;
            }

            // Stage 2: restore the v0.5 generic Emby HLS fallback. This is deliberately
            // attempted even when older servers omit SupportsTranscoding flags. If the account
            // truly forbids transcoding, the endpoint will fail and we stop cleanly.
            if (_method != PlaybackMethod.Transcode && !_fallbackAttempted && CanTryCompatibilityTranscode())
            {
                _fallbackAttempted = true;
                ShowLoading("正在切换兼容播放…", "请求 Emby H.264 / AAC 流");
                await SwitchToCompatibilityTranscodeAsync(resume);
                return;
            }

            // Stage 3: if HLS itself failed, one last direct/software attempt is useful for
            // servers that report direct-play support incorrectly.
            if (_method == PlaybackMethod.Transcode && !_softwareDecodeFallbackAttempted)
            {
                _softwareDecodeFallbackAttempted = true;
                _forceSoftwareDecode = true;
                ShowLoading("正在恢复播放…", "兼容流不可用，回退本地软件解码");
                StartMedia(_plan.DirectUri, GetDirectMethod(), resume);
                return;
            }

            ShowLoading("正在定位播放故障…", "检查 Emby 清单与首个媒体分片");
            var diagnosis = await DiagnoseActiveMediaAsync();
            if (diagnosis.Result.Success && !_probeRecoveryAttempted && _activeMediaUri is not null)
            {
                // A successful probe can warm a cold Emby transcoder or refresh a just-created
                // HLS session. Give that exact stream one controlled retry, never an infinite loop.
                _probeRecoveryAttempted = true;
                ShowLoading("媒体源正常，正在重新接管播放…", diagnosis.Result.Summary);
                StartMedia(_activeMediaUri, _method, resume);
                return;
            }

            HideLoading();
            ShowError(BuildPlaybackDiagnosis(reason, diagnosis.Result));
        }
        catch (Exception ex)
        {
            LogService.Warning("Automatic playback recovery failed.", ex);
            if (!_closing && _method == PlaybackMethod.Transcode && !_softwareDecodeFallbackAttempted)
            {
                try
                {
                    _softwareDecodeFallbackAttempted = true;
                    _forceSoftwareDecode = true;
                    ShowLoading("正在恢复播放…", "兼容流启动失败，回退本地软件解码");
                    StartMedia(_plan.DirectUri, GetDirectMethod(), Math.Max(GetCurrentPositionTicks(), _plan.ResumePositionTicks));
                    return;
                }
                catch (Exception directEx)
                {
                    LogService.Warning("Final direct/software fallback failed.", directEx);
                }
            }
            HideLoading();
            ShowError(reason + "自动兼容播放失败：" + ex.Message);
        }
        finally { _failureHandling = false; }
    }

    private async Task<(MediaProbeResult Result, double DurationMs)> DiagnoseActiveMediaAsync()
    {
        if (_activeMediaUri is null)
            return (new MediaProbeResult(false, null, "没有活动媒体地址", "播放器尚未建立媒体请求。", false), 0);

        var started = DateTime.UtcNow;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await _api.ProbeMediaUriAsync(_activeMediaUri, _plan.MediaSource.RequiredHttpHeaders, timeout.Token);
        var elapsed = (DateTime.UtcNow - started).TotalMilliseconds;
        NetworkDebugService.LogPlayerProbe(_activeMediaUri, result, elapsed);
        LogService.Info($"Media health probe: method={_method}; success={result.Success}; status={result.StatusCode?.ToString() ?? "none"}; summary={result.Summary}");
        return (result, elapsed);
    }

    private string BuildPlaybackDiagnosis(string reason, MediaProbeResult probe)
    {
        var vlcReason = GetLatestVlcError();
        if (probe.ServerOrUpstreamFailure)
        {
            return $"服务端或上游片源故障：{probe.Summary}。{probe.Detail} " +
                   "这不是本地显卡或播放器 UI 导致的；请更换媒体版本，或检查 Emby 转码日志与片源可用性。";
        }

        if (probe.Success)
        {
            var detail = string.IsNullOrWhiteSpace(vlcReason) ? reason.Trim() : vlcReason;
            return $"服务器已正常返回媒体数据，但本地 LibVLC 无法接管播放：{detail} " +
                   "已完成硬解、软解、兼容流及一次预热重试。";
        }

        return $"暂时无法判定故障归属：{probe.Summary}。{probe.Detail} " +
               (string.IsNullOrWhiteSpace(vlcReason) ? reason.Trim() : vlcReason);
    }

    private void LibVlc_Log(object? sender, LogEventArgs e)
    {
        if (e.Level is not (LogLevel.Warning or LogLevel.Error)) return;
        var message = SanitizeVlcLog($"{e.Module}: {e.Message}");
        lock (_vlcErrorGate)
        {
            _recentVlcErrors.Enqueue(message);
            while (_recentVlcErrors.Count > 12) _recentVlcErrors.Dequeue();
        }
        LogService.Warning($"LibVLC {e.Level}: {message}");
    }

    private string GetLatestVlcError()
    {
        lock (_vlcErrorGate)
            return _recentVlcErrors.LastOrDefault() ?? string.Empty;
    }

    private static string SanitizeVlcLog(string value)
    {
        var safe = System.Text.RegularExpressions.Regex.Replace(
            value,
            @"(?i)(api_key|access_token|token|sig|signature|X-Emby-Token|X-MediaBrowser-Token)\s*=\s*(?:""[^""]*""|[^&,\s]+)",
            "$1=***");
        safe = safe.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return safe.Length > 360 ? safe[..360] + "…" : safe;
    }

    private async Task SwitchToCompatibilityTranscodeAsync(long startTicks, Func<bool>? superseded = null, bool preservePause = false)
    {
        if (_plan.TranscodeUri is null)
        {
            throw new InvalidOperationException("服务器没有可尝试的兼容播放地址。");
        }

        try
        {
            if (_method == PlaybackMethod.Transcode)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await _api.StopActiveEncodingsAsync(timeout.Token); } catch { }
            }
            if (_closing || superseded?.Invoke() == true) return;
            if (preservePause) _pauseAfterMediaStart = _pauseRequested;
            StartMedia(_api.BuildTranscodeUri(_plan, Math.Max(0, startTicks)), PlaybackMethod.Transcode, startTicks);
            _ = ReportProgressSafeAsync("QualityChange");
        }
        catch (Exception ex)
        {
            _pauseAfterMediaStart = false;
            LogService.Warning("Compatibility transcoding fallback failed.", ex);
            throw;
        }
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        if (_closing || _isSeeking) return;
        if (_seekCommitInProgress)
        {
            // LibVLC resolves remote seeks asynchronously. Keep the UI anchored to the user's
            // requested timestamp instead of letting the 250 ms refresh loop snap it back.
            _viewModel.PositionSeconds = TimeSpan.FromTicks(Math.Max(0, _seekCommitTargetTicks)).TotalSeconds;
            UpdatePlaybackTimestampBubble(_viewModel.PositionSeconds);
            UpdateNetworkTelemetry();
            UpdateMuteButton();
            return;
        }
        var current = GetCurrentPositionTicks();
        var total = GetTotalTicks();
        if (total > 0)
            _viewModel.DurationSeconds = Math.Max(1, TimeSpan.FromTicks(total).TotalSeconds);
        _viewModel.PositionSeconds = TimeSpan.FromTicks(total > 0 ? Math.Min(current, total) : current).TotalSeconds;
        UpdateBufferVisualization();
        UpdateNetworkTelemetry();
        UpdateMuteButton();
        UpdatePlaybackTimestampBubble();
    }

    private async void ReportTimer_Tick(object? sender, EventArgs e) => await ReportProgressSafeAsync("TimeUpdate");

    private void TogglePlayback(bool showGesture)
    {
        if (_closing || _media is null || !_playingObserved) return;

        // Keep the existing demux/decoder clock and request an explicit state. Play() is
        // reserved for opening media, and IsPlaying can be false during buffering.
        var willPause = !_pauseRequested;
        _pauseRequested = willPause;
        _mediaPlayer.SetPause(willPause);
        if (showGesture) ShowPlaybackGesture(paused: willPause);
        // The control glyph follows VLC Playing/Paused acknowledgement.
        _ = ReportProgressSafeAsync(willPause ? "Pause" : "Unpause");
    }

    private void SetPlayPauseVisual(bool isPlaying) => _viewModel.IsPlaying = isPlaying;

    private void ShowPlaybackGesture(bool paused)
    {
        if (PlaybackGestureOverlay is null || PlaybackGestureBadge is null || PlaybackGesturePlayIcon is null || PlaybackGesturePauseIcon is null) return;

        var generation = ++_playbackGestureGeneration;
        PlaybackGesturePlayIcon.Visibility = paused ? Visibility.Collapsed : Visibility.Visible;
        PlaybackGesturePauseIcon.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        PlaybackGestureOverlay.Visibility = Visibility.Visible;

        PlaybackGestureBadge.BeginAnimation(OpacityProperty, null);
        PlaybackGestureScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
        PlaybackGestureScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
        PlaybackGestureBadge.Opacity = 0;
        PlaybackGestureScale.ScaleX = PlaybackGestureScale.ScaleY = 0.92;

        var easeOut = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        var easeIn = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn };

        var opacity = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(245),
            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
        };
        opacity.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(0.0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.Zero)));
        opacity.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(0.92, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(48)), easeOut));
        opacity.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(0.92, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(105))));
        opacity.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(0.0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(245)), easeIn));
        opacity.Completed += (_, _) =>
        {
            if (!_closing && generation == _playbackGestureGeneration && PlaybackGestureOverlay is not null)
            {
                PlaybackGestureOverlay.Visibility = Visibility.Collapsed;
                PlaybackGestureBadge.Opacity = 0;
            }
        };

        var scale = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(245),
            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
        };
        scale.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(0.92, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.Zero)));
        scale.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(1.035, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(82)), easeOut));
        scale.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(1.0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(210)), easeOut));

        PlaybackGestureBadge.BeginAnimation(OpacityProperty, opacity, System.Windows.Media.Animation.HandoffBehavior.SnapshotAndReplace);
        PlaybackGestureScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scale, System.Windows.Media.Animation.HandoffBehavior.SnapshotAndReplace);
        PlaybackGestureScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scale, System.Windows.Media.Animation.HandoffBehavior.SnapshotAndReplace);
    }

    private long GetCurrentPositionTicks()
    {
        if (_closing) return Math.Max(0, _lastPositionTicks);
        if (!_playingObserved) return Math.Max(0, _lastPositionTicks);
        var time = _mediaPlayer.Time;
        if (time < 0) return Math.Max(0, _lastPositionTicks);
        var ticks = time * TimeSpan.TicksPerMillisecond;
        _lastPositionTicks = Math.Max(0, _method == PlaybackMethod.Transcode ? _streamBaseTicks + ticks : ticks);
        return _lastPositionTicks;
    }

    private long GetTotalTicks()
    {
        var declared = Math.Max(0, _plan.Item.RunTimeTicks ?? _plan.MediaSource.RunTimeTicks ?? 0);
        return Math.Max(declared, _runtimeTotalTicks);
    }

    private PlaybackMethod GetDirectMethod() => _plan.MediaSource.SupportsDirectPlay && string.IsNullOrWhiteSpace(_plan.MediaSource.DirectStreamUrl) ? PlaybackMethod.DirectPlay : PlaybackMethod.DirectStream;

    private async void MediaVersionsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingMediaVersions || _switchingMediaSource || MediaVersionsComboBox.SelectedItem is not MediaSourceOption option) return;
        MediaVersionsComboBox.Tag = "版本";
        if (MediaSourceMatches(option.Source, _plan.MediaSource)) return;
        await SwitchMediaSourceAsync(option.Source);
    }

    private async Task SwitchMediaSourceAsync(MediaSourceInfo requestedSource)
    {
        if (_closing || _switchingEpisode || _switchingMediaSource || MediaSourceMatches(requestedSource, _plan.MediaSource)) return;

        _switchingMediaSource = true;
        MediaVersionsComboBox.IsEnabled = false;
        _viewModel.BeginInteraction();
        var oldPlan = _plan;
        var oldMethod = _method;
        var position = GetCurrentPositionTicks();
        var wasPlaying = !_pauseRequested;
        var oldAudio = FindSelectedStream(oldPlan.MediaSource, "Audio", _selectedAudioStreamIndex);
        var subtitlesWereOff = _selectedSubtitleStreamIndex is null;
        var oldSubtitle = FindSelectedStream(oldPlan.MediaSource, "Subtitle", _selectedSubtitleStreamIndex);

        try
        {
            ShowPlaybackChrome();
            ShowLoading("正在切换媒体版本…", new MediaSourceOption(requestedSource).Name);

            // Negotiate a fresh session at the current timestamp. This avoids reusing stale direct/
            // transcoding URLs and lets Emby return source-specific capabilities for the chosen file.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var playbackInfo = await _api.GetPlaybackInfoAsync(oldPlan.Item.Id, position, timeout.Token);
            if (_closing) return;

            var resolvedSource = FindEquivalentMediaSource(playbackInfo.MediaSources, requestedSource)
                                 ?? throw new EmbyApiException("服务器刷新 PlaybackInfo 后没有返回所选媒体版本。");
            if (string.IsNullOrWhiteSpace(resolvedSource.Id))
                throw new EmbyApiException("所选媒体版本缺少 MediaSourceId，无法安全切换。");
            var newPlan = _api.CreatePlaybackPlan(oldPlan.Item, playbackInfo, resolvedSource.Id);

            await ReportStoppedSafeAsync(oldPlan, position, oldMethod);
            if (oldMethod == PlaybackMethod.Transcode)
            {
                try { await _api.StopActiveEncodingsAsync(); } catch { }
            }

            _plan = newPlan;
            ResetPlanState(newPlan, position, preserveEpisodeContext: true);
            _selectedAudioStreamIndex = MatchStreamIndex(newPlan.MediaSource, "Audio", oldAudio, newPlan.MediaSource.DefaultAudioStreamIndex);
            _selectedSubtitleStreamIndex = subtitlesWereOff
                ? null
                : MatchStreamIndex(newPlan.MediaSource, "Subtitle", oldSubtitle,
                    newPlan.MediaSource.DefaultSubtitleStreamIndex is int subtitle && subtitle >= 0 ? subtitle : null);

            var total = GetTotalTicks();
            _viewModel.DurationSeconds = Math.Max(1, TimeSpan.FromTicks(total).TotalSeconds);
            _viewModel.PositionSeconds = TimeSpan.FromTicks(Math.Max(0, position)).TotalSeconds;
            ConfigureMediaVersionSelector();
            ApplyCapabilityVisibility();

            _pauseAfterMediaStart = !wasPlaying;
            StartCurrentPlan(position);
            LogService.Info($"Media source switched: item={newPlan.Item.Id}; source={newPlan.MediaSource.Id ?? newPlan.MediaSource.Name}; position={position}");
        }
        catch (Exception ex)
        {
            _pauseAfterMediaStart = false;
            HideLoading();
            ShowError("切换媒体版本失败：" + ex.Message);
            LogService.Warning("Unable to switch media source.", ex);

            // Restore selector to the actually playing source when negotiation failed.
            _plan = oldPlan;
            ConfigureMediaVersionSelector();
        }
        finally
        {
            _switchingMediaSource = false;
            MediaVersionsComboBox.IsEnabled = true;
            _viewModel.EndInteraction();
            ShowPlaybackChrome();
        }
    }

    private async void TranscodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUseTranscoding())
        {
            ApplyCapabilityVisibility();
            ShowError("当前服务器或账号没有提供转码能力。播放器会继续使用原画直连。");
            return;
        }
        var position = GetCurrentPositionTicks();
        if (_method == PlaybackMethod.Transcode)
        {
            try { await _api.StopActiveEncodingsAsync(); } catch { }
            StartMedia(_plan.DirectUri, GetDirectMethod(), position);
            await ReportProgressSafeAsync("QualityChange");
        }
        else await SwitchToTranscodeAsync(position);
        ShowPlaybackChrome();
    }

    private async Task SwitchToTranscodeAsync(long startTicks)
    {
        if (!CanUseTranscoding()) { ShowError("当前媒体源不支持服务端转码。"); return; }
        try
        {
            TranscodeButton.IsEnabled = false;
            if (_method == PlaybackMethod.Transcode) { try { await _api.StopActiveEncodingsAsync(); } catch { } }
            StartMedia(_api.BuildTranscodeUri(_plan, Math.Max(0, startTicks)), PlaybackMethod.Transcode, startTicks);
            await ReportProgressSafeAsync("QualityChange");
        }
        catch (Exception ex) { ShowError("无法启动服务端转码：" + ex.Message); }
        finally { TranscodeButton.IsEnabled = true; }
    }

    private void ShowLoading(string title, string? detail = null, float? cachePercent = null)
    {
        if (LoadingOverlay is null) return;
        LoadingText.Text = title;
        LoadingDetailText.Text = detail ?? string.Empty;
        if (cachePercent is float percent)
        {
            var safe = Math.Clamp(percent, 0f, 100f);
            BufferCacheProgress.Value = safe;
            BufferCacheProgress.Visibility = Visibility.Visible;
            BufferCacheText.Text = $"缓冲 {safe:0}%";
            BufferCacheText.Visibility = Visibility.Visible;
        }
        else
        {
            BufferCacheProgress.Visibility = Visibility.Collapsed;
            BufferCacheText.Visibility = Visibility.Collapsed;
        }
        _loadingGeneration++;
        LoadingOverlay.BeginAnimation(OpacityProperty, null);
        LoadingOverlay.Opacity = 1;
        LoadingOverlay.Visibility = Visibility.Visible;
    }

    private void HideLoading()
    {
        if (LoadingOverlay is null || LoadingOverlay.Visibility != Visibility.Visible) return;
        var generation = ++_loadingGeneration;
        var animation = new System.Windows.Media.Animation.DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(160),
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        animation.Completed += (_, _) =>
        {
            if (generation == _loadingGeneration && _bufferingPercent >= 99.5f && LoadingOverlay is not null)
            {
                LoadingOverlay.Visibility = Visibility.Collapsed;
                LoadingOverlay.Opacity = 1;
            }
        };
        LoadingOverlay.BeginAnimation(OpacityProperty, animation);
    }

    private void UpdateBufferVisualization()
    {
        if (BufferedProgressRail is null || TimelineRailHost is null || TimelineRailHost.ActualWidth <= 0) return;
        var total = GetTotalTicks();
        if (total <= 0)
        {
            BufferedProgressRail.Width = 0;
            BufferedProgressRail.Margin = new Thickness(0);
            return;
        }

        var current = Math.Clamp(_lastPositionTicks, 0, total);
        // LibVLC exposes the fill percentage of its network cache, not a fake "downloaded movie"
        // percentage. Reflect that honestly as a small buffered-ahead region on the timeline.
        var cacheRatio = Math.Clamp(_bufferingPercent / 100.0, 0.0, 1.0);
        var aheadTicks = (long)(_activeNetworkCachingMilliseconds * TimeSpan.TicksPerMillisecond * cacheRatio);
        var bufferedThrough = Math.Min(total, current + aheadTicks);
        var railWidth = TimelineRailHost.ActualWidth;
        BufferedProgressRail.Margin = new Thickness(railWidth * current / total, 0, 0, 0);
        BufferedProgressRail.Width = railWidth * (bufferedThrough - current) / total;
    }

    private void ResetNetworkTelemetry()
    {
        _lastNetworkReadBytes = 0;
        _lastNetworkSampleUtc = DateTime.MinValue;
        _smoothedNetworkBytesPerSecond = 0;
        _networkSampleReady = false;
        _viewModel.NetworkRateText = "↓ 检测中";
        if (NetworkTelemetryBorder is not null) NetworkTelemetryBorder.Visibility = Visibility.Collapsed;
    }

    private void UpdateNetworkTelemetry()
    {
        if (_media is null || NetworkTelemetryBorder is null) return;

        try
        {
            var now = DateTime.UtcNow;
            var readBytes = _cachedInput?.NetworkBytes ?? _media.Statistics.ReadBytes;

            if (!_networkSampleReady)
            {
                _lastNetworkReadBytes = readBytes;
                _lastNetworkSampleUtc = now;
                _networkSampleReady = true;
                NetworkTelemetryBorder.Visibility = Visibility.Visible;
                _viewModel.NetworkRateText = "↓ 检测中";
                return;
            }

            var elapsed = (now - _lastNetworkSampleUtc).TotalSeconds;
            if (elapsed < 0.8) return;

            var delta = readBytes - _lastNetworkReadBytes;
            _lastNetworkReadBytes = readBytes;
            _lastNetworkSampleUtc = now;

            if (delta < 0)
            {
                _smoothedNetworkBytesPerSecond = 0;
                _viewModel.NetworkRateText = "↓ 检测中";
                return;
            }

            var instant = delta / Math.Max(0.1, elapsed);
            if (_smoothedNetworkBytesPerSecond <= 0)
                _smoothedNetworkBytesPerSecond = instant;
            else
            {
                var alpha = instant > _smoothedNetworkBytesPerSecond ? 0.42 : 0.18;
                _smoothedNetworkBytesPerSecond += (instant - _smoothedNetworkBytesPerSecond) * alpha;
            }

            NetworkTelemetryBorder.Visibility = Visibility.Visible;
            _viewModel.NetworkRateText = "↓ " + FormatNetworkRate(_smoothedNetworkBytesPerSecond);

        }
        catch
        {
            // Telemetry is advisory. Playback must never fail because statistics are unavailable.
        }
    }

    private static string FormatNetworkRate(double bytesPerSecond)
    {
        bytesPerSecond = Math.Max(0, bytesPerSecond);
        if (bytesPerSecond >= 1024 * 1024)
            return $"{bytesPerSecond / (1024 * 1024):0.00} MB/s";
        if (bytesPerSecond >= 1024)
            return $"{bytesPerSecond / 1024:0} KB/s";
        return $"{bytesPerSecond:0} B/s";
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private static string FormatTime(long ticks)
    {
        var value = TimeSpan.FromTicks(Math.Max(0, ticks));
        return value.TotalHours >= 1 ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}" : $"{value.Minutes:00}:{value.Seconds:00}";
    }

    private static string BuildBottomTitle(EmbyItem item)
    {
        if (IsEpisode(item))
        {
            var episode = item.IndexNumber is int episodeNumber ? $"E{episodeNumber:00}" : null;
            var season = item.ParentIndexNumber is int seasonNumber ? $"S{seasonNumber:00}" : null;
            var prefix = string.Concat(season, episode);
            var series = string.IsNullOrWhiteSpace(item.SeriesName) ? item.Name : item.SeriesName;
            return string.IsNullOrWhiteSpace(prefix) ? series ?? item.Name : $"{series}  {prefix}";
        }
        return item.Name;
    }
}
