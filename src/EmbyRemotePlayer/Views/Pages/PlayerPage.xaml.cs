using System.Runtime.InteropServices;
using System.Windows.Interop;
using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using EmbyRemotePlayer.ViewModels;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// PlayerPage · 核心分部（partial）。
/// v0.13 起播放器不再是独立窗口，而是壳窗口内的全幅页面控件（Netflix 式内嵌播放）：
/// 全屏/最小化/关闭等窗口级操作全部经 <see cref="Shell"/> 委托给宿主 MainWindow。
/// 功能域拆分在相邻分部文件：Playback（媒体流生命周期与故障恢复链）、
/// Seek（进度管线）、Tracks（音轨/字幕/速度/音量与进度上报）、
/// Episodes（剧集上下文与连播）、Input（Win32 光标/点击命中/全屏/快捷键）。
/// </summary>
public partial class PlayerPage : UserControl
{
    /// <summary>宿主壳窗口；全屏/最小化/关闭等窗口级操作经它委托。</summary>
    public MainWindow? Shell { get; set; }

    /// <summary>关闭流水线（停流上报 + VLC 释放）完成后触发，壳据此恢复主界面。</summary>
    public event EventHandler? Closed;

    private Window? OwnerWindow => Shell;
    private Task? _closeTask;

    // ── 拖动预览（Trickplay → 章节插图 → 纯时间 三级降级）──
    private TrickplayManifest? _trickplay;
    private BitmapSource? _trickplaySprite;
    private string? _trickplayItemId;
    private readonly Dictionary<int, BitmapSource> _tileCache = new();
    private List<(long StartTicks, int ChapterIndex)>? _chapterMarks;
    private readonly Dictionary<int, BitmapSource> _chapterImageCache = new();
    private readonly HashSet<int> _chapterImagePending = new();
    private readonly HashSet<int> _tileBlack = new();

    private readonly EmbyApiClient _api;
    private PlaybackPlan _plan;
    private readonly HashSet<string> _playedItemIds = new(StringComparer.Ordinal);
    public string CurrentItemId => _plan.Item.Id;
    public IReadOnlyCollection<string> PlayedItemIds => _playedItemIds;
    private readonly AppSettings _settings;
    private readonly Action _saveSettings;
    private readonly LibVLC _libVlc;
    private readonly VlcMediaPlayer _mediaPlayer;
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _reportTimer;
    private readonly DispatcherTimer _startupTimer;
    private readonly DispatcherTimer _cursorTimer;
    private readonly PlayerViewModel _viewModel;

    private Media? _media;
    private PlaybackMethod _method = PlaybackMethod.DirectPlay;
    private long _streamBaseTicks;
    private long _pendingSeekTicks;
    private long _lastPositionTicks;
    private long _runtimeTotalTicks;
    private bool _isSeeking;
    private bool _updatingAudioTracks;
    private bool _updatingSubtitleTracks;
    private bool _updatingMediaVersions;
    private bool _switchingMediaSource;
    private bool _pauseAfterMediaStart;
    private bool _startedReported;
    private bool _fallbackAttempted;
    private bool _softwareDecodeFallbackAttempted;
    private bool _forceSoftwareDecode;
    private bool _failureHandling;
    private bool _closing;
    private bool _playingObserved;
    private bool _isFullscreen;
    private bool _switchingEpisode;
    private bool _autoPlayNextEpisode = true;
    private bool _allowTranscodingByPolicy = true;
    private int? _selectedAudioStreamIndex;
    private int? _selectedSubtitleStreamIndex;
    private WindowStyle _previousWindowStyle;
    private WindowState _previousWindowState;
    private ResizeMode _previousResizeMode;
    private bool _previousTopmost;
    private System.Windows.Shell.WindowChrome? _previousWindowChrome;
    private NativeRect _previousNativeWindowRect;
    private bool _hasPreviousNativeWindowRect;
    private CancellationTokenSource? _episodeLoadCts;
    private EmbyItem? _previousEpisode;
    private EmbyItem? _nextEpisode;
    private NativePoint _lastCursorPosition;
    private bool _hasCursorPosition;
    private bool _lastLeftButtonDown;
    private bool _thumbSeekDrag;
    private long _seekDragTargetTicks;
    private bool _seekCommitInProgress;
    private long _seekCommitTargetTicks;
    private bool _videoClickCandidate;
    private NativePoint _videoClickDownPoint;
    private DateTime _videoClickDownUtc;
    private int _playbackGestureGeneration;
    private int _seekOperationGeneration;
    private bool _pauseRequested;
    private float _bufferingPercent = 100f;
    private int _activeNetworkCachingMilliseconds;
    private bool _defaultExternalSubtitleAttached;
    private int _loadingGeneration;
    private Uri? _activeMediaUri;
    private int _mediaGeneration;
    private int _deferredFailureGeneration = -1;
    private DateTime _acceptFailureEventsAfterUtc;
    private bool _probeRecoveryAttempted;
    private readonly Queue<string> _recentVlcErrors = new();
    private readonly object _vlcErrorGate = new();

