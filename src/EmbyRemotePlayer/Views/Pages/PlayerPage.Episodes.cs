using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// PlayerPage · 剧集分部（partial）。
/// 剧集上下文加载（稀疏元数据后台水合）、选集抽屉、上一集/下一集与自动连播。
/// </summary>
public partial class PlayerPage
{
    private async Task LoadEpisodeContextAsync()
    {
        _episodeLoadCts?.Cancel();
        _episodeLoadCts?.Dispose();
        _episodeLoadCts = new CancellationTokenSource();
        var token = _episodeLoadCts.Token;
        var item = _plan.Item;

        // Some list/playback responses are intentionally lightweight and omit SeriesId/SeasonId.
        // Hydrate the item in the background only when it looks episodic; playback never waits for this.
        if (IsEpisode(item) && string.IsNullOrWhiteSpace(item.SeriesId))
        {
            try
            {
                using var hydrateTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                hydrateTimeout.CancelAfter(TimeSpan.FromSeconds(6));
                var hydrated = await _api.GetItemAsync(item.Id, hydrateTimeout.Token).ConfigureAwait(false);
                if (IsEpisode(hydrated))
                {
                    item = hydrated;
                    _plan = _plan with { Item = hydrated };
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_closing || token.IsCancellationRequested) return;
                        _viewModel.Title = hydrated.Name;
                        _viewModel.BottomTitle = BuildBottomTitle(hydrated);
                        EpisodeButton.Visibility = Visibility.Visible;
                        EpisodePanelTitleText.Text = "正在加载剧集…";
                    });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogService.Warning("Unable to hydrate episode metadata.", ex);
            }
        }

        if (!IsEpisode(item) || string.IsNullOrWhiteSpace(item.SeriesId))
        {
            await Dispatcher.InvokeAsync(() =>
            {
                EpisodeButton.Visibility = IsEpisode(item) ? Visibility.Visible : Visibility.Collapsed;
                EpisodePanel.Visibility = Visibility.Collapsed;
                PreviousEpisodeButton.Visibility = Visibility.Collapsed;
                NextEpisodeButton.Visibility = Visibility.Collapsed;
                if (IsEpisode(item)) EpisodePanelTitleText.Text = "当前服务器没有返回剧集索引信息";
            });
            return;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var episodes = await _api.GetEpisodesAsync(item.SeriesId!, null, timeout.Token).ConfigureAwait(false);
            if (token.IsCancellationRequested || _closing) return;
            var ordered = episodes.OrderBy(ep => ep.ParentIndexNumber ?? int.MaxValue).ThenBy(ep => ep.IndexNumber ?? int.MaxValue).ToList();
            var currentIndex = ordered.FindIndex(ep => string.Equals(ep.Id, item.Id, StringComparison.Ordinal));
            var previous = currentIndex > 0 ? ordered[currentIndex - 1] : null;
            var next = currentIndex >= 0 && currentIndex + 1 < ordered.Count ? ordered[currentIndex + 1] : null;
            var options = ordered.Select(ep => new EpisodeOption(ep, string.Equals(ep.Id, item.Id, StringComparison.Ordinal))).ToList();
            await Dispatcher.InvokeAsync(() =>
            {
                if (_closing || token.IsCancellationRequested) return;
                _previousEpisode = previous;
                _nextEpisode = next;
                EpisodeItemsControl.ItemsSource = options;
                var seriesTitle = string.IsNullOrWhiteSpace(item.SeriesName) ? "当前剧集" : item.SeriesName;
                EpisodePanelTitleText.Text = $"{seriesTitle} · 全部剧集 · {ordered.Count} 集";
                ApplyCapabilityVisibility();
                if (EpisodePanel.Visibility == Visibility.Visible)
                {
                    _ = ScrollCurrentEpisodeIntoViewAsync();
                }
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Warning("Unable to load episode context.", ex);
            await Dispatcher.InvokeAsync(() => { if (!_closing) EpisodePanelTitleText.Text = "剧集暂时无法加载，不影响当前播放"; });
        }
    }

    private void EpisodeButton_Click(object sender, RoutedEventArgs e)
    {
        SetEpisodePanelOpen(EpisodePanel.Visibility != Visibility.Visible);
        ShowPlaybackChrome();
    }

    private void CloseEpisodePanelButton_Click(object sender, RoutedEventArgs e)
    {
        SetEpisodePanelOpen(false);
        ShowPlaybackChrome();
    }

    private void SetEpisodePanelOpen(bool open)
    {
        var wasOpen = EpisodePanel.Visibility == Visibility.Visible;
        if (open == wasOpen) return;
        if (open)
            CloseSelectorPopupsExcept(null);
        EpisodePanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            _viewModel.BeginInteraction();
            _ = ScrollCurrentEpisodeIntoViewAsync();
        }
        else _viewModel.EndInteraction();
    }

    private async Task ScrollCurrentEpisodeIntoViewAsync()
    {
        try
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (_closing || EpisodePanel.Visibility != Visibility.Visible) return;
            EpisodeItemsControl.UpdateLayout();
            EpisodeScrollViewer.UpdateLayout();
            var current = EpisodeItemsControl.Items.Cast<object>()
                .OfType<EpisodeOption>()
                .FirstOrDefault(option => option.IsCurrent);
            if (current is null) return;

            var currentIndex = EpisodeItemsControl.Items.IndexOf(current);
            if (EpisodeItemsControl.ItemContainerGenerator.ContainerFromItem(current) is FrameworkElement container)
            {
                container.UpdateLayout();
                var point = container.TranslatePoint(new Point(0, 0), EpisodeScrollViewer);
                var targetOffset = EpisodeScrollViewer.VerticalOffset + point.Y
                    - Math.Max(0, (EpisodeScrollViewer.ViewportHeight - container.ActualHeight) / 2.0);
                if (!double.IsNaN(targetOffset) && !double.IsInfinity(targetOffset))
                {
                    EpisodeScrollViewer.ScrollToVerticalOffset(Math.Max(0, targetOffset));
                    return;
                }
            }

            // ItemsControl is non-virtualized, but the item container can still be unavailable
            // during the first layout pass. Episode rows have a fixed 68 DIP height plus 2 DIP
            // vertical margin, so use a deterministic index-based fallback instead of leaving the
            // panel at the top of the season list.
            if (currentIndex >= 0)
            {
                const double episodeRowPitch = 70.0;
                var centeredOffset = currentIndex * episodeRowPitch
                    - Math.Max(0, (EpisodeScrollViewer.ViewportHeight - episodeRowPitch) / 2.0);
                EpisodeScrollViewer.ScrollToVerticalOffset(Math.Max(0, centeredOffset));
            }
        }
        catch (Exception ex)
        {
            LogService.Warning("Unable to center the current episode in the episode panel.", ex);
        }
    }

    private async void EpisodeItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is EmbyItem item) await SwitchEpisodeAsync(item);
    }

    private async void PreviousEpisodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_previousEpisode is not null) await SwitchEpisodeAsync(_previousEpisode);
    }

    private async void NextEpisodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_nextEpisode is not null) await SwitchEpisodeAsync(_nextEpisode);
    }

    private async Task SwitchEpisodeAsync(EmbyItem item)
    {
        if (_closing || _switchingEpisode || string.Equals(item.Id, _plan.Item.Id, StringComparison.Ordinal)) return;
        _switchingEpisode = true;
        var oldPlan = _plan;
        var oldPosition = GetCurrentPositionTicks();
        var oldMethod = _method;
        try
        {
            SetEpisodePanelOpen(false);
            ShowPlaybackChrome();
            ShowLoading("正在打开下一集…", "正在请求播放信息");
            await ReportStoppedSafeAsync(oldPlan, oldPosition, oldMethod);
            if (oldMethod == PlaybackMethod.Transcode) { try { await _api.StopActiveEncodingsAsync(); } catch { } }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var newPlan = await _api.CreatePlaybackPlanAsync(item, cancellationToken: timeout.Token);
            if (_closing) return;
            _plan = newPlan;
            _playedItemIds.Add(newPlan.Item.Id);
            ResetPlanState(newPlan);
            ConfigurePlanUi();
            StartCurrentPlan(newPlan.ResumePositionTicks);
            _ = LoadEpisodeContextAsync();
        }
        catch (Exception ex)
        {
            HideLoading();
            ShowError("切换剧集失败：" + ex.Message);
            LogService.Warning("Unable to switch episode.", ex);
        }
        finally { _switchingEpisode = false; }
    }

    private float _videoBrightness = 1.0f;
    private void AdjustVideoBrightness(float delta)
    {
        _videoBrightness = Math.Clamp((float)Math.Round(_videoBrightness + delta, 2), 0.5f, 2.0f);
        try
        {
            _mediaPlayer.SetAdjustInt(VideoAdjustOption.Enable, 1);
            _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Brightness, _videoBrightness);
            if (ModeText is not null)
            {
                ModeText.Text = $"亮度 {Math.Round(_videoBrightness * 100)}%";
            }
        }
        catch (Exception ex)
        {
            LogService.Warning($"Failed to adjust video brightness: {ex.Message}");
        }
    }

    private sealed record SpeedOption(double Value)
    {
        public override string ToString() => Value == 1.0 ? "正常" : $"{Value:0.##}×";
    }

    private sealed class EpisodeOption
    {
        public EpisodeOption(EmbyItem item, bool current)
        {
            Item = item;
            Number = item.ParentIndexNumber is int season && item.IndexNumber is int episode
                ? $"S{season:00}E{episode:00}"
                : item.IndexNumber?.ToString("00") ?? "–";
            Title = string.IsNullOrWhiteSpace(item.Name) ? $"第 {item.IndexNumber ?? 0} 集" : item.Name;
            var runtime = item.RunTimeTicks is > 0 ? FormatTime(item.RunTimeTicks.Value) : string.Empty;
            Meta = string.Join(" · ", new[] { item.SeasonName, runtime, item.UserData?.Played == true ? "已看完" : null }.Where(v => !string.IsNullOrWhiteSpace(v))!);
            Progress = Math.Clamp(item.UserData?.PlayedPercentage ?? 0, 0, 100);
            IsCurrent = current;
            CurrentVisibility = current ? Visibility.Visible : Visibility.Collapsed;
        }
        public EmbyItem Item { get; }
        public string Number { get; }
        public string Title { get; }
        public string Meta { get; }
        public double Progress { get; }
        public bool IsCurrent { get; }
        public Visibility CurrentVisibility { get; }
    }
}
