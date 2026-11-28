using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using EmbyRemotePlayer.ViewModels;
using System.Text.Json;
using System.Windows.Media.Animation;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// 详情页：条目完整信息（Hero / 元数据 / 媒体版本 / 剧集 / 人物 / 相似 / 章节与外部链接）。
/// 列表已有数据立即渲染，父级水合、大图与附属货架全部并行独立加载；
/// PlaybackInfo 预协商由壳窗口在播放时复用（<see cref="GetPlaybackInfoAsync"/>）。
/// </summary>
public partial class DetailPage : UserControl
{
    public MainWindow Shell { get; set; } = null!;

    private EmbyItem? _detailItem;
    private readonly Dictionary<string, EmbyItem> _parentDetailCache = new(StringComparer.Ordinal);
    private List<MediaCardViewModel> _detailEpisodeCards = [];
    private List<MediaCardViewModel> _detailSimilarCards = [];
    private List<DetailPersonViewModel> _detailPeople = [];
    private Task<PlaybackInfoResponse>? _detailPlaybackInfoTask;
    private PlaybackInfoResponse? _detailPlaybackInfo;
    private string? _detailPlaybackInfoItemId;
    private DateTimeOffset _detailPlaybackInfoAt;

    public DetailPage()
    {
        InitializeComponent();
    }

    public EmbyItem? CurrentItem => _detailItem;

    /// <summary>壳窗口销毁 API 实例时整体重置页面状态。</summary>
    public void ResetState()
    {
        _detailItem = null;
        _parentDetailCache.Clear();
        _detailEpisodeCards = [];
        _detailSimilarCards = [];
        _detailPeople = [];
        _detailPlaybackInfoTask = null;
        _detailPlaybackInfo = null;
        _detailPlaybackInfoItemId = null;
        _detailPlaybackInfoAt = default;
        DetailBackdropImage.Source = null;
        DetailLogoImage.Source = null;
        Visibility = Visibility.Collapsed;
    }

    // ===================================================================
    // 页面生命周期
    // ===================================================================

    public async Task ShowAsync(EmbyItem listItem)
    {
        if (Shell.Api is null || Shell.Images is null) return;

        var token = Shell.BeginOperation();
        ShowSheet();
        ResetDetailPage(listItem);

        // Let WPF render the new page before any network continuation runs. The user
        // gets an immediate navigation response instead of waiting behind Item/Images.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);

        try
        {
            var api = Shell.Api!;
            var images = Shell.Images!;
            var itemTask = api.GetItemAsync(listItem.Id, token);
            var quickBackdropTask = images.GetBackdropAsync(listItem, 1600, token, ImageRequestPriority.Immediate);

            _detailItem = await itemTask.ConfigureAwait(true);
            ApplyDetailCore(_detailItem, null);
            PopulateMediaSources(_detailItem.MediaSources?.ToList() ?? []);

            // Parent enrichment, artwork and secondary shelves are independent. None
            // of them is allowed to hold the main detail page hostage.
            Task<EmbyItem?> parentTask = NeedsParentDetail(_detailItem)
                ? GetParentDetailAsync(_detailItem.SeriesId!, token)
                : Task.FromResult<EmbyItem?>(null);

            var heroTask = LoadDetailArtworkAsync(_detailItem, quickBackdropTask, parentTask, token);
            var peopleTask = LoadPeopleSectionAsync(_detailItem, parentTask, token);
            var episodesTask = LoadEpisodeShelfAsync(_detailItem, token);
            var similarTask = LoadSimilarShelfAsync(_detailItem, token);

            var parent = await parentTask.ConfigureAwait(true);
            if (parent is not null)
                ApplyDetailCore(_detailItem, parent);

            // Pre-negotiate playback after the detail shell has rendered. This makes the Play
            // button fast without blocking navigation. The task is canceled when the user leaves.
            _ = ScheduleDetailPlaybackPrefetchAsync(_detailItem, token);

            // These tasks update their own sections and swallow optional endpoint errors.
            _ = heroTask;
            _ = peopleTask;
            _ = episodesTask;
            _ = similarTask;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Navigation changed. The next page owns the UI now.
        }
        catch (Exception ex)
        {
            ShowDetailError(ex.Message);
            LogService.Warning($"Detail page failed for item {listItem.Id}.", ex);
        }
    }

    /// <summary>壳窗口关闭详情时调用：清空大图引用并复位进场变换。</summary>
    public void Hide()
    {
        DetailBackdropImage.Source = null;
        DetailLogoImage.Source = null;
        DetailPageTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        DetailPageRoot.BeginAnimation(UIElement.OpacityProperty, null);
    }

    private void ShowSheet()
    {
        // Detail owns the network budget while visible. Cancelling the previous viewport
        // session prevents off-screen home/library thumbnails from competing with hero data.
        Shell.SuspendViewportImageSession();
        Shell.HideBusy();

        var opacityAnim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        var slideAnim = new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        DetailPageRoot.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
        DetailPageTranslate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
    }

    private void DetailBackButton_Click(object sender, RoutedEventArgs e) => Shell.CloseDetail();

    // ===================================================================
    // 详情渲染
    // ===================================================================