    // Live stream telemetry is sampled from LibVLC's cumulative media read statistics.
    // We deliberately compute bytes/second ourselves so the UI can display familiar KB/s / MB/s.
    private long _lastNetworkReadBytes;
    private DateTime _lastNetworkSampleUtc;
    private double _smoothedNetworkBytesPerSecond;
    private bool _networkSampleReady;

    public static async Task<PlayerPage> CreateAsync(EmbyApiClient api, PlaybackPlan plan,
        AppSettings settings, Action saveSettings, CancellationToken token)
    {
        var hardwareDecoding = settings.HardwareDecoding;
        var libVlc = await Task.Run(() => CreateLibVlc(hardwareDecoding), token);
        try
        {
            token.ThrowIfCancellationRequested();
            return new PlayerPage(api, plan, settings, saveSettings, libVlc);
        }
        catch
        {
            libVlc.Dispose();
            throw;
        }
    }

    private static LibVLC CreateLibVlc(bool hardwareDecoding)
    {
        InitializeLibVlcCore();
        var vlcArgs = hardwareDecoding
            ? new[] { "--avcodec-hw=any", "--no-video-title-show", "--http-reconnect" }
            : new[] { "--avcodec-hw=none", "--no-video-title-show", "--http-reconnect" };
        try
        {
            return new LibVLC(vlcArgs);
        }
        catch (Exception ex)
        {
            LogService.Warning("Failed to initialize LibVLC with configured args; falling back to safe arguments.", ex);
            try
            {
                return new LibVLC("--no-video-title-show", "--http-reconnect");
            }
            catch (Exception fallbackEx)
            {
                LogService.Warning("Failed to initialize LibVLC with fallback args; trying parameterless constructor.", fallbackEx);
                return new LibVLC();
            }
        }
    }

    private PlayerPage(EmbyApiClient api, PlaybackPlan plan, AppSettings settings, Action saveSettings, LibVLC libVlc)
    {
        _api = api;
        _plan = plan;
        _playedItemIds.Add(plan.Item.Id);
        _settings = settings;
        _saveSettings = saveSettings;
        InitializeComponent();
        PlaybackSurface.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(ReturnFocusAfterPointerRelease), handledEventsToo: true);

        _libVlc = libVlc;
        _libVlc.Log += LibVlc_Log;
        // 历史遗留：媒体启动失败时 VLC 音量读数可能是 -1，曾被原样存盘导致永久静音。
        // 载入时负值一律回退 80，读写全程钳位 0-100。
        var savedVolume = settings.PreferredVolume < 0 ? 80 : Math.Clamp(settings.PreferredVolume, 0, 100);
        _mediaPlayer = new VlcMediaPlayer(_libVlc)
        {
            NetworkCaching = checked((uint)Math.Max(0, settings.NetworkCachingMilliseconds)),
            Volume = savedVolume
        };
        VideoView.MediaPlayer = _mediaPlayer;

