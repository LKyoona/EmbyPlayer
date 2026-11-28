using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using EmbyRemotePlayer.ViewModels;
using System.Collections.ObjectModel;
using System.Windows.Media.Animation;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// 首页：Hero 轮播看板 + 动态内容行引擎。
/// 数据行按 Rank 确定性排序、空行自愈；Hero 从高分/最新/继续观看/NextUp 候选中轮播。
/// 视口图片调度经壳窗口的会话令牌执行（页面离开即整体撤销）。
/// </summary>
public partial class HomePage : UserControl
{
    public MainWindow Shell { get; set; } = null!;

    private readonly ObservableCollection<HomeRowViewModel> _homeRows = [];
    private readonly Dictionary<string, HomeRowViewModel> _homeRowsByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<ScrollViewer, HomeRowViewModel> _homeRowViewports = new();
    private readonly List<EmbyItem> _heroCandidates = [];
    private int _heroIndex;
    private DispatcherTimer? _heroTimer;
    private CancellationTokenSource? _heroCts;
    private bool _heroUsingFrontImage;
    private EmbyItem? _currentHeroItem;

    public HomePage()
    {
        InitializeComponent();
        HomeRowsItemsControl.ItemsSource = _homeRows;
    }

    // ===================================================================
    // 生命周期钩子（由壳窗口调用）
    // ===================================================================