    private void ResetDetailPage(EmbyItem seed)
    {
        _detailItem = seed;
        DetailScroll.ScrollToVerticalOffset(0);
        DetailBackdropImage.Source = null;
        DetailLogoImage.Source = null;
        DetailTitleText.Text = BuildDetailTitle(seed);
        DetailOriginalTitleText.Visibility = Visibility.Collapsed;
        DetailOriginalTitleText.Text = string.Empty;
        DetailChipsItemsControl.ItemsSource = null;
        DetailUserStateText.Text = BuildUserState(seed);
        DetailOverviewText.Text = string.IsNullOrWhiteSpace(seed.Overview) ? "正在读取详细信息…" : seed.Overview!;
        DetailTaglineText.Text = string.Empty;
        DetailTaglineText.Visibility = Visibility.Collapsed;
        DetailErrorText.Visibility = Visibility.Collapsed;
        DetailProgressPanel.Visibility = Visibility.Collapsed;
        DetailProgressBar.Value = 0;
        DetailProgressText.Text = string.Empty;
        DetailPlayButtonText.Text = "播放";
        PlayButton.IsEnabled = false;

        MediaSourceComboBox.ItemsSource = null;
        DetailVideoText.Text = "正在读取媒体信息…";
        DetailTechnicalText.Text = "";
        DetailAudioItemsControl.ItemsSource = null;
        DetailSubtitleItemsControl.ItemsSource = null;

        DetailChaptersSection.Visibility = Visibility.Collapsed;
        DetailChaptersItemsControl.ItemsSource = null;
        DetailEpisodesSection.Visibility = Visibility.Collapsed;
        DetailEpisodesItemsControl.ItemsSource = null;
        DetailPeopleSection.Visibility = Visibility.Collapsed;
        DetailPeopleItemsControl.ItemsSource = null;
        DetailSimilarSection.Visibility = Visibility.Collapsed;
        DetailSimilarItemsControl.ItemsSource = null;
        DetailStudiosSection.Visibility = Visibility.Collapsed;
        DetailStudiosText.Text = string.Empty;
        DetailLocationsSection.Visibility = Visibility.Collapsed;
        DetailLocationsText.Text = string.Empty;
        DetailLinksSection.Visibility = Visibility.Collapsed;
        DetailLinksItemsControl.ItemsSource = null;
        DetailInfoSection.Visibility = Visibility.Collapsed;
        DetailInfoItemsControl.ItemsSource = null;

        _detailEpisodeCards = [];
        _detailSimilarCards = [];
        _detailPeople = [];
        _detailPlaybackInfoTask = null;
        _detailPlaybackInfo = null;
        _detailPlaybackInfoItemId = null;
        _detailPlaybackInfoAt = default;
        DetailChipsItemsControl.ItemsSource = null;
        ApplyProgressState(seed);
    }