        _mediaPlayer.Opening += MediaPlayer_Opening;
        _mediaPlayer.Buffering += MediaPlayer_Buffering;
        _mediaPlayer.Playing += MediaPlayer_Playing;
        _mediaPlayer.Paused += MediaPlayer_Paused;
        _mediaPlayer.TimeChanged += MediaPlayer_TimeChanged;
        _mediaPlayer.LengthChanged += MediaPlayer_LengthChanged;
        _mediaPlayer.EndReached += MediaPlayer_EndReached;
        _mediaPlayer.EncounteredError += MediaPlayer_EncounteredError;

        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, UiTimer_Tick, Dispatcher);
        _reportTimer = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Background, ReportTimer_Tick, Dispatcher);
        // 10s is enough to distinguish "server is slow" from "stream will never start"; 18s
        // only stretched the visible dead time before the recovery chain kicked in.
        _startupTimer = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Background, StartupTimer_Tick, Dispatcher);
        // 60 Hz input polling keeps native LibVLC HWND clicks feeling immediate without tying playback
        // feedback to the slower metadata/UI refresh timer.
        _cursorTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, CursorTimer_Tick, Dispatcher);

        _viewModel = new PlayerViewModel(
            togglePlayback: () => TogglePlayback(showGesture: true),
            seekBackward: () => SeekRelative(-10),
            seekForward: () => SeekRelative(10),
            toggleMute: ToggleMute,
            toggleFullscreen: ToggleFullscreen,
            close: () => Shell?.ClosePlayer(),
            minimize: () => { if (Shell is not null) Shell.WindowState = WindowState.Minimized; },
            volumeChanged: ApplyVolumeFromViewModel);
        DataContext = _viewModel;
        _viewModel.Volume = savedVolume;
        ApplyVolumeFromViewModel(savedVolume);
        // A pointer resting anywhere on the chrome (left controls, slider, title bar, episode
        // panel) must keep the chrome alive; without this the 3s timer faded controls out from
        // under a stationary cursor and the next click fell through to the video surface.
        _viewModel.KeepVisibleCheck = () =>
            ControlsPanel.IsMouseOver || TitleBarPanel.IsMouseOver || EpisodePanel.Visibility == Visibility.Visible
            || (_keyboardNavigatingControls && (ControlsPanel.IsKeyboardFocusWithin || TitleBarPanel.IsKeyboardFocusWithin));

        ResetPlanState(plan);
    }

    private void PlayerWindow_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyResponsivePlayerMetrics(e.NewSize.Width, e.NewSize.Height);

    private void ApplyResponsivePlayerMetrics(double width, double height)
    {
        if (width <= 0 || height <= 0) return;
        var compact = width < 1180 || height < 700;
        var spacious = width >= 1800 && height >= 950;
        // Netflix 式底栏：时间轴贴窗口最底边、全宽，因此 ControlsPanel 自身外边距归零，
        // 侧向留白由按钮行（XAML 内 Margin=28）承担。
        ControlsPanel.Margin = new Thickness(0);
        TitleBarPanel.Margin = compact ? new Thickness(12, 2, 12, 0) : spacious ? new Thickness(28, 8, 28, 0) : new Thickness(18, 4, 18, 0);
        TitleText.FontSize = compact ? 16 : spacious ? 20 : 18;
        CurrentTimeText.FontSize = compact ? 11 : spacious ? 13 : 12;
        EpisodePanel.Width = compact ? 338 : spacious ? 420 : 388;
        EpisodePanel.Margin = compact ? new Thickness(0, 62, 10, 112) : spacious ? new Thickness(0, 78, 20, 146) : new Thickness(0, 70, 14, 134);
        var reservedSide = Math.Max(LeftControlsGroup?.ActualWidth ?? 0, RightControlsGroup?.ActualWidth ?? 0);
        var availableForTitle = Math.Max(140, width - reservedSide * 2 - 48);
        BottomTitleText.MaxWidth = compact
            ? Math.Min(360, availableForTitle)
            : spacious ? Math.Min(760, availableForTitle) : Math.Min(560, availableForTitle);

        // The side groups can settle one render after a DPI/fullscreen resize. Re-evaluate only
        // the centered title constraint; this never changes window geometry.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || BottomTitleText is null) return;
            var side = Math.Max(LeftControlsGroup?.ActualWidth ?? 0, RightControlsGroup?.ActualWidth ?? 0);
            var available = Math.Max(140, ActualWidth - side * 2 - 48);
            BottomTitleText.MaxWidth = compact ? Math.Min(360, available) : spacious ? Math.Min(760, available) : Math.Min(560, available);
            UpdatePlaybackTimestampBubble();
        }), DispatcherPriority.Render);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyResponsivePlayerMetrics(ActualWidth, ActualHeight);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (_closing) return;

        ConfigurePlanUi();
        var speeds = new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0 };
        SpeedComboBox.ItemsSource = speeds.Select(value => new SpeedOption(value)).ToList();
        SpeedComboBox.SelectedItem = SpeedComboBox.Items.Cast<SpeedOption>().OrderBy(option => Math.Abs(option.Value - _settings.PlaybackSpeed)).First();

        PositionSlider.AddHandler(System.Windows.Controls.Primitives.Thumb.DragStartedEvent, new System.Windows.Controls.Primitives.DragStartedEventHandler(PositionThumb_DragStarted), true);
        PositionSlider.AddHandler(System.Windows.Controls.Primitives.Thumb.DragDeltaEvent, new System.Windows.Controls.Primitives.DragDeltaEventHandler(PositionThumb_DragDelta), true);
        PositionSlider.AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent, new System.Windows.Controls.Primitives.DragCompletedEventHandler(PositionThumb_DragCompleted), true);
        AttachSeekRailHandlers();

        ShowLoading("正在准备播放…", "正在连接媒体服务器");
        try { StartCurrentPlan(_plan.ResumePositionTicks); }
        catch (Exception ex) { await HandlePlaybackFailureAsync("无法启动媒体流：" + ex.Message + " "); }
        if (_closing) return;

        _uiTimer.Start();
        _reportTimer.Start();
        _cursorTimer.Start();
        ShowPlaybackChrome();
        _ = LoadUserPlaybackPreferencesAsync();
        _ = LoadEpisodeContextAsync();
    }

    private void ResetPlanState(PlaybackPlan plan, long? initialPositionTicks = null, bool preserveEpisodeContext = false)
    {
        _selectedAudioStreamIndex = plan.MediaSource.DefaultAudioStreamIndex;
        _selectedSubtitleStreamIndex = plan.MediaSource.DefaultSubtitleStreamIndex is int sub && sub >= 0 ? sub : null;
        _runtimeTotalTicks = 0;
        _lastPositionTicks = Math.Max(0, initialPositionTicks ?? plan.ResumePositionTicks);
        _streamBaseTicks = 0;
        _pendingSeekTicks = 0;
        _pauseAfterMediaStart = false;
        _startedReported = false;
        _playingObserved = false;
        _fallbackAttempted = false;
        _softwareDecodeFallbackAttempted = false;
        _forceSoftwareDecode = false;
        _failureHandling = false;
        _bufferingPercent = 0f;
        _activeNetworkCachingMilliseconds = 0;
        _defaultExternalSubtitleAttached = false;
        _activeMediaUri = null;
        _cacheBypassUri = null;
        _mediaGeneration++;
        _deferredFailureGeneration = -1;
        _acceptFailureEventsAfterUtc = DateTime.MinValue;
        _probeRecoveryAttempted = false;
        lock (_vlcErrorGate) _recentVlcErrors.Clear();
        ResetNetworkTelemetry();
        if (!preserveEpisodeContext)
        {
            _previousEpisode = null;
            _nextEpisode = null;
        }
    }

    private void ConfigurePlanUi()
    {
        if (OwnerWindow is not null)
            OwnerWindow.Title = _plan.Item.Name + " — Emby Remote Player";
        _viewModel.Title = _plan.Item.Name;
        _viewModel.BottomTitle = BuildBottomTitle(_plan.Item);
        var total = GetTotalTicks();
        _viewModel.DurationSeconds = Math.Max(1, TimeSpan.FromTicks(total).TotalSeconds);
        _viewModel.PositionSeconds = Math.Min(_viewModel.DurationSeconds, TimeSpan.FromTicks(Math.Max(0, _plan.ResumePositionTicks)).TotalSeconds);
        EpisodeButton.Visibility = IsEpisode(_plan.Item) ? Visibility.Visible : Visibility.Collapsed;
        EpisodePanel.Visibility = Visibility.Collapsed;
        EpisodeItemsControl.ItemsSource = null;
        EpisodePanelTitleText.Text = IsEpisode(_plan.Item) ? "正在加载剧集…" : string.Empty;
        ConfigureMediaVersionSelector();
        ApplyCapabilityVisibility();
        _ = LoadSeekPreviewsAsync(_plan.Item.Id);
    }

    public void Close() => _ = CloseAsync();

    internal Task CloseAsync() => _closeTask ??= CloseCoreAsync();

    private async Task CloseCoreAsync()
    {
        OnClosing();
        await OnClosedAsync();
    }

    private void OnClosing()
    {
        _lastPositionTicks = GetCurrentPositionTicks();
        _closing = true;
        if (_isFullscreen) ExitTrueFullscreen();
        _episodeLoadCts?.Cancel();
        _startupTimer.Stop();
        _uiTimer.Stop();
        _reportTimer.Stop();
        _cursorTimer.Stop();
        _trickplaySprite = null;
        _trickplay = null;
        _tileCache.Clear();
        _tileBlack.Clear();
        _chapterImageCache.Clear();
        CloseSettingsHub();
        CloseSelectorPopups();
        _viewModel.Dispose();
        if (_media is not null)
        {
            try { SavePreferredVolume(); }
            catch (Exception ex) { LogService.Warning("Unable to save playback volume during close.", ex); }
        }
        _cachedInput?.Cancel();
        if (_media is not null) _mediaPlayer.Stop();
    }

    private async Task OnClosedAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (_media is not null)
            {
                try
                {
                    await _api.ReportPlaybackStoppedAsync(new PlaybackReport(_plan.Item.Id, _plan.MediaSource.Id ?? _plan.Item.Id, _plan.PlaySessionId,
                        _lastPositionTicks, false, _viewModel.IsMuted, _viewModel.IsMuted ? 0 : _lastAudibleVolume, _method), timeout.Token);
                }
                catch (Exception ex) { LogService.Warning("Playback stop report failed.", ex); }
            }
            if (_method == PlaybackMethod.Transcode)
            {
                using var encodingTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _api.StopActiveEncodingsAsync(encodingTimeout.Token);
            }
        }
        catch { }
        finally
        {
            _episodeLoadCts?.Dispose();
            VideoView.MediaPlayer = null;
            _mediaPlayer.Media = null;
            _media?.Dispose();
            ReleaseCachedInput();
            _mediaPlayer.Opening -= MediaPlayer_Opening;
            _mediaPlayer.Buffering -= MediaPlayer_Buffering;
            _mediaPlayer.Playing -= MediaPlayer_Playing;
            _mediaPlayer.Paused -= MediaPlayer_Paused;
            _mediaPlayer.TimeChanged -= MediaPlayer_TimeChanged;
            _mediaPlayer.LengthChanged -= MediaPlayer_LengthChanged;
            _mediaPlayer.EndReached -= MediaPlayer_EndReached;
            _mediaPlayer.EncounteredError -= MediaPlayer_EncounteredError;
            _mediaPlayer.Dispose();
            _libVlc.Log -= LibVlc_Log;
            _libVlc.Dispose();
            Closed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 拖动预览数据装载：优先 Emby Trickplay 雪碧图（4.8+），不可用时回退章节插图。
    /// 全程 try/catch 静默，任何失败都只是“没有缩略图”，绝不影响播放。
    /// </summary>
    private async Task LoadSeekPreviewsAsync(string itemId)
    {
        if (_trickplayItemId == itemId) return;
        _trickplay = null;
        _trickplaySprite = null;
        _tileCache.Clear();
        _chapterMarks = null;
        _chapterImageCache.Clear();
        _chapterImagePending.Clear();
        _trickplayItemId = itemId;

        try
        {
            var manifest = await _api.GetTrickplayManifestAsync(itemId, CancellationToken.None).ConfigureAwait(false);
            if (manifest is not null)
            {
                var bytes = await _api.DownloadTrickplayTilesAsync(itemId, manifest.Level, CancellationToken.None).ConfigureAwait(false);
                if (bytes.Length == 0) return;

                var sprite = new BitmapImage();
                using (var ms = new MemoryStream(bytes))
                {
                    sprite.BeginInit();
                    sprite.CacheOption = BitmapCacheOption.OnLoad;
                    sprite.DecodePixelWidth = Math.Min(manifest.TileWidth * manifest.Columns, 1280);
                    sprite.StreamSource = ms;
                    sprite.EndInit();
                }
                sprite.Freeze();

                // 语义校验：解码后的宽高比必须与清单网格（列数×格宽 : 行数×格高）吻合，
                // 否则说明字段语义与预期不符 → 裁切必然切进黑区，弃用并走章节降级。
                var expectedW = (double)manifest.TileWidth * manifest.Columns;
                var expectedH = (double)manifest.TileHeight * manifest.Rows;
                var actualRatio = sprite.PixelWidth / (double)sprite.PixelHeight;
                var expectedRatio = expectedW / expectedH;
                if (sprite.PixelWidth < 64 || sprite.PixelHeight < 36 ||
                    Math.Abs(actualRatio - expectedRatio) / expectedRatio > 0.02)
                {
                    LogService.Info($"Trickplay sprite shape mismatch (got {sprite.PixelWidth}x{sprite.PixelHeight}, expected ratio {expectedRatio:0.###}); falling back to chapter previews.");
                }
                else
                {
                    _trickplay = manifest;
                    _trickplaySprite = sprite;
                    LogService.Info($"Trickplay previews ready: {manifest.Columns}x{manifest.Rows} tiles of {manifest.TileWidth}x{manifest.TileHeight}, interval {manifest.IntervalMs}ms.");
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Info($"Trickplay load failed, falling back to chapter previews. {ex.Message}");
        }

        // 降级：章节插图（预取首页即可，其余按需）
        try
        {
            var item = await _api.GetItemAsync(itemId, CancellationToken.None).ConfigureAwait(false);
            _chapterMarks = (item.Chapters ?? [])
                .Where(c => c.StartPositionTicks > 0)
                .Select((c, i) => (c.StartPositionTicks, i))
                .ToList();
        }
        catch (Exception ex)
        {
            LogService.Info($"Chapter preview fallback unavailable. {ex.Message}");
        }
    }

    /// <summary>瓦片降采样亮度检测：接近纯黑视为无效（空瓦片/越界裁切），宁可不显示。</summary>
    private static bool IsNearBlack(BitmapSource src)
    {
        try
        {
            var small = new TransformedBitmap(src, new System.Windows.Media.ScaleTransform(16.0 / src.PixelWidth, 9.0 / src.PixelHeight));
            small.Freeze();
            var px = new byte[16 * 9 * 4];
            small.CopyPixels(px, px.Length, 0);
            double sum = 0;
            for (var i = 0; i < px.Length; i += 4) sum += (px[i] + px[i + 1] + px[i + 2]) / 3.0;
            return sum / (16 * 9) < 6.0;
        }
        catch { return true; }
    }

    /// <summary>给定秒数的预览缩略图；未就绪返回 null（气泡仍显示时间）。</summary>
    private BitmapSource? ResolveSeekPreviewThumb(double seconds)
    {
        if (_trickplay is { } tp && _trickplaySprite is { } sprite)
        {
            var index = Math.Clamp((int)(seconds * 1000 / tp.IntervalMs), 0, tp.ThumbnailCount - 1);
            if (_tileBlack.Contains(index)) return null;
            if (_tileCache.TryGetValue(index, out var cached)) return cached;

            // 行列由解码后的雪碧图实际尺寸反推（DecodePixelWidth 等比缩放不影响网格划分）
            int cols = Math.Max(1, tp.Columns);
            int totalRows = (int)Math.Ceiling(sprite.PixelHeight / (sprite.PixelWidth * (double)tp.TileHeight / tp.TileWidth));
            if (totalRows <= 0) { _tileBlack.Add(index); return null; }

            int col = index % cols;
            int row = Math.Min(index / cols, totalRows - 1);

            var rect = new Int32Rect(
                (int)Math.Round(col * (double)sprite.PixelWidth / cols),
                (int)Math.Round(row * (double)sprite.PixelHeight / totalRows),
                Math.Max(1, (int)Math.Round((double)sprite.PixelWidth / cols) - 1),
                Math.Max(1, (int)Math.Round((double)sprite.PixelHeight / totalRows) - 1));
            if (rect.X + rect.Width > sprite.PixelWidth || rect.Y + rect.Height > sprite.PixelHeight) { _tileBlack.Add(index); return null; }

            var tile = new CroppedBitmap(sprite, rect);
            if (IsNearBlack(tile)) { _tileBlack.Add(index); return null; }
            tile.Freeze();
            _tileCache[index] = tile;
            return tile;
        }

        if (_chapterMarks is { Count: > 0 } marks)
        {
            var secondsTicks = (long)(seconds * TimeSpan.TicksPerSecond);
            var candidate = marks.LastOrDefault(m => m.StartTicks <= secondsTicks);
            if (candidate == default) return null;
            var chapterIndex = candidate.ChapterIndex;
            if (_chapterImageCache.TryGetValue(chapterIndex, out var img)) return img;
            if (_chapterImagePending.Add(chapterIndex))
            {
                var itemId = _plan.Item.Id;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var bytes = await _api.DownloadChapterImageAsync(itemId, chapterIndex, 320).ConfigureAwait(false);
                        var img2 = new BitmapImage();
                        using (var ms = new MemoryStream(bytes))
                        {
                            img2.BeginInit();
                            img2.CacheOption = BitmapCacheOption.OnLoad;
                            img2.DecodePixelWidth = 320;
                            img2.StreamSource = ms;
                            img2.EndInit();
                        }
                        img2.Freeze();
                        if (!IsNearBlack(img2)) _chapterImageCache[chapterIndex] = img2;
                    }
                    catch { }
                    finally { _chapterImagePending.Remove(chapterIndex); }
                });
            }
            return null;
        }
        return null;
    }

    private static bool _libVlcInitialized;
    private static void InitializeLibVlcCore()
    {
        if (_libVlcInitialized) return;
        try
        {
            Core.Initialize();
            _libVlcInitialized = true;
        }
        catch (Exception ex)
        {
            LogService.Warning("Core.Initialize() default resolution failed; attempting fallback path search.", ex);
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var arch = Environment.Is64BitProcess ? "win-x64" : "win-x86";
            var candidates = new[]
            {
                Path.Combine(baseDir, "libvlc", arch),
                Path.Combine(baseDir, "libvlc"),
                Path.Combine(baseDir, "..", "..", "..", "..", "dist", "app", "libvlc", arch),
                Path.Combine(baseDir, "..", "..", "..", "..", "artifacts", "bin", "EmbyRemotePlayer", "release", "libvlc", arch)
            };
            var resolved = candidates.FirstOrDefault(p => File.Exists(Path.Combine(p, "libvlc.dll")));
            if (resolved != null)
            {
                Core.Initialize(resolved);
                _libVlcInitialized = true;
            }
            else
            {
                throw;
            }
        }
    }
}
