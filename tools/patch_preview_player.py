import io

# ── PlayerPage.xaml：预览气泡加缩略图 ──
p = 'Views/Pages/PlayerPage.xaml'
s = io.open(p, encoding='utf-8').read()
old = '''                            <Border x:Name="SeekPreviewBubble" Visibility="Collapsed" Canvas.Top="-36" Background="#E6101622" BorderBrush="#504D8DFF" BorderThickness="1" CornerRadius="8" Padding="10,4" MinWidth="60">
                                <TextBlock x:Name="SeekPreviewText" Text="00:00" Foreground="White" FontSize="11.5" FontWeight="Bold" HorizontalAlignment="Center"/>
                            </Border>'''
assert old in s
new = '''                            <Border x:Name="SeekPreviewBubble" Visibility="Collapsed" Background="#E6101622" BorderBrush="#504D8DFF" BorderThickness="1" CornerRadius="8" Padding="6" MinWidth="60">
                                <StackPanel>
                                    <Image x:Name="SeekPreviewImage" Width="160" Height="90" Stretch="UniformToFill" Visibility="Collapsed"
                                           RenderOptions.BitmapScalingMode="HighQuality" Margin="0,0,0,4"/>
                                    <TextBlock x:Name="SeekPreviewText" Text="00:00" Foreground="White" FontSize="11.5" FontWeight="Bold" HorizontalAlignment="Center" Margin="0,0,0,2"/>
                                </StackPanel>
                            </Border>'''
assert old in s, 'preview bubble not found'
s = s.replace(old, new)
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('bubble ok')

# ── PlayerPage.xaml.cs core：Trickplay/章节预览加载与解析 ──
p = 'Views/Pages/PlayerPage.xaml.cs'
s = io.open(p, encoding='utf-8').read()

old = '''    private bool _closeStarted;
'''
assert old in s
s = s.replace(old, '''    private bool _closeStarted;

    // ── 拖动预览（Trickplay → 章节插图 → 纯时间 三级降级）──
    private TrickplayManifest? _trickplay;
    private BitmapSource? _trickplaySprite;
    private string? _trickplayItemId;
    private readonly Dictionary<int, BitmapSource> _tileCache = new();
    private List<(long StartTicks, int ChapterIndex)>? _chapterMarks;
    private readonly Dictionary<int, BitmapSource> _chapterImageCache = new();
    private readonly HashSet<int> _chapterImagePending = new();
''')

old = '''        ConfigurePlanUi();
        var speeds = new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0 };'''
assert old in s
s = s.replace(old, '''        ConfigurePlanUi();
        _ = LoadSeekPreviewsAsync(_plan.Item.Id);
        var speeds = new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0 };''')

old = '''    private static bool _libVlcInitialized;'''
assert old in s
s = s.replace(old, '''    /// <summary>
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

                _trickplay = manifest;
                _trickplaySprite = sprite;
                LogService.Info($"Trickplay previews ready: {manifest.Columns}x{manifest.Rows} tiles of {manifest.TileWidth}x{manifest.TileHeight}, interval {manifest.IntervalMs}ms.");
                return;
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

    /// <summary>给定秒数的预览缩略图；未就绪返回 null（气泡仍显示时间）。</summary>
    private BitmapSource? ResolveSeekPreviewThumb(double seconds)
    {
        if (_trickplay is { } tp && _trickplaySprite is { } sprite)
        {
            var index = Math.Clamp((int)(seconds * 1000 / tp.IntervalMs), 0, tp.ThumbnailCount - 1);
            if (_tileCache.TryGetValue(index, out var cached)) return cached;

            // 解码时可能按 DecodePixelWidth 缩放，坐标按比例换算
            var originalW = (double)tp.TileWidth * tp.Columns;
            var originalH = (double)tp.TileHeight * Math.Min(tp.Rows, (tp.ThumbnailCount + tp.Columns - 1) / tp.Columns);
            var kx = sprite.PixelWidth / originalW;
            var ky = sprite.PixelHeight / originalH;
            int col = index % tp.Columns;
            int row = index / tp.Columns;
            if (row >= Math.Ceiling(sprite.PixelHeight / (double)(tp.TileHeight * ky))) row = (int)(sprite.PixelHeight / (tp.TileHeight * ky)) - 1;
            var rect = new Int32Rect(
                (int)Math.Round(col * tp.TileWidth * kx),
                (int)Math.Round(row * tp.TileHeight * ky),
                Math.Max(1, (int)(tp.TileWidth * kx) - 1),
                Math.Max(1, (int)(tp.TileHeight * ky) - 1));
            rect.X = Math.Clamp(rect.X, 0, Math.Max(0, sprite.PixelWidth - rect.Width));
            rect.Y = Math.Clamp(rect.Y, 0, Math.Max(0, sprite.PixelHeight - rect.Height));
            var tile = new CroppedBitmap(sprite, rect);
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
                        _chapterImageCache[chapterIndex] = img2;
                    }
                    catch { }
                    finally { _chapterImagePending.Remove(chapterIndex); }
                });
            }
            return null;
        }
        return null;
    }

    private static bool _libVlcInitialized;''')