    public void SetLoadingState(bool loading)
    {
        InitialSkeleton.Visibility = loading && _homeRows.Count == 0 && HeroPanel.Visibility != Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ResetState()
    {
        SetLoadingState(false);
        StopHeroRotation();
        _heroCandidates.Clear();
        _currentHeroItem = null;
        try { _heroCts?.Cancel(); } catch { }
        _heroCts?.Dispose();
        _heroCts = null;
        HeroPanel.Visibility = Visibility.Collapsed;
        _homeRows.Clear();
        _homeRowsByKey.Clear();
        _homeRowViewports.Clear();
        HomeEmptyStateText.Visibility = Visibility.Collapsed;
    }

    /// <summary>页面重新可见：恢复轮播与视口调度。</summary>
    public void OnShown()
    {
        StartHeroRotation();
        ScheduleVisibleHomeRowsViewport();
    }

    /// <summary>页面被详情或其他页面覆盖：停掉轮播计时器。</summary>
    public void OnHidden() => StopHeroRotation();

    public void OnWindowClosing() => StopHeroRotation();

    // ===================================================================
    // 首页数据装载
    // ===================================================================

    public async Task LoadAsync()
    {
        if (Shell.Api is null) return;
        var token = Shell.BeginOperation();
        Shell.BeginViewportImageSession();

        // The API layer owns freshness now. These calls return typed memory-cache objects in
        // micro/milliseconds when warm, disk cache on restart, or share one in-flight HTTP task.
        var tasks = new List<Task>
        {
            LoadNextUpHomeSectionAsync(token),
            LoadResumeHomeSectionAsync(token),
            LoadLatestMoviesHomeSectionAsync(token),
            LoadLatestEpisodesHomeSectionAsync(token),
            LoadTopRatedHomeSectionAsync(token),
            LoadGenreHomeSectionsAsync(token)
        };

        Shell.ShowBusy("正在加载首页…");
        try
        {
            // Render whichever section finishes first instead of blocking the whole home page
            // behind the slowest Latest request.
            if (tasks.Count > 0)
            {
                await Task.WhenAny(tasks);
                Shell.HideBusy();
                await Task.WhenAll(tasks);
            }
        }
        catch (OperationCanceledException) { }
        catch (EmbyApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            LogService.Warning("Home load rejected because the saved session is no longer valid.", ex);
            Shell.RequestLogin(Shell.ActiveProfile, "登录已过期，请重新输入密码。");
        }
        catch (Exception ex)
        {
            Shell.ShowMainError("首页加载失败", ex);
        }
        finally { Shell.HideBusy(); }
    }

    private async Task LoadNextUpHomeSectionAsync(CancellationToken token)
    {
        var api = Shell.Api;
        if (api is null) return;
        try
        {
            var items = await api.GetNextUpAsync(limit: EmbyApiClient.DefaultHomeRowLimit, cancellationToken: token);
            UpsertHomeRow("nextup", rank: 10, "接着看", "追更剧集下一集", "下一集", isLandscape: true, items);
        }
        catch (OperationCanceledException) { throw; }
        catch (EmbyApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { throw; }
        catch (Exception ex)
        {
            LogService.Warning("Next-up section failed to load.", ex);
            RemoveHomeRow("nextup");
        }
    }

    private async Task LoadResumeHomeSectionAsync(CancellationToken token)
    {
        var api = Shell.Api;
        if (api is null) return;
        try
        {
            var items = await api.GetResumeItemsAsync(token);
            UpsertHomeRow("resume", rank: 20, "继续观看", "从上次离开的地方接着看", "继续播放", isLandscape: true, items);
        }
        catch (OperationCanceledException) { throw; }
        catch (EmbyApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { throw; }
        catch (Exception ex)
        {
            LogService.Warning("Continue-watching section failed to load.", ex);
            RemoveHomeRow("resume");
        }
    }

    private async Task LoadLatestMoviesHomeSectionAsync(CancellationToken token)
    {
        var api = Shell.Api;
        if (api is null) return;
        try
        {
            var items = await api.GetLatestAsync("Movie", limit: EmbyApiClient.DefaultHomeRowLimit, cancellationToken: token);
            UpsertHomeRow("latest-movies", rank: 40, "最新电影", "刚刚加入你的电影库", "电影", isLandscape: true, items);
        }
        catch (OperationCanceledException) { throw; }
        catch (EmbyApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { throw; }
        catch (Exception ex)
        {
            LogService.Warning("Latest-movies section failed to load.", ex);
            RemoveHomeRow("latest-movies");
        }
    }

    private async Task LoadLatestEpisodesHomeSectionAsync(CancellationToken token)
    {
        var api = Shell.Api;
        if (api is null) return;
        try
        {
            var items = await api.GetLatestAsync("Episode", limit: EmbyApiClient.DefaultHomeRowLimit, cancellationToken: token);
            UpsertHomeRow("latest-episodes", rank: 50, "最新剧集", "追更内容与新上线单集", "剧集", isLandscape: true, items);
        }
        catch (OperationCanceledException) { throw; }
        catch (EmbyApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { throw; }
        catch (Exception ex)
        {
            LogService.Warning("Latest-episodes section failed to load.", ex);
            RemoveHomeRow("latest-episodes");
        }
    }

    private async Task LoadTopRatedHomeSectionAsync(CancellationToken token)
    {
        var api = Shell.Api;
        if (api is null) return;
        try
        {
            var items = await api.GetTopRatedAsync(limit: 20, cancellationToken: token);
            UpsertHomeRow("top-rated", rank: 60, "高分佳作", "社区评分 7.0 以上口碑佳作", "高分", isLandscape: true, items);
        }
        catch (OperationCanceledException) { throw; }
        catch (EmbyApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { throw; }
        catch (Exception ex)
        {
            LogService.Warning("Top-rated section failed to load.", ex);
            RemoveHomeRow("top-rated");
        }
    }

    private async Task LoadGenreHomeSectionsAsync(CancellationToken token)
    {
        var api = Shell.Api;
        if (api is null) return;
        try
        {
            var genres = await api.GetGenresAsync(token);
            if (genres.Count == 0) return;

            var selectedGenres = genres
                .Where(g => !string.IsNullOrWhiteSpace(g.Name))
                .Take(3)
                .ToList();

            var throttler = new SemaphoreSlim(2, 2);
            var genreTasks = selectedGenres.Select(async (genre, index) =>
            {
                await throttler.WaitAsync(token);
                try
                {
                    var items = await api.GetItemsByGenreAsync(genre.Name!, limit: 20, cancellationToken: token);
                    var key = $"genre-{genre.Name}";
                    UpsertHomeRow(key, rank: 70 + index, $"{genre.Name}精选", "高口碑类型佳作", genre.Name!, isLandscape: true, items);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    LogService.Warning($"Genre row failed to load for {genre.Name}.", ex);
                    RemoveHomeRow($"genre-{genre.Name}");
                }
                finally
                {
                    throttler.Release();
                }
            });

            await Task.WhenAll(genreTasks);
        }
        catch (OperationCanceledException) { throw; }
        catch (EmbyApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { throw; }
        catch (Exception ex)
        {
            LogService.Warning("Genre sections discovery failed to load.", ex);
        }
    }

    private void UpsertHomeRow(string key, int rank, string title, string subtitle, string badgeText, bool isLandscape, IReadOnlyList<EmbyItem> items)
    {
        if (items.Count == 0)
        {
            RemoveHomeRow(key);
            return;
        }

        var cards = MediaCards.CreateCards(items);
        if (_homeRowsByKey.TryGetValue(key, out var existing))
        {
            existing.Cards.Clear();
            foreach (var card in cards) existing.Cards.Add(card);
            ScheduleHorizontalViewportForRegisteredRow(existing);
            UpdateHomeEmptyState();
            return;
        }

        var row = new HomeRowViewModel(key, rank, title, subtitle, badgeText, isLandscape);
        foreach (var card in cards) row.Cards.Add(card);
        _homeRowsByKey[key] = row;

        // Insert maintaining deterministic Rank order
        var insertIndex = 0;
        while (insertIndex < _homeRows.Count && _homeRows[insertIndex].Rank <= rank)
            insertIndex++;
        _homeRows.Insert(insertIndex, row);
        UpdateHomeEmptyState();
        UpdateHeroCandidates();
    }

    private void RemoveHomeRow(string key)
    {
        if (_homeRowsByKey.Remove(key, out var oldRow))
        {
            _homeRows.Remove(oldRow);
            CleanStaleHomeRowViewports();
            UpdateHomeEmptyState();
            UpdateHeroCandidates();
        }
    }

    private void UpdateHomeEmptyState()
    {
        HomeEmptyStateText.Visibility = _homeRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>播放结束 / WebSocket 推送后局部刷新“继续观看 / 接着看”两行。</summary>
    public async Task RefreshResumeSectionAsync()
    {
        if (Shell.Api is null || Shell.IsDetailOpen || Visibility != Visibility.Visible) return;
        var token = Shell.BeginOperation();
        try
        {
            await Task.WhenAll(LoadResumeHomeSectionAsync(token), LoadNextUpHomeSectionAsync(token));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>WebSocket 元数据刷新联动：仅当首页可见时重载受影响的内容行。</summary>
    public async Task ApplyVisibleMetadataRefreshAsync(string endpoint)
    {
        if (Shell.Api is null || !Shell.IsConnected || Visibility != Visibility.Visible || Shell.IsDetailOpen)
            return;

        try
        {
            var token = Shell.OperationToken;
            if (endpoint.Contains("Shows/NextUp", StringComparison.OrdinalIgnoreCase))
                await LoadNextUpHomeSectionAsync(token);
            else if (endpoint.Contains("/Items/Resume", StringComparison.OrdinalIgnoreCase) || endpoint.Contains("Filters=IsResumable", StringComparison.OrdinalIgnoreCase))
                await LoadResumeHomeSectionAsync(token);
            else if (endpoint.Contains("/Items/Latest", StringComparison.OrdinalIgnoreCase) && endpoint.Contains("IncludeItemTypes=Movie", StringComparison.OrdinalIgnoreCase))
                await LoadLatestMoviesHomeSectionAsync(token);
            else if (endpoint.Contains("/Items/Latest", StringComparison.OrdinalIgnoreCase) && endpoint.Contains("IncludeItemTypes=Episode", StringComparison.OrdinalIgnoreCase))
                await LoadLatestEpisodesHomeSectionAsync(token);
            else if (endpoint.Contains("SortBy=CommunityRating", StringComparison.OrdinalIgnoreCase) && endpoint.Contains("MinCommunityRating=7", StringComparison.OrdinalIgnoreCase))
                await LoadTopRatedHomeSectionAsync(token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LogService.Warning("Unable to apply refreshed cached metadata to the visible home page.", ex); }
    }

    // ===================================================================
    // Hero 轮播
    // ===================================================================

    private void UpdateHeroCandidates()
    {
        var candidates = new List<EmbyItem>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFromRow(string rowKey, int take = 2)
        {
            if (!_homeRowsByKey.TryGetValue(rowKey, out var row)) return;
            foreach (var card in row.Cards.Take(take))
            {
                if (card.Item.CanPlay && seenIds.Add(card.Item.Id))
                    candidates.Add(card.Item);
            }
        }

        AddFromRow("top-rated", 2);
        AddFromRow("latest-movies", 2);
        AddFromRow("resume", 1);
        AddFromRow("nextup", 1);

        var finalCandidates = candidates.Take(6).ToList();
        if (finalCandidates.Count == 0)
        {
            StopHeroRotation();
            HeroPanel.Visibility = Visibility.Collapsed;
            _heroCandidates.Clear();
            _currentHeroItem = null;
            return;
        }

        var listChanged = _heroCandidates.Count != finalCandidates.Count ||
                          !_heroCandidates.Select(c => c.Id).SequenceEqual(finalCandidates.Select(c => c.Id));

        if (listChanged)
        {
            var wasEmpty = _heroCandidates.Count == 0;
            var currentId = _heroCandidates.ElementAtOrDefault(_heroIndex)?.Id;

            _heroCandidates.Clear();
            _heroCandidates.AddRange(finalCandidates);

            var newIndex = currentId is null ? 0 : _heroCandidates.FindIndex(c => string.Equals(c.Id, currentId, StringComparison.OrdinalIgnoreCase));
            if (newIndex < 0) newIndex = 0;

            RenderHeroDots();
            PrefetchHeroCandidatesArtwork(_heroCandidates);

            if (wasEmpty || _currentHeroItem is null || newIndex != _heroIndex)
            {
                _ = ShowHeroSlideAsync(newIndex, isInitial: wasEmpty);
            }
            StartHeroRotation();
        }
    }

    private void PrefetchHeroCandidatesArtwork(IReadOnlyList<EmbyItem> candidates)
    {
        var images = Shell.Images;
        if (images is null) return;
        foreach (var item in candidates)
        {
            if (item.BackdropImageTags is { Count: > 0 })
            {
                _ = images.GetAsync(item.Id, "Backdrop", item.BackdropImageTags[0], 1920, Shell.OperationToken, ImageRequestPriority.Prefetch);
            }
            else if (!string.IsNullOrWhiteSpace(item.EffectiveBackdropTag))
            {
                _ = images.GetAsync(item.EffectiveBackdropItemId, "Backdrop", item.EffectiveBackdropTag, 1920, Shell.OperationToken, ImageRequestPriority.Prefetch);
            }
        }
    }

    private async Task<(BitmapSource? Backdrop, BitmapSource? Logo)> LoadHeroArtworkAsync(EmbyItem item, CancellationToken token)
    {
        var images = Shell.Images;
        var api = Shell.Api;
        if (images is null) return (null, null);

        BitmapSource? backdrop = null;
        BitmapSource? logo = null;

        // 1. Direct backdrop on the item
        if (item.BackdropImageTags is { Count: > 0 })
        {
            backdrop = await images.GetAsync(item.Id, "Backdrop", item.BackdropImageTags[0], 1920, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(item.EffectiveBackdropTag))
        {
            backdrop = await images.GetAsync(item.EffectiveBackdropItemId, "Backdrop", item.EffectiveBackdropTag, 1920, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
        }

        // 2. If item is an Episode or lacks backdrop, fetch parent Series artwork
        EmbyItem? seriesItem = null;
        if (backdrop is null && !string.IsNullOrWhiteSpace(item.SeriesId) && api is not null)
        {
            try
            {
                seriesItem = await api.GetItemAsync(item.SeriesId, token).ConfigureAwait(false);
                if (seriesItem?.BackdropImageTags is { Count: > 0 })
                {
                    backdrop = await images.GetAsync(seriesItem.Id, "Backdrop", seriesItem.BackdropImageTags[0], 1920, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 3. Fallback to Thumb or Primary image
        if (backdrop is null)
        {
            if (item.ImageTags is not null && item.ImageTags.TryGetValue("Thumb", out var thumbTag) && !string.IsNullOrWhiteSpace(thumbTag))
            {
                backdrop = await images.GetAsync(item.Id, "Thumb", thumbTag, 1920, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
            }
            else if (seriesItem?.ImageTags is not null && seriesItem.ImageTags.TryGetValue("Thumb", out var sThumb) && !string.IsNullOrWhiteSpace(sThumb))
            {
                backdrop = await images.GetAsync(seriesItem.Id, "Thumb", sThumb, 1920, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(item.EffectivePrimaryImageTag))
            {
                backdrop = await images.GetAsync(item.EffectivePrimaryImageItemId, "Primary", item.EffectivePrimaryImageTag, 1920, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
            }
            else if (seriesItem is not null && !string.IsNullOrWhiteSpace(seriesItem.EffectivePrimaryImageTag))
            {
                backdrop = await images.GetAsync(seriesItem.EffectivePrimaryImageItemId, "Primary", seriesItem.EffectivePrimaryImageTag, 1920, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
            }
        }

        // 4. Logo resolution
        if (!string.IsNullOrWhiteSpace(item.EffectiveLogoTag))
        {
            logo = await images.GetAsync(item.EffectiveLogoItemId, "Logo", item.EffectiveLogoTag, 512, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
        }
        else if (seriesItem is not null && !string.IsNullOrWhiteSpace(seriesItem.EffectiveLogoTag))
        {
            logo = await images.GetAsync(seriesItem.EffectiveLogoItemId, "Logo", seriesItem.EffectiveLogoTag, 512, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(item.SeriesId) && api is not null)
        {
            try
            {
                seriesItem ??= await api.GetItemAsync(item.SeriesId, token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(seriesItem?.EffectiveLogoTag))
                {
                    logo = await images.GetAsync(seriesItem.EffectiveLogoItemId, "Logo", seriesItem.EffectiveLogoTag, 512, token, ImageRequestPriority.Immediate).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        return (backdrop, logo);
    }

    private async Task ShowHeroSlideAsync(int index, bool isInitial = false)
    {
        if (_heroCandidates.Count == 0)
        {
            HeroPanel.Visibility = Visibility.Collapsed;
            _currentHeroItem = null;
            return;
        }

        _heroIndex = (index % _heroCandidates.Count + _heroCandidates.Count) % _heroCandidates.Count;
        var item = _heroCandidates[_heroIndex];
        _currentHeroItem = item;

        try { _heroCts?.Cancel(); } catch { }
        _heroCts?.Dispose();
        _heroCts = new CancellationTokenSource();
        var token = _heroCts.Token;

        RenderHeroDots();

        BitmapSource? backdrop = null;
        BitmapSource? logo = null;
        try
        {
            (backdrop, logo) = await LoadHeroArtworkAsync(item, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            LogService.Warning($"Hero billboard artwork failed for {item.Id}.", ex);
        }

        if (token.IsCancellationRequested) return;

        await Dispatcher.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested) return;

            var displayTitle = item.DisplayName;
            var isEpisode = string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase);
            if (isEpisode && !string.IsNullOrWhiteSpace(item.SeriesName))
            {
                displayTitle = item.SeriesName;
            }

            var badge = item.UserData?.PlaybackPositionTicks > 0 ? "继续观看"
                : isEpisode ? "追更剧集"
                : (item.CommunityRating is >= 7.0 ? "高分口碑" : "精选推荐");

            var metaParts = new List<string>();
            if (isEpisode && !string.IsNullOrWhiteSpace(item.DisplayName))
            {
                metaParts.Add(item.DisplayName);
            }
            if (item.ProductionYear is > 0) metaParts.Add(item.ProductionYear.Value.ToString());
            if (item.CommunityRating is > 0) metaParts.Add($"★ {item.CommunityRating:0.0}");
            if (item.Genres is { Count: > 0 }) metaParts.Add(string.Join(" / ", item.Genres.Take(2)));
            if (item.RunTimeTicks is > 0) metaParts.Add(UiFormat.Duration(TimeSpan.FromTicks(item.RunTimeTicks.Value)));

            var metaText = string.Join("   ·   ", metaParts);
            var overview = string.IsNullOrWhiteSpace(item.Overview) ? "精彩内容，即刻开播。" : item.Overview;

            void ApplyContent()
            {
                HeroTitleText.Text = displayTitle;
                HeroBadgeText.Text = badge;
                HeroMetaText.Text = metaText;
                HeroOverviewText.Text = overview;

                if (logo is not null)
                {
                    HeroLogoImage.Source = logo;
                    HeroLogoImage.Visibility = Visibility.Visible;
                    HeroTitleText.Visibility = Visibility.Collapsed;
                }
                else
                {
                    HeroLogoImage.Source = null;
                    HeroLogoImage.Visibility = Visibility.Collapsed;
                    HeroTitleText.Visibility = Visibility.Visible;
                }
            }

            if (isInitial || HeroPanel.Visibility != Visibility.Visible)
            {
                HeroPanel.Visibility = Visibility.Visible;
                ApplyContent();
                if (backdrop is not null)
                {
                    HeroBackdropImageA.Source = backdrop;
                    HeroBackdropImageA.Opacity = 1;
                    HeroBackdropImageB.Opacity = 0;
                    Panel.SetZIndex(HeroBackdropImageA, 1);
                    Panel.SetZIndex(HeroBackdropImageB, 0);
                }
                HeroContentPanel.Opacity = 1;
                HeroContentTranslate.Y = 0;
                return;
            }

            // Dual-layer backdrop smooth cross-dissolve:
            var incoming = _heroUsingFrontImage ? HeroBackdropImageB : HeroBackdropImageA;
            var outgoing = _heroUsingFrontImage ? HeroBackdropImageA : HeroBackdropImageB;
            _heroUsingFrontImage = !_heroUsingFrontImage;

            Panel.SetZIndex(incoming, 1);
            Panel.SetZIndex(outgoing, 0);

            if (backdrop is not null)
            {
                incoming.Source = backdrop;
                var fadeDuration = TimeSpan.FromMilliseconds(500);
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

                var fadeIn = new DoubleAnimation(0, 1, fadeDuration) { EasingFunction = ease };
                var fadeOut = new DoubleAnimation(1, 0, fadeDuration) { EasingFunction = ease };

                incoming.BeginAnimation(UIElement.OpacityProperty, fadeIn);
                outgoing.BeginAnimation(UIElement.OpacityProperty, fadeOut);
            }

            // Synchronized text glide transition (never freeze at 0 opacity):
            ApplyContent();
            var textAnimDuration = TimeSpan.FromMilliseconds(350);
            var textEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var textFadeIn = new DoubleAnimation(0.25, 1, textAnimDuration) { EasingFunction = textEase };
            var textSlideIn = new DoubleAnimation(10, 0, textAnimDuration) { EasingFunction = textEase };

            HeroContentPanel.BeginAnimation(UIElement.OpacityProperty, textFadeIn);
            HeroContentTranslate.BeginAnimation(TranslateTransform.YProperty, textSlideIn);

        }, DispatcherPriority.Normal, token);
    }

    private void RenderHeroDots()
    {
        if (_heroCandidates.Count <= 1)
        {
            HeroIndicatorsPanel.Children.Clear();
            return;
        }

        if (HeroIndicatorsPanel.Children.Count != _heroCandidates.Count)
        {
            HeroIndicatorsPanel.Children.Clear();
            for (var i = 0; i < _heroCandidates.Count; i++)
            {
                var dotIndex = i;
                var isActive = i == _heroIndex;
                var dot = new Border
                {
                    Width = isActive ? 26 : 7,
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    Background = isActive ? Brushes.White : new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                    Margin = new Thickness(3, 0, 3, 0),
                    Cursor = Cursors.Hand
                };
                if (isActive)
                {
                    dot.Effect = new DropShadowEffect
                    {
                        BlurRadius = 12,
                        ShadowDepth = 0,
                        Opacity = 0.6,
                        Color = Colors.White
                    };
                }
                dot.MouseLeftButtonUp += (_, _) =>
                {
                    _ = ShowHeroSlideAsync(dotIndex);
                    RestartHeroRotationTimer();
                };
                HeroIndicatorsPanel.Children.Add(dot);
            }
            return;
        }

        // Animate existing dots smoothly
        for (var i = 0; i < HeroIndicatorsPanel.Children.Count; i++)
        {
            if (HeroIndicatorsPanel.Children[i] is not Border dot) continue;
            var isActive = i == _heroIndex;
            var targetWidth = isActive ? 26.0 : 7.0;
            var currentWidth = double.IsNaN(dot.Width) ? (dot.ActualWidth > 0 ? dot.ActualWidth : targetWidth) : dot.Width;

            var anim = new DoubleAnimation(currentWidth, targetWidth, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            dot.BeginAnimation(FrameworkElement.WidthProperty, anim);
            dot.Background = isActive ? Brushes.White : new SolidColorBrush(Color.FromArgb(65, 255, 255, 255));
            dot.Effect = isActive
                ? new DropShadowEffect { BlurRadius = 12, ShadowDepth = 0, Opacity = 0.6, Color = Colors.White }
                : null;
        }
    }

    private void StartHeroRotation()
    {
        if (_heroTimer is null)
        {
            _heroTimer = new DispatcherTimer(TimeSpan.FromSeconds(8), DispatcherPriority.Background, (_, _) =>
            {
                if (!HeroPanel.IsMouseOver && Visibility == Visibility.Visible && !Shell.IsDetailOpen && _heroCandidates.Count > 1)
                {
                    _ = ShowHeroSlideAsync(_heroIndex + 1);
                }
            }, Dispatcher);
        }
        _heroTimer.Start();
    }

    private void RestartHeroRotationTimer()
    {
        _heroTimer?.Stop();
        _heroTimer?.Start();
    }

    private void StopHeroRotation() => _heroTimer?.Stop();

    private void HeroPanel_MouseEnter(object sender, MouseEventArgs e)
    {
        _heroTimer?.Stop();
    }

    private void HeroPanel_MouseLeave(object sender, MouseEventArgs e)
    {
        RestartHeroRotationTimer();
    }

    private async void HeroPlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentHeroItem is null || Shell.Api is null) return;
        Shell.ShowBusy("正在准备播放…");
        try
        {
            await Shell.StartPlaybackAsync(_currentHeroItem, null, Shell.OperationToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Shell.ShowMainError("播放失败", ex);
        }
        finally
        {
            Shell.HideBusy();
        }
    }

    private async void HeroDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentHeroItem is null) return;
        await Shell.OpenDetailAsync(_currentHeroItem);
    }

    // ===================================================================
    // 视口图片调度（横向行 + 纵向整页）
    // ===================================================================

    private void CleanStaleHomeRowViewports()
    {
        var stale = _homeRowViewports.Where(pair => !_homeRowsByKey.ContainsKey(pair.Value.Key)).Select(p => p.Key).ToList();
        foreach (var scroller in stale) _homeRowViewports.Remove(scroller);
    }

    private void DynamicHomeRow_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroller) return;
        if (scroller.DataContext is not HomeRowViewModel row)
        {
            if (!_homeRowViewports.TryGetValue(scroller, out row!)) return;
        }
        else
        {
            _homeRowViewports[scroller] = row;
        }

        ScheduleHorizontalViewport(row.Cards, preferBackdrop: row.PreferBackdrop, scroller, row.CellWidth);
    }

    private void HomeScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        ScheduleVisibleHomeRowsViewport();
        Shell.UpdateTopBarScrim(HomeScroll.VerticalOffset > 24);
    }

    private void ScheduleVisibleHomeRowsViewport()
    {
        if (Shell.Images is null || Visibility != Visibility.Visible || Shell.ViewportImageToken.IsCancellationRequested) return;
        if (HomeScroll.ViewportHeight <= 0) return;

        foreach (var pair in _homeRowViewports.ToArray())
        {
            var scroller = pair.Key;
            var row = pair.Value;
            if (!scroller.IsLoaded || scroller.Visibility != Visibility.Visible) continue;
            try
            {
                var point = scroller.TranslatePoint(new Point(0, 0), HomeScroll);
                var height = Math.Max(120, scroller.ActualHeight);
                const double margin = 520;
                if (point.Y < HomeScroll.ViewportHeight + margin && point.Y + height > -margin)
                {
                    ScheduleHorizontalViewport(row.Cards, preferBackdrop: row.PreferBackdrop, scroller, row.CellWidth);
                }
            }
            catch { }
        }
    }

    private void ScheduleHorizontalViewportForRegisteredRow(HomeRowViewModel row)
    {
        foreach (var (scroller, r) in _homeRowViewports)
        {
            if (ReferenceEquals(r, row) && scroller.IsLoaded)
            {
                ScheduleHorizontalViewport(row.Cards, preferBackdrop: row.PreferBackdrop, scroller, row.CellWidth);
                break;
            }
        }
    }

    private void ScheduleHorizontalViewport(
        IReadOnlyList<MediaCardViewModel> cards,
        bool preferBackdrop,
        ScrollViewer scroller,
        double cellWidth)
    {
        if (Shell.Images is null || cards.Count == 0 || Shell.ViewportImageToken.IsCancellationRequested) return;

        var viewport = scroller.ViewportWidth > 1 ? scroller.ViewportWidth : Math.Max(700, ActualWidth - 310);
        var first = Math.Max(0, (int)Math.Floor(scroller.HorizontalOffset / cellWidth) - 1);
        var visibleCount = Math.Max(4, (int)Math.Ceiling(viewport / cellWidth) + 3);
        var visibleEnd = Math.Min(cards.Count, first + visibleCount);

        ScheduleCardRange(cards, preferBackdrop, first, visibleEnd - first, ImageRequestPriority.Visible);

        // Only warm one short look-ahead window. This keeps fast scrolling responsive without
        // allowing a 100-item library to flood the network queue.
        var prefetchStart = visibleEnd;
        var prefetchCount = Math.Min(6, cards.Count - prefetchStart);
        if (prefetchCount > 0)
            ScheduleCardRange(cards, preferBackdrop, prefetchStart, prefetchCount, ImageRequestPriority.Prefetch);
    }

    private void ScheduleCardRange(
        IReadOnlyList<MediaCardViewModel> cards,
        bool preferBackdrop,
        int start,
        int count,
        ImageRequestPriority priority)
    {
        if (Shell.Images is null || count <= 0) return;
        var token = Shell.ViewportImageToken;
        var end = Math.Min(cards.Count, start + count);

        for (var i = Math.Max(0, start); i < end; i++)
        {
            var card = cards[i];
            if (!card.TryBeginImageLoad()) continue;
            _ = LoadCardImageAsync(card, preferBackdrop, priority, token);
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

    // ===================================================================
    // 滚动（委托壳窗口的阻尼控制器）
    // ===================================================================

    private void VerticalScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroller) return;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift
            && FindHorizontalShelf(e.OriginalSource as DependencyObject, scroller) is { } shelf)
        {
            Shell.QueueSmoothScroll(shelf, e.Delta, horizontal: true);
            e.Handled = true;
            return;
        }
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

        Shell.QueueSmoothScroll(HomeScroll, e.Delta, horizontal: false);
        e.Handled = true;
    }

    private static ScrollViewer? FindHorizontalShelf(DependencyObject? origin, ScrollViewer outerScroller)
    {
        for (var current = origin; current is not null && !ReferenceEquals(current, outerScroller); current = GetVisualOrLogicalParent(current))
        {
            if (current is ScrollViewer candidate
                && candidate.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled
                && candidate.ScrollableWidth > 0)
                return candidate;
        }
        return null;
    }

    private static DependencyObject? GetVisualOrLogicalParent(DependencyObject child)
    {
        if (child is Visual || child is System.Windows.Media.Media3D.Visual3D)
            return VisualTreeHelper.GetParent(child) ?? LogicalTreeHelper.GetParent(child);
        return LogicalTreeHelper.GetParent(child);
    }
}