    private void ApplyDetailCore(EmbyItem item, EmbyItem? parent)
    {
        DetailTitleText.Text = BuildDetailTitle(item);

        var secondaryTitle = BuildSecondaryTitle(item);
        DetailOriginalTitleText.Text = secondaryTitle;
        DetailOriginalTitleText.Visibility = string.IsNullOrWhiteSpace(secondaryTitle) ? Visibility.Collapsed : Visibility.Visible;

        DetailChipsItemsControl.ItemsSource = BuildDetailChips(item, parent);
        DetailUserStateText.Text = BuildUserState(item);
        DetailOverviewText.Text = BuildDetailOverview(item, parent);

        var tagline = !string.IsNullOrWhiteSpace(item.Tagline)
            ? item.Tagline
            : item.Taglines?.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))
              ?? parent?.Tagline
              ?? parent?.Taglines?.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        DetailTaglineText.Text = tagline ?? string.Empty;
        DetailTaglineText.Visibility = string.IsNullOrWhiteSpace(tagline) ? Visibility.Collapsed : Visibility.Visible;

        ApplyProgressState(item);
        PopulateMetadataSections(item, parent);
        PopulateChapters(item);
    }

    private void ApplyProgressState(EmbyItem item)
    {
        var position = Math.Max(0, item.UserData?.PlaybackPositionTicks ?? 0);
        var runtime = Math.Max(0, item.RunTimeTicks ?? 0);
        if (position <= 0 || runtime <= 0)
        {
            DetailProgressPanel.Visibility = Visibility.Collapsed;
            DetailPlayButtonText.Text = "播放";
            return;
        }

        var percentage = Math.Clamp(position * 100d / runtime, 0, 100);
        DetailProgressBar.Value = percentage;
        DetailProgressText.Text = $"已观看 {UiFormat.Duration(TimeSpan.FromTicks(position))} / {UiFormat.Duration(TimeSpan.FromTicks(runtime))}";
        DetailProgressPanel.Visibility = Visibility.Visible;
        DetailPlayButtonText.Text = $"继续 {UiFormat.Clock(TimeSpan.FromTicks(position))}";
    }

    private void PopulateMetadataSections(EmbyItem item, EmbyItem? parent)
    {
        var studios = GetStudioNames(item.Studios);
        if (studios.Count == 0 && parent is not null) studios = GetStudioNames(parent.Studios);
        DetailStudiosText.Text = string.Join("   ", studios);
        DetailStudiosSection.Visibility = studios.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var locations = item.ProductionLocations is { Count: > 0 } ? item.ProductionLocations : parent?.ProductionLocations;
        DetailLocationsText.Text = locations is { Count: > 0 } ? string.Join("   ", locations) : string.Empty;
        DetailLocationsSection.Visibility = locations is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;

        var links = (item.ExternalUrls ?? [])
            .Where(link => !string.IsNullOrWhiteSpace(link.Name) && Uri.TryCreate(link.Url, UriKind.Absolute, out _))
            .Select(link => new DetailLinkViewModel(link.Name!, link.Url!))
            .ToList();
        if (links.Count == 0 && parent?.ExternalUrls is { Count: > 0 })
        {
            links = parent.ExternalUrls
                .Where(link => !string.IsNullOrWhiteSpace(link.Name) && Uri.TryCreate(link.Url, UriKind.Absolute, out _))
                .Select(link => new DetailLinkViewModel(link.Name!, link.Url!))
                .ToList();
        }
        DetailLinksItemsControl.ItemsSource = links;
        DetailLinksSection.Visibility = links.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var infoRows = BuildDetailInfoRows(item, parent);
        DetailInfoItemsControl.ItemsSource = infoRows;
        DetailInfoItemsControl.Visibility = Visibility.Collapsed;
        DetailInfoToggleIcon.Text = "▸";
        DetailInfoSection.Visibility = infoRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static List<DetailInfoRow> BuildDetailInfoRows(EmbyItem item, EmbyItem? parent)
    {
        var rows = new List<DetailInfoRow>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) rows.Add(new DetailInfoRow(label, value));
        }

        Add("媒体 ID", item.Id);
        Add("类型", string.Join(" / ", new[] { item.Type, item.MediaType }.Where(value => !string.IsNullOrWhiteSpace(value))));
        Add("服务器 ID", item.ServerId);
        Add("父级 ID", item.ParentId);
        Add("剧集 ID", item.SeriesId);
        Add("季 ID", item.SeasonId);
        if (item.DateCreated is not null) Add("入库时间", item.DateCreated.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
        if (item.Width is > 0 && item.Height is > 0) Add("源尺寸", $"{item.Width} × {item.Height}");
        Add("容器", item.Container?.ToUpperInvariant());
        if (item.Size is > 0) Add("项目大小", UiFormat.Bytes(item.Size));
        if (item.Bitrate is > 0) Add("项目码率", UiFormat.Bitrate(item.Bitrate));
        if (item.PartCount is > 0) Add("分段数量", item.PartCount.Value.ToString());
        if (item.LocalTrailerCount is > 0) Add("本地预告", item.LocalTrailerCount.Value.ToString());
        Add("权限", $"下载 {(item.CanDownload ? "允许" : "否")} · 删除 {(item.CanDelete ? "允许" : "否")} · 元数据锁定 {(item.LockData ? "是" : "否")}");
        Add("文件名", item.FileName);
        Add("排序名", item.SortName);
        Add("强制排序名", item.ForcedSortName);
        if (item.ProviderIds is { Count: > 0 }) Add("Provider IDs", string.Join(" · ", item.ProviderIds.Select(pair => $"{pair.Key}: {pair.Value}")));
        Add("DisplayPreferences", item.DisplayPreferencesId);
        Add("Presentation Key", item.PresentationUniqueKey);
        Add("ETag", item.Etag);

        if (string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase) && parent is not null)
        {
            if (!string.IsNullOrWhiteSpace(parent.OriginalTitle)) Add("剧集原名", parent.OriginalTitle);
            if (parent.ProviderIds is { Count: > 0 }) Add("剧集 Provider IDs", string.Join(" · ", parent.ProviderIds.Select(pair => $"{pair.Key}: {pair.Value}")));
        }

        return rows;
    }

    private void PopulateChapters(EmbyItem item)
    {
        var chapters = (item.Chapters ?? [])
            .Where(chapter => chapter.StartPositionTicks >= 0)
            .Take(40)
            .Select((chapter, index) => new DetailChapterViewModel(
                string.IsNullOrWhiteSpace(chapter.Name) ? $"章节 {index + 1:00}" : chapter.Name!,
                UiFormat.Clock(TimeSpan.FromTicks(chapter.StartPositionTicks)),
                chapter.StartPositionTicks))
            .ToList();
        DetailChaptersItemsControl.ItemsSource = chapters;
        DetailChaptersSection.Visibility = chapters.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PopulateMediaSources(List<MediaSourceInfo> sources)
    {
        MediaSourceComboBox.ItemsSource = sources.Select(source => new MediaSourceOption(source)).ToList();
        MediaSourceComboBox.SelectedIndex = sources.Count > 0 ? 0 : -1;
        PlayButton.IsEnabled = sources.Count > 0;
        if (sources.Count == 0)
        {
            DetailVideoText.Text = "服务器尚未返回媒体源。";
            DetailTechnicalText.Text = "播放时会继续请求 PlaybackInfo。";
            DetailAudioItemsControl.ItemsSource = null;
            DetailSubtitleItemsControl.ItemsSource = null;
        }
    }

    // ===================================================================
    // PlaybackInfo 预协商（详情渲染后台预热，播放点击复用）
    // ===================================================================

    private async Task ScheduleDetailPlaybackPrefetchAsync(EmbyItem item, CancellationToken token)
    {
        try
        {
            // Give the detail page and hero image the first render budget. If the user clicks Play
            // immediately, PlayButton_Click simply joins the same in-flight task.
            await Task.Delay(450, token).ConfigureAwait(false);
            await EnsureDetailMediaSourcesAsync(item, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async void PlayButton_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_detailItem is null || Shell.Api is null) return;
        try { await EnsureDetailMediaSourcesAsync(_detailItem, Shell.OperationToken); }
        catch { /* optional prefetch; Play click will surface a real error if needed */ }
    }

    /// <summary>壳窗口播放托管使用的预协商入口：同条目 90 秒内直接复用缓存结果。</summary>
    public async Task<PlaybackInfoResponse> GetPlaybackInfoAsync(EmbyItem item, CancellationToken token)
    {
        if (Shell.Api is null) throw new InvalidOperationException("Emby 客户端尚未初始化。");

        if (string.Equals(_detailPlaybackInfoItemId, item.Id, StringComparison.Ordinal)
            && _detailPlaybackInfo is not null
            && DateTimeOffset.UtcNow - _detailPlaybackInfoAt < TimeSpan.FromSeconds(90))
            return _detailPlaybackInfo;

        if (string.Equals(_detailPlaybackInfoItemId, item.Id, StringComparison.Ordinal)
            && _detailPlaybackInfoTask is { } existing
            && !existing.IsCanceled && !existing.IsFaulted)
            return await existing.WaitAsync(token).ConfigureAwait(false);

        var resumeTicks = Math.Max(0, item.UserData?.PlaybackPositionTicks ?? 0);
        var task = Shell.Api.GetPlaybackInfoAsync(item.Id, resumeTicks, token);
        _detailPlaybackInfoItemId = item.Id;
        _detailPlaybackInfoTask = task;
        try
        {
            var info = await task.ConfigureAwait(false);
            if (string.Equals(_detailPlaybackInfoItemId, item.Id, StringComparison.Ordinal))
            {
                _detailPlaybackInfo = info;
                _detailPlaybackInfoAt = DateTimeOffset.UtcNow;
            }
            return info;
        }
        catch
        {
            if (ReferenceEquals(_detailPlaybackInfoTask, task))
            {
                _detailPlaybackInfoTask = null;
                _detailPlaybackInfo = null;
                _detailPlaybackInfoAt = default;
            }
            throw;
        }
    }

    private async Task EnsureDetailMediaSourcesAsync(EmbyItem item, CancellationToken token)
    {
        if (Shell.Api is null) return;
        try
        {
            var playbackInfo = await GetPlaybackInfoAsync(item, token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (_detailItem?.Id == item.Id)
                    PopulateMediaSources(playbackInfo.MediaSources.Count > 0 ? playbackInfo.MediaSources : item.MediaSources ?? []);
            }, DispatcherPriority.Background, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // This is speculative work. Do not turn a prefetch failure into a visible page error;
            // PlayButton_Click can retry and present the error only if playback is actually requested.
            LogService.Warning($"PlaybackInfo prefetch failed for {item.Id}.", ex);
        }
    }

    // ===================================================================
    // 大图与附属货架（并行独立加载，互不阻塞）
    // ===================================================================

    private async Task LoadDetailArtworkAsync(
        EmbyItem item,
        Task<BitmapSource?> quickBackdropTask,
        Task<EmbyItem?> parentTask,
        CancellationToken token)
    {
        var images = Shell.Images;
        if (images is null) return;
        try
        {
            BitmapSource? backdrop = null;
            try { backdrop = await quickBackdropTask.ConfigureAwait(false); } catch (OperationCanceledException) { throw; } catch { }
            if (backdrop is null)
                backdrop = await images.GetBackdropAsync(item, 1600, token, ImageRequestPriority.Immediate).ConfigureAwait(false);

            var logoTask = string.IsNullOrWhiteSpace(item.EffectiveLogoTag)
                ? Task.FromResult<BitmapSource?>(null)
                : images.GetAsync(item.EffectiveLogoItemId, "Logo", item.EffectiveLogoTag, 512, token, ImageRequestPriority.Immediate);

            var parent = await parentTask.ConfigureAwait(false);
            if (backdrop is null && parent is not null)
                backdrop = await images.GetBackdropAsync(parent, 1600, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
            backdrop ??= await images.GetPrimaryAsync(item, 1600, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
            if (backdrop is null && !string.IsNullOrWhiteSpace(item.SeriesId))
                backdrop = await images.GetPrimaryByIdAsync(item.SeriesId!, item.SeriesPrimaryImageTag, 1200, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
            if (backdrop is null && parent is not null)
                backdrop = await images.GetPrimaryAsync(parent, 1600, token, ImageRequestPriority.Immediate).ConfigureAwait(false);

            var logo = await logoTask.ConfigureAwait(false);
            if (logo is null && parent is not null && !string.IsNullOrWhiteSpace(parent.EffectiveLogoTag))
                logo = await images.GetAsync(parent.EffectiveLogoItemId, "Logo", parent.EffectiveLogoTag, 512, token, ImageRequestPriority.Immediate).ConfigureAwait(false);

            if (token.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                DetailBackdropImage.Source = backdrop;
                DetailLogoImage.Source = logo;
            }, DispatcherPriority.Background, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { LogService.Warning($"Detail artwork load failed for {item.Id}.", ex); }
    }

    private async Task LoadPeopleSectionAsync(EmbyItem item, Task<EmbyItem?> parentTask, CancellationToken token)
    {
        try
        {
            var parent = await parentTask.ConfigureAwait(false);
            var people = item.People is { Count: > 0 } ? item.People : parent?.People;
            if (people is not { Count: > 0 }) return;

            var cards = people
                .Where(person => !string.IsNullOrWhiteSpace(person.Name))
                .Take(24)
                .Select(person => new DetailPersonViewModel
                {
                    Id = person.Id ?? string.Empty,
                    Name = person.Name!,
                    Role = BuildPersonRole(person),
                    Type = person.Type ?? string.Empty,
                    ImageTag = person.PrimaryImageTag
                })
                .ToList();

            if (token.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                _detailPeople = cards;
                DetailPeopleItemsControl.ItemsSource = cards;
                DetailPeopleSection.Visibility = cards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }, DispatcherPriority.Background, token);

            await Dispatcher.InvokeAsync(() => ScheduleDetailViewportImages(), DispatcherPriority.Loaded, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { LogService.Warning($"People section load failed for {item.Id}.", ex); }
    }

    private async Task LoadPersonImageAsync(DetailPersonViewModel person, ImageCacheService images, ImageRequestPriority priority, CancellationToken token)
    {
        try
        {
            var image = await images.GetAsync(person.Id, "Primary", person.ImageTag, 256, token, priority).ConfigureAwait(false);
            if (image is null || token.IsCancellationRequested)
            {
                person.ResetImageLoad();
                return;
            }
            await Dispatcher.InvokeAsync(() => person.Image = image, DispatcherPriority.Background, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { person.ResetImageLoad(); }
        catch (Exception ex)
        {
            person.ResetImageLoad();
            LogService.Warning($"Person image load failed for {person.Id}.", ex);
        }
    }

    private async Task LoadEpisodeShelfAsync(EmbyItem item, CancellationToken token)
    {
        var api = Shell.Api;
        if (api is null || string.IsNullOrWhiteSpace(item.SeasonId)) return;
        try
        {
            // Use the episode endpoint when SeriesId is available so each item carries
            // its own episode image metadata instead of relying on parent artwork.
            var episodes = !string.IsNullOrWhiteSpace(item.SeriesId)
                ? await api.GetEpisodesAsync(item.SeriesId!, item.SeasonId, token).ConfigureAwait(false)
                : await api.GetItemsAsync(item.SeasonId, token).ConfigureAwait(false);
            var cards = MediaCards.CreateCards(episodes.Where(episode => episode.CanPlay).Take(40).ToList());
            if (token.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                _detailEpisodeCards = cards;
                DetailEpisodesItemsControl.ItemsSource = cards;
                DetailEpisodesTitle.Text = string.IsNullOrWhiteSpace(item.SeasonName) ? "本季剧集" : item.SeasonName!;
                DetailEpisodesSection.Visibility = cards.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            }, DispatcherPriority.Background, token);
            await Dispatcher.InvokeAsync(() => ScheduleDetailViewportImages(), DispatcherPriority.Loaded, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { LogService.Warning($"Episode shelf load failed for {item.Id}.", ex); }
    }

    private async Task LoadSimilarShelfAsync(EmbyItem item, CancellationToken token)
    {
        var api = Shell.Api;
        if (api is null) return;
        try
        {
            var similarId = string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.SeriesId)
                ? item.SeriesId!
                : item.Id;
            var similar = await api.GetSimilarItemsAsync(similarId, 12, token).ConfigureAwait(false);
            var cards = MediaCards.CreateCards(similar.Where(candidate => candidate.Id != item.Id).Take(12).ToList());
            if (token.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                _detailSimilarCards = cards;
                DetailSimilarItemsControl.ItemsSource = cards;
                DetailSimilarSection.Visibility = cards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }, DispatcherPriority.Background, token);
            await Dispatcher.InvokeAsync(() => ScheduleDetailViewportImages(), DispatcherPriority.Loaded, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { LogService.Warning($"Similar-items endpoint unavailable for {item.Id}.", ex); }
    }

    // ===================================================================
    // 视口图片调度
    // ===================================================================

    private void DetailScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        ScheduleDetailViewportImages();
        Shell.UpdateTopBarScrim(DetailScroll.VerticalOffset > 24);
    }
    private void DetailEpisodesScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => ScheduleDetailViewportImages();
    private void DetailPeopleScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => ScheduleDetailViewportImages();
    private void DetailSimilarScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => ScheduleDetailViewportImages();

    private void ScheduleDetailViewportImages()
    {
        if (Shell.Images is null || Visibility != Visibility.Visible || Shell.OperationToken.IsCancellationRequested) return;
        var token = Shell.OperationToken;

        if (IsDetailSectionNearViewport(DetailEpisodesSection))
            ScheduleDetailCardViewport(_detailEpisodeCards, preferBackdrop: false, DetailEpisodesScroll, 354, token);
        if (IsDetailSectionNearViewport(DetailSimilarSection))
            ScheduleDetailCardViewport(_detailSimilarCards, preferBackdrop: false, DetailSimilarScroll, 202, token);
        if (IsDetailSectionNearViewport(DetailPeopleSection))
            ScheduleDetailPeopleViewport(token);
    }

    private bool IsDetailSectionNearViewport(FrameworkElement element)
    {
        if (element.Visibility != Visibility.Visible || DetailScroll.ViewportHeight <= 0) return false;
        try
        {
            var point = element.TranslatePoint(new Point(0, 0), DetailScroll);
            var height = Math.Max(120, element.ActualHeight);
            const double margin = 520;
            return point.Y < DetailScroll.ViewportHeight + margin && point.Y + height > -margin;
        }
        catch
        {
            return false;
        }
    }

    private void ScheduleDetailCardViewport(
        IReadOnlyList<MediaCardViewModel> cards,
        bool preferBackdrop,
        ScrollViewer scroller,
        double cellWidth,
        CancellationToken token)
    {
        if (cards.Count == 0 || token.IsCancellationRequested) return;
        var viewport = scroller.ViewportWidth > 1 ? scroller.ViewportWidth : Math.Max(500, ActualWidth - 330);
        var first = Math.Max(0, (int)Math.Floor(scroller.HorizontalOffset / cellWidth) - 1);
        var count = Math.Max(4, (int)Math.Ceiling(viewport / cellWidth) + 3);
        var end = Math.Min(cards.Count, first + count + 4); // one small next-screen warm window
        for (var i = first; i < end; i++)
        {
            var card = cards[i];
            if (!card.TryBeginImageLoad()) continue;
            var priority = i < first + count ? ImageRequestPriority.Visible : ImageRequestPriority.Prefetch;
            _ = LoadCardImageAsync(card, preferBackdrop, priority, token);
        }
    }

    private void ScheduleDetailPeopleViewport(CancellationToken token)
    {
        var images = Shell.Images;
        if (images is null || _detailPeople.Count == 0 || token.IsCancellationRequested) return;
        const double cellWidth = 132;
        var viewport = DetailPeopleScroll.ViewportWidth > 1 ? DetailPeopleScroll.ViewportWidth : Math.Max(500, ActualWidth - 330);
        var first = Math.Max(0, (int)Math.Floor(DetailPeopleScroll.HorizontalOffset / cellWidth) - 1);
        var count = Math.Max(5, (int)Math.Ceiling(viewport / cellWidth) + 3);
        var end = Math.Min(_detailPeople.Count, first + count + 4);
        for (var i = first; i < end; i++)
        {
            var person = _detailPeople[i];
            if (string.IsNullOrWhiteSpace(person.Id) || string.IsNullOrWhiteSpace(person.ImageTag) || !person.TryBeginImageLoad()) continue;
            var priority = i < first + count ? ImageRequestPriority.Visible : ImageRequestPriority.Prefetch;
            _ = LoadPersonImageAsync(person, images, priority, token);
        }
    }

    private async Task LoadCardImageAsync(
        MediaCardViewModel card,
        bool preferBackdrop,
        ImageRequestPriority priority,
        CancellationToken token)
    {
        var images = Shell.Images;
        if (images is null)
        {
            card.ResetImageLoad();
            return;
        }

        try
        {
            var isEpisode = string.Equals(card.Item.Type, "Episode", StringComparison.OrdinalIgnoreCase);
            var posterWidth = isEpisode ? 480 : 220;

            BitmapSource? image = null;
            if (isEpisode)
            {
                image = await images.GetCardPosterAsync(card.Item, posterWidth, token, priority).ConfigureAwait(false)
                        ?? await images.GetBackdropAsync(card.Item, 480, token, priority).ConfigureAwait(false);
            }
            else if (preferBackdrop)
            {
                image = await images.GetBackdropAsync(card.Item, 480, token, priority).ConfigureAwait(false)
                        ?? await images.GetCardPosterAsync(card.Item, 480, token, priority).ConfigureAwait(false);
            }
            else
            {
                image = await images.GetCardPosterAsync(card.Item, posterWidth, token, priority).ConfigureAwait(false)
                        ?? await images.GetBackdropAsync(card.Item, 480, token, priority).ConfigureAwait(false);
            }

            if (token.IsCancellationRequested)
            {
                card.ResetImageLoad();
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                card.CompleteImageLoad(image);
            }, DispatcherPriority.Background, token);
        }
        catch (OperationCanceledException)
        {
            card.ResetImageLoad();
        }
        catch (Exception ex)
        {
            card.CompleteImageLoad(null);
            LogService.Warning($"Card image load failed for {card.Item.Id}.", ex);
        }
    }

    private static bool NeedsParentDetail(EmbyItem item) =>
        string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(item.SeriesId);

    private async Task<EmbyItem?> GetParentDetailAsync(string seriesId, CancellationToken token)
    {
        var api = Shell.Api;
        if (api is null || string.IsNullOrWhiteSpace(seriesId)) return null;
        if (_parentDetailCache.TryGetValue(seriesId, out var cached)) return cached;

        try
        {
            var parent = await api.GetItemAsync(seriesId, token).ConfigureAwait(false);
            _parentDetailCache[seriesId] = parent;
            return parent;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            LogService.Warning($"Parent series detail load failed for {seriesId}.", ex);
            return null;
        }
    }

    // ===================================================================
    // 展示层格式化
    // ===================================================================

    private static string BuildDetailTitle(EmbyItem item) =>
        string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.SeriesName)
            ? item.SeriesName!
            : item.DisplayName;

    private static string BuildSecondaryTitle(EmbyItem item)
    {
        if (string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase))
        {
            var parts = new List<string>();
            if (item.ParentIndexNumber is > 0) parts.Add($"第 {item.ParentIndexNumber} 季");
            if (item.IndexNumber is > 0) parts.Add($"第 {item.IndexNumber:00} 集");
            if (!string.IsNullOrWhiteSpace(item.Name) && !string.Equals(item.Name, $"第 {item.IndexNumber} 集", StringComparison.Ordinal))
                parts.Add(item.Name);
            return string.Join(" · ", parts);
        }
        return !string.IsNullOrWhiteSpace(item.OriginalTitle) && !string.Equals(item.OriginalTitle, item.Name, StringComparison.OrdinalIgnoreCase)
            ? item.OriginalTitle!
            : string.Empty;
    }

    /// <summary>元数据胶囊行：日期/年份、评分（强调）、时长、分辨率、类型各自成章。</summary>
    private static List<DetailChipViewModel> BuildDetailChips(EmbyItem item, EmbyItem? parent)
    {
        var chips = new List<DetailChipViewModel>();
        var premiere = item.PremiereDate ?? parent?.PremiereDate;
        if (premiere is not null) chips.Add(new DetailChipViewModel(premiere.Value.ToLocalTime().ToString("yyyy年M月d日")));
        else
        {
            var year = item.ProductionYear is > 0 ? item.ProductionYear : parent?.ProductionYear;
            if (year is > 0) chips.Add(new DetailChipViewModel(year.Value.ToString()));
        }

        var rating = item.CommunityRating is > 0 ? item.CommunityRating : parent?.CommunityRating;
        if (rating is > 0)
            chips.Add(new DetailChipViewModel($"★ {rating:0.0}", Fore: "#FFFFD76E", Background: "#1AFFC94D", Border: "#4DFFC94D"));

        if (item.RunTimeTicks is > 0)
            chips.Add(new DetailChipViewModel(UiFormat.Duration(TimeSpan.FromTicks(item.RunTimeTicks.Value))));

        var video = (item.MediaSources?.FirstOrDefault()?.MediaStreams ?? item.MediaStreams ?? [])
            .FirstOrDefault(stream => string.Equals(stream.Type, "Video", StringComparison.OrdinalIgnoreCase));
        if (video?.Height is > 0)
        {
            var resolution = video.Height >= 2160 ? "4K" : video.Height >= 1440 ? "1440p" : video.Height >= 1080 ? "1080p" : $"{video.Height}p";
            if (!string.IsNullOrWhiteSpace(video.VideoRange) && !string.Equals(video.VideoRange, "SDR", StringComparison.OrdinalIgnoreCase))
                resolution += $" {video.VideoRange}";
            else if (!string.IsNullOrWhiteSpace(video.VideoRange)) resolution += " SDR";
            chips.Add(new DetailChipViewModel(resolution));
        }

        var genres = item.Genres is { Count: > 0 } ? item.Genres : parent?.Genres;
        if (genres is { Count: > 0 })
        {
            foreach (var genre in genres.Take(5))
                chips.Add(new DetailChipViewModel(genre));
        }
        return chips;
    }

    private static string BuildDetailOverview(EmbyItem item, EmbyItem? parent)
    {
        if (!string.IsNullOrWhiteSpace(item.Overview)) return item.Overview!;
        if (!string.IsNullOrWhiteSpace(parent?.Overview)) return parent!.Overview!;
        return "暂无简介。";
    }

    private static string BuildUserState(EmbyItem item)
    {
        var values = new List<string>();
        if (item.UserData?.IsFavorite == true) values.Add("♥ 已收藏");
        if (item.UserData?.Played == true) values.Add("✓ 已看完");
        else if (item.UserData?.PlaybackPositionTicks is > 0) values.Add("继续观看");
        if (item.UserData?.PlayCount is > 0) values.Add($"播放 {item.UserData.PlayCount} 次");
        if (item.UserData?.LastPlayedDate is not null) values.Add($"上次 {item.UserData.LastPlayedDate.Value.ToLocalTime():M月d日 HH:mm}");
        return values.Count > 0 ? string.Join("   ·   ", values) : "未播放";
    }

    private static string BuildPersonRole(EmbyPerson person)
    {
        if (!string.IsNullOrWhiteSpace(person.Role)) return person.Role!;
        return person.Type switch
        {
            "Director" => "导演",
            "Writer" => "编剧",
            "Producer" => "制片",
            "Actor" => "演员",
            _ => person.Type ?? string.Empty
        };
    }

    private static List<string> GetStudioNames(JsonElement? studios)
    {
        var names = new List<string>();
        if (studios is null) return names;
        var value = studios.Value;
        if (value.ValueKind != JsonValueKind.Array) return names;
        foreach (var studio in value.EnumerateArray())
        {
            if (studio.ValueKind == JsonValueKind.String)
            {
                var name = studio.GetString();
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }
            else if (studio.ValueKind == JsonValueKind.Object && studio.TryGetProperty("Name", out var nameElement))
            {
                var name = nameElement.GetString();
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }
        }
        return names;
    }

    // ===================================================================
    // 媒体源面板
    // ===================================================================

    private void MediaSourceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MediaSourceComboBox.SelectedItem is not MediaSourceOption option)
        {
            DetailAudioItemsControl.ItemsSource = null;
            DetailSubtitleItemsControl.ItemsSource = null;
            return;
        }

        var source = option.Source;
        var video = source.MediaStreams.FirstOrDefault(stream => string.Equals(stream.Type, "Video", StringComparison.OrdinalIgnoreCase));
        var audio = source.MediaStreams.Where(stream => string.Equals(stream.Type, "Audio", StringComparison.OrdinalIgnoreCase)).ToList();
        var subtitles = source.MediaStreams.Where(stream => string.Equals(stream.Type, "Subtitle", StringComparison.OrdinalIgnoreCase)).ToList();

        var videoLines = new List<string>();
        if (!string.IsNullOrWhiteSpace(video?.DisplayTitle)) videoLines.Add(video.DisplayTitle!);
        if (video?.Width is > 0 && video.Height is > 0) videoLines.Add($"{video.Width} × {video.Height}" + (!string.IsNullOrWhiteSpace(video.AspectRatio) ? $"   ·   {video.AspectRatio}" : ""));
        var codec = new List<string>();
        if (!string.IsNullOrWhiteSpace(video?.Codec)) codec.Add(video.Codec!.ToUpperInvariant());
        if (!string.IsNullOrWhiteSpace(video?.Profile)) codec.Add(video.Profile!);
        if (video?.BitDepth is > 0) codec.Add($"{video.BitDepth} bit");
        if (!string.IsNullOrWhiteSpace(video?.PixelFormat)) codec.Add(video.PixelFormat!);
        if (codec.Count > 0) videoLines.Add(string.Join("   ·   ", codec));
        if (video?.AverageFrameRate is > 0) videoLines.Add($"{video.AverageFrameRate:0.###} fps");
        if (!string.IsNullOrWhiteSpace(video?.VideoRange)) videoLines.Add(video.VideoRange!);
        var colorInfo = new[] { video?.ColorPrimaries, video?.ColorSpace, video?.ColorTransfer }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (colorInfo.Count > 0) videoLines.Add("色彩  " + string.Join(" · ", colorInfo));
        if (video?.IsInterlaced == true) videoLines.Add("隔行扫描");
        if (video?.IsAnamorphic == true) videoLines.Add("变形宽银幕");
        if (video?.BitRate is > 0) videoLines.Add(UiFormat.Bitrate(video.BitRate));
        DetailVideoText.Text = videoLines.Count > 0 ? string.Join(Environment.NewLine, videoLines) : "未返回视频流详情";

        var technical = new List<string>();
        if (!string.IsNullOrWhiteSpace(source.Name)) technical.Add(source.Name!);
        if (!string.IsNullOrWhiteSpace(source.Container)) technical.Add($"容器  {source.Container!.ToUpperInvariant()}");
        if (source.Size is > 0) technical.Add($"大小  {UiFormat.Bytes(source.Size)}");
        if (source.Bitrate is > 0) technical.Add($"总码率  {UiFormat.Bitrate(source.Bitrate)}");
        if (!string.IsNullOrWhiteSpace(source.Protocol)) technical.Add($"协议  {source.Protocol}");
        if (!string.IsNullOrWhiteSpace(source.Type)) technical.Add($"源类型  {source.Type}");
        if (source.RunTimeTicks is > 0) technical.Add($"源时长  {UiFormat.Duration(TimeSpan.FromTicks(source.RunTimeTicks.Value))}");
        if (source.DefaultAudioStreamIndex is not null) technical.Add($"默认音轨 Index  {source.DefaultAudioStreamIndex}");
        if (source.DefaultSubtitleStreamIndex is not null) technical.Add($"默认字幕 Index  {source.DefaultSubtitleStreamIndex}");
        technical.Add($"直链追加 API Key  {(source.AddApiKeyToDirectStreamUrl ? "是" : "否")}");
        technical.Add($"直接播放  {(source.SupportsDirectPlay ? "支持" : "不支持")}");
        technical.Add($"直接串流  {(source.SupportsDirectStream ? "支持" : "不支持")}");
        technical.Add($"转码  {(source.SupportsTranscoding ? "支持" : "不支持")}");
        if (_detailItem?.FileName is not null) technical.Add($"文件  {_detailItem.FileName}");
        if (source.Path is not null) technical.Add($"路径  {source.Path}");
        if (_detailItem?.ProviderIds is { Count: > 0 })
            technical.Add("ID  " + string.Join("   ", _detailItem.ProviderIds.Select(pair => $"{pair.Key}:{pair.Value}")));
        DetailTechnicalText.Text = string.Join(Environment.NewLine, technical);

        DetailAudioItemsControl.ItemsSource = audio.Select(stream => new DetailStreamViewModel(
            stream.DisplayTitle ?? stream.Title ?? $"音轨 {stream.Index}",
            BuildAudioSubtitle(stream))).ToList();
        DetailSubtitleItemsControl.ItemsSource = subtitles.Select(stream => new DetailStreamViewModel(
            stream.DisplayTitle ?? stream.Title ?? $"字幕 {stream.Index}",
            BuildSubtitleSubtitle(stream))).ToList();
    }

    private static string BuildAudioSubtitle(MediaStreamInfo stream)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(stream.Language)) parts.Add(stream.Language!);
        if (!string.IsNullOrWhiteSpace(stream.Codec)) parts.Add(stream.Codec!.ToUpperInvariant());
        if (!string.IsNullOrWhiteSpace(stream.Profile)) parts.Add(stream.Profile!);
        if (stream.BitDepth is > 0) parts.Add($"{stream.BitDepth} bit");
        if (stream.Channels is > 0) parts.Add(stream.ChannelLayout ?? $"{stream.Channels}ch");
        if (stream.SampleRate is > 0) parts.Add($"{stream.SampleRate / 1000d:0.#} kHz");
        if (stream.BitRate is > 0) parts.Add(UiFormat.Bitrate(stream.BitRate));
        if (stream.IsDefault) parts.Add("默认");
        return string.Join(" · ", parts);
    }

    private static string BuildSubtitleSubtitle(MediaStreamInfo stream)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(stream.Language)) parts.Add(stream.Language!);
        if (!string.IsNullOrWhiteSpace(stream.Codec)) parts.Add(stream.Codec!.ToUpperInvariant());
        if (!string.IsNullOrWhiteSpace(stream.DeliveryMethod)) parts.Add(stream.DeliveryMethod!);
        if (!string.IsNullOrWhiteSpace(stream.SubtitleLocationType)) parts.Add(stream.SubtitleLocationType!);
        parts.Add(stream.IsTextSubtitleStream ? "文本字幕" : "图形字幕");
        if (stream.SupportsExternalStream) parts.Add("可外置加载");
        if (stream.IsDefault) parts.Add("默认");
        if (stream.IsForced) parts.Add("强制");
        if (stream.IsHearingImpaired) parts.Add("听障");
        return string.Join(" · ", parts.Distinct());
    }

    private async void DetailRelatedCard_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MediaCardViewModel card) return;
        if (card.Item.CanPlay)
        {
            await Shell.OpenDetailAsync(card.Item);
            return;
        }

        if (card.Item.CanBrowse)
        {
            Shell.CloseDetail();
            await Shell.OpenBrowseIntoAsync(card.Item);
        }
    }

    private void ExternalLink_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string url || !Uri.TryCreate(url, UriKind.Absolute, out _)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowDetailError($"无法打开链接：{ex.Message}");
        }
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (Shell.Api is null || _detailItem is null) return;
        PlayButton.IsEnabled = false;
        DetailPlayButtonText.Text = "正在准备…";
        DetailErrorText.Visibility = Visibility.Collapsed;
        DetailPlayBusyText.Text = "正在获取播放信息…";
        DetailPlayBusyOverlay.Visibility = Visibility.Visible;
        try
        {
            var sourceId = (MediaSourceComboBox.SelectedItem as MediaSourceOption)?.Source.Id;
            DetailPlayBusyText.Text = "正在协商媒体流…";
            await Shell.StartPlaybackAsync(_detailItem, sourceId, Shell.OperationToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowDetailError(ex.Message);
        }
        finally
        {
            DetailPlayBusyOverlay.Visibility = Visibility.Collapsed;
            DetailPlayButtonText.Text = "播放";
            if (_detailItem is not null && Visibility == Visibility.Visible)
                PlayButton.IsEnabled = true;
        }
    }

    private void ShowDetailError(string message)
    {
        DetailErrorText.Text = message;
        DetailErrorText.Visibility = Visibility.Visible;
    }

    private void DetailInfoToggle_Click(object sender, RoutedEventArgs e)
    {
        var open = DetailInfoItemsControl.Visibility != Visibility.Visible;
        DetailInfoItemsControl.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        DetailInfoToggleIcon.Text = open ? "▾" : "▸";
    }

    // ===================================================================
    // 滚动（委托壳窗口的阻尼控制器）
    // ===================================================================

    private void VerticalScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroller) return;
        Shell.QueueSmoothScroll(scroller, e.Delta, horizontal: false);
        e.Handled = true;
    }

    private void HorizontalSection_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer shelf) return;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            Shell.QueueSmoothScroll(shelf, e.Delta, horizontal: true);
            e.Handled = true;
            return;
        }

        Shell.QueueSmoothScroll(DetailScroll, e.Delta, horizontal: false);
        e.Handled = true;
    }
}