# 关闭时清预览缓存
old = '''        _cursorTimer.Stop();
        _pendingClickTimer?.Stop();
        _viewModel.Dispose();'''
assert old in s
s = s.replace(old, '''        _cursorTimer.Stop();
        _pendingClickTimer?.Stop();
        _trickplaySprite = null;
        _trickplay = null;
        _tileCache.Clear();
        _chapterImageCache.Clear();
        _viewModel.Dispose();''')

# 换剧集/媒体源时重载预览数据
old = '''        EpisodeButton.Visibility = IsEpisode(_plan.Item) ? Visibility.Visible : Visibility.Collapsed;
        EpisodePanel.Visibility = Visibility.Collapsed;
        EpisodeItemsControl.ItemsSource = null;
        EpisodePanelTitleText.Text = IsEpisode(_plan.Item) ? "正在加载剧集…" : string.Empty;
        ConfigureMediaVersionSelector();
        ApplyCapabilityVisibility();
    }'''
assert old in s
s = s.replace(old, '''        EpisodeButton.Visibility = IsEpisode(_plan.Item) ? Visibility.Visible : Visibility.Collapsed;
        EpisodePanel.Visibility = Visibility.Collapsed;
        EpisodeItemsControl.ItemsSource = null;
        EpisodePanelTitleText.Text = IsEpisode(_plan.Item) ? "正在加载剧集…" : string.Empty;
        ConfigureMediaVersionSelector();
        ApplyCapabilityVisibility();
        _ = LoadSeekPreviewsAsync(_plan.Item.Id);
    }''')

io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('core ok')

# ── PlayerPage.Seek.cs：预览气泡挂缩略图 + 动态定位 ──
p = 'Views/Pages/PlayerPage.Seek.cs'
s = io.open(p, encoding='utf-8').read()
old = '''    private void UpdateSeekPreview(System.Windows.Point sliderPoint, double seconds)
    {
        var width = Math.Max(1.0, PositionSlider.ActualWidth);
        var pointerX = Math.Clamp(sliderPoint.X, 0.0, width);
        var targetTicks = SecondsToTicks(seconds);

        SeekPreviewText.Text = FormatTime(targetTicks);
        SeekPreviewBubble.Visibility = Visibility.Visible;
        SeekPreviewPointer.Visibility = Visibility.Visible;
        UpdatePlaybackTimestampBubble(_isSeeking ? seconds : null);
        SeekPreviewBubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var bubbleWidth = Math.Max(60.0, SeekPreviewBubble.DesiredSize.Width);
        var bubbleLeft = Math.Clamp(pointerX - bubbleWidth / 2.0, 0.0, Math.Max(0.0, width - bubbleWidth));
        Canvas.SetLeft(SeekPreviewBubble, bubbleLeft);
        Canvas.SetLeft(SeekPreviewPointer, Math.Clamp(pointerX - 5.0, 0.0, Math.Max(0.0, width - 10.0)));
    }'''
assert old in s, 'UpdateSeekPreview not found'
new = '''    private void UpdateSeekPreview(System.Windows.Point sliderPoint, double seconds)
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
    }'''
s = s.replace(old, new)
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('seek ok')
