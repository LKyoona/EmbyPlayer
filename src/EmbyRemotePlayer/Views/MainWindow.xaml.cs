using EmbyRemotePlayer.Components;
using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using EmbyRemotePlayer.ViewModels;
using EmbyRemotePlayer.Views.Pages;
using System.Windows.Media.Animation;

namespace EmbyRemotePlayer.Views;

/// <summary>
/// MainWindow · 壳与路由器（v0.11 页面化 UI 骨架）。
/// 不再承载任何页面业务：窗口只负责
/// ① 导航轨 / 顶栏 / 全局遮罩三类壳级 UI；
/// ② 页面路由（ConnectPage / HomePage / BrowsePage / DetailPage 的显隐与转场）；
/// ③ 会话生命周期（API 客户端与图片管线的创建销毁、全局操作令牌、视口图片会话）；
/// ④ 卡片点击的跨页分发与播放器窗口托管。
/// 页面业务逻辑分别在 Views/Pages/ 下的四个页面控件内。
/// </summary>
public partial class MainWindow : Window
{
    private readonly ProfileStore _profileStore = new();
    private readonly AppSettings _settings;
    private CancellationTokenSource? _operationCts;
    private EmbyApiClient? _api;
    private ImageCacheService? _images;
    private ServerProfile? _activeProfile;
    private PlayerPage? _playerPage;
    private bool _openingPlayer;
    private CancellationTokenSource? _playerOpenCts;
    private bool _restoreBrowseMaximized;
    private bool _shellClosing;
    private bool _windowCloseReady;
    private bool _loaded;
    private CancellationTokenSource? _busyDelayCts;
    private CancellationTokenSource? _viewportImageCts;
    private DispatcherTimer? _errorToastTimer;
    private readonly SmoothScrollController _smoothScroll = new();
    private readonly HashSet<string> _prefetchedCardIds = new(StringComparer.Ordinal);

    private enum MainViewKind { Home, Browse, Detail }
    private MainViewKind _mainView = MainViewKind.Home;

    public MainWindow()
    {
        InitializeComponent();
        var appVer = typeof(MainWindow).Assembly.GetName().Version;
        AppVersionText.Text = appVer is null ? "v0.0.0" : $"v{appVer.ToString(appVer.Revision > 0 ? 4 : 3)}";
        App.ConfigureAdaptiveWindow(
            this,
            widthRatio: 0.90,
            heightRatio: 0.88,
            minimumWidth: 900,
            minimumHeight: 580,
            maximumDesignWidth: 1720,
            maximumDesignHeight: 1040);
        _settings = _profileStore.Load();

        // 页面在 XAML 中实例化；注入壳引用后页面才能访问服务与会话。
        ConnectPageView.Shell = this;
        HomePageView.Shell = this;
        BrowsePageView.Shell = this;
        DetailPageView.Shell = this;
        ConnectPageView.ShowListState();
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        var profile = _settings.Profiles.FirstOrDefault(p => p.ProfileId == _settings.LastProfileId && p.AutoConnect)
                      ?? _settings.Profiles.FirstOrDefault(p => p.AutoConnect);
        if (profile is not null)
            await ConnectPageView.ConnectSavedProfileAsync(profile, silent: true);
    }

    // ===================================================================
    // 页面可见的服务与会话表面
    // ===================================================================

    public EmbyApiClient? Api => _api;
    public ImageCacheService? Images => _images;
    public AppSettings Settings => _settings;
    public ProfileStore Profiles => _profileStore;
    public HashSet<string> PrefetchedCardIds => _prefetchedCardIds;
    public bool IsDetailOpen => DetailPageView.Visibility == Visibility.Visible;
    public bool IsConnected => ConnectedArea.Visibility == Visibility.Visible;
    public ServerProfile? ActiveProfile => _activeProfile;

    /// <summary>供壳与页面使用的 Hero 轮播停止入口（详情打开时暂停轮播）。</summary>
    public void StopHeroRotation() => HomePageView.OnHidden();

    public CancellationToken OperationToken => _operationCts?.Token ?? CancellationToken.None;

    public CancellationToken BeginOperation()
    {
        CancelCurrentOperation();
        _operationCts = new CancellationTokenSource();
        return _operationCts.Token;
    }

    public void CancelCurrentOperation()
    {
        try { _operationCts?.Cancel(); } catch { }
        _operationCts?.Dispose();
        _operationCts = null;
    }

    public void SaveSettings() => _profileStore.Save(_settings);

    public void QueueSmoothScroll(ScrollViewer scroller, int wheelDelta, bool horizontal) =>
        _smoothScroll.Queue(scroller, wheelDelta, horizontal);

    // ---- 视口图片会话：同一时刻只有一个页面拥有网络预算 ----

    public void BeginViewportImageSession()
    {
        SuspendViewportImageSession();
        _viewportImageCts = new CancellationTokenSource();
    }

    public void SuspendViewportImageSession()
    {
        try { _viewportImageCts?.Cancel(); } catch { }
        _viewportImageCts?.Dispose();
        _viewportImageCts = null;
    }

    public CancellationToken ViewportImageToken => _viewportImageCts?.Token ?? CancellationToken.None;

    // ---- 全局遮罩 ----

    public void ShowBusy(string text)
    {
        BusyText.Text = text;
        try { _busyDelayCts?.Cancel(); } catch { }
        _busyDelayCts?.Dispose();
        var cts = new CancellationTokenSource();
        _busyDelayCts = cts;

        // Cache hits commonly finish within a frame. Delaying the blocking overlay prevents
        // a distracting flash while still giving clear feedback for a real network wait.
        _ = ShowBusyAfterDelayAsync(cts);
    }

    private async Task ShowBusyAfterDelayAsync(CancellationTokenSource owner)
    {
        try
        {
            await Task.Delay(180, owner.Token);
            if (!owner.IsCancellationRequested && ReferenceEquals(_busyDelayCts, owner) )
            {
                HomePageView.SetLoadingState(IsConnected && _mainView == MainViewKind.Home);
                BusyOverlay.BeginAnimation(OpacityProperty, null);
                BusyOverlay.Opacity = 1;
                BusyOverlay.Visibility = Visibility.Visible;
                var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 160 : 0))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                BusyOverlay.BeginAnimation(UIElement.OpacityProperty, anim);
            }
        }
        catch (OperationCanceledException) { }
    }

    public void HideBusy()
    {
        HomePageView.SetLoadingState(false);
        try { _busyDelayCts?.Cancel(); } catch { }
        _busyDelayCts?.Dispose();
        _busyDelayCts = null;

        if (BusyOverlay.Visibility == Visibility.Visible)
        {
            var anim = new DoubleAnimation(BusyOverlay.Opacity, 0, TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 120 : 0))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            anim.Completed += (s, e) =>
            {
                if (_busyDelayCts is null)
                {
                    BusyOverlay.Visibility = Visibility.Collapsed;
                    BusyOverlay.BeginAnimation(OpacityProperty, null);
                }
            };
            BusyOverlay.BeginAnimation(UIElement.OpacityProperty, anim);
        }
        else
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    public void ShowMainError(string title, Exception ex)
    {
        LogService.Warning(title, ex);
        ShowErrorToast(title, ex.Message);
    }

    public void ShowErrorToast(string title, string message)
    {
        MainErrorTitle.Text = title;
        MainErrorText.Text = message;
        MainErrorToast.Visibility = Visibility.Visible;

        if (_errorToastTimer is null)
        {
            _errorToastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
            _errorToastTimer.Tick += (_, _) =>
            {
                _errorToastTimer.Stop();
                MainErrorToast.Visibility = Visibility.Collapsed;
            };
        }
        _errorToastTimer.Stop();
        _errorToastTimer.Start();
    }

    private void MainErrorToast_Click(object sender, MouseButtonEventArgs e)
    {
        _errorToastTimer?.Stop();
        MainErrorToast.Visibility = Visibility.Collapsed;
    }

    // ===================================================================
    // 会话生命周期
    // ===================================================================

    /// <summary>
    /// ConnectPage 已创建并完成认证的 API 客户端在此交接给壳。
    /// 会话（SetSession）由调用方先行完成；随后必须调用 EnterApplicationAsync。
    /// </summary>
    public void SwapApiClient(EmbyApiClient api) => ReplaceApi(api);

    /// <summary>登录成功 / 自动连接成功后由 ConnectPage 调用：建立图片管线并进入首页。</summary>
    public async Task EnterApplicationAsync(ServerProfile profile)
    {
        _activeProfile = profile;
        if (_api is null) throw new InvalidOperationException("EnterApplicationAsync 需要先经 SwapApiClient 交接已认证的客户端。");
        _images = new ImageCacheService(_api);
        _settings.LastProfileId = profile.ProfileId;
        _profileStore.Save(_settings);

        UpdateUserAvatar(profile, _api.CurrentUser);
        _ = LoadUserAvatarAsync(profile, _api.CurrentUser, OperationToken);

        ShowConnectedUi();
        await NavigateHomeAsync();
        _api.PrefetchHome();
    }

    private void ShowConnectedUi()
    {
        ConnectPageView.Visibility = Visibility.Collapsed;
        ConnectedArea.Visibility = Visibility.Visible;
        HomeNavButton.Visibility = LibrariesNavButton.Visibility = FavoritesNavButton.Visibility = Visibility.Visible;
        SearchHost.Visibility = Visibility.Visible;
        ShowMainView(HomePageView);
        _mainView = MainViewKind.Home;
        SetActiveNavigation(HomeNavButton);
        SetPageTitle(string.Empty, visible: false);
        UpdateBackButton(visible: false);
    }

    private void ShowDisconnectedUi()
    {
        ClosePlayer();
        ReplaceApi(null);
        _activeProfile = null;
        ConnectedArea.Visibility = Visibility.Collapsed;
        HomeNavButton.Visibility = LibrariesNavButton.Visibility = FavoritesNavButton.Visibility = Visibility.Collapsed;
        ConnectPageView.Visibility = Visibility.Visible;
        SearchHost.Visibility = Visibility.Collapsed;
        SetPageTitle(string.Empty, visible: false);
        UpdateBackButton(visible: false);
    }

    /// <summary>会话失效 / 登出时由页面调用：切回连接页并进入登录态。</summary>
    public void RequestLogin(ServerProfile? profile, string? error)
    {
        ShowDisconnectedUi();
        if (profile is not null)
            ConnectPageView.PrepareLogin(profile, error);
        else
            ConnectPageView.ShowListState();
    }

    /// <summary>替换 API 客户端：销毁旧实例并整体重置页面状态。</summary>
    private void ReplaceApi(EmbyApiClient? api)
    {
        var old = _api;
        if (!ReferenceEquals(old, api)) _playerOpenCts?.Cancel();
        var oldImages = _images;
        if (old is not null) old.MetadataUpdated -= Api_MetadataUpdated;
        _api = api;
        if (_api is not null) _api.MetadataUpdated += Api_MetadataUpdated;
        _images = null;
        try { _viewportImageCts?.Cancel(); } catch { }
        _viewportImageCts?.Dispose();
        _viewportImageCts = null;
        _prefetchedCardIds.Clear();
        HideBusy();
        HomePageView.ResetState();
        BrowsePageView.ResetState();
        DetailPageView.ResetState();
        oldImages?.Dispose();
        old?.Dispose();
    }

    private void Api_MetadataUpdated(string endpoint)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(new Action(() => _ = HomePageView.ApplyVisibleMetadataRefreshAsync(endpoint)), DispatcherPriority.Background);
    }

    // ===================================================================
    // 壳级 UI：导航轨 / 顶栏
    // ===================================================================

    private void SetActiveNavigation(Button? active)
    {
        foreach (var button in new[] { HomeNavButton, LibrariesNavButton, FavoritesNavButton })
            button.Tag = ReferenceEquals(button, active) ? "Active" : null;
    }

    private void SetPageTitle(string text, bool visible)
    {
        PageTitleText.Text = text;
        PageTitleText.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateBackButton(bool visible)
    {
        TopBackButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>顶栏底衬随滚动渐实：页面顶部时透明悬浮于内容之上，滚过后变实保证可读性。</summary>
    public void UpdateTopBarScrim(bool solid)
    {
        var target = solid ? 1.0 : 0.0;
        if (TopBarScrim.Opacity == target) return;
        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        TopBarScrim.BeginAnimation(OpacityProperty, anim);
    }

    private void ShowMainView(FrameworkElement view)
    {
        bool entering = view.Visibility != Visibility.Visible;
        HomePageView.Visibility = ReferenceEquals(view, HomePageView) ? Visibility.Visible : Visibility.Collapsed;
        BrowsePageView.Visibility = ReferenceEquals(view, BrowsePageView) ? Visibility.Visible : Visibility.Collapsed;
        DetailPageView.Visibility = ReferenceEquals(view, DetailPageView) ? Visibility.Visible : Visibility.Collapsed;
        if (entering && SystemParameters.ClientAreaAnimation)
        {
            view.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
    }

    private void UpdateUserAvatar(ServerProfile profile, EmbyUser? user)
    {
        var name = !string.IsNullOrWhiteSpace(user?.Name)
            ? user.Name
            : (!string.IsNullOrWhiteSpace(profile.UserName) ? profile.UserName : "用户");
        var initial = string.IsNullOrWhiteSpace(name) ? "U" : name.Trim()[..1].ToUpperInvariant();

        UserAvatarInitialsText.Text = initial;
        UserAvatarButton.ToolTip = $"{name} · {profile.FriendlyName}";
        UserAvatarButton.Visibility = Visibility.Visible;
    }

    private async Task LoadUserAvatarAsync(ServerProfile profile, EmbyUser? user, CancellationToken token)
    {
        if (_images is null || string.IsNullOrWhiteSpace(profile.UserId)) return;
        var tag = user?.PrimaryImageTag ?? profile.UserPrimaryImageTag;

        try
        {
            var avatar = await _images.GetUserAvatarAsync(profile.UserId, tag, 128, token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (avatar is not null)
                {
                    UserAvatarImage.Source = avatar;
                    UserAvatarImage.Visibility = Visibility.Visible;
                }
                else
                {
                    UserAvatarImage.Source = null;
                    UserAvatarImage.Visibility = Visibility.Collapsed;
                }
            }, DispatcherPriority.Background, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Warning($"Unable to load user avatar for {profile.UserId}.", ex);
            await Dispatcher.InvokeAsync(() =>
            {
                UserAvatarImage.Source = null;
                UserAvatarImage.Visibility = Visibility.Collapsed;
            }, DispatcherPriority.Background, token);
        }
    }

    // ===================================================================
    // 页面路由
    // ===================================================================

    private async void HomeNavButton_Click(object sender, RoutedEventArgs e) => await NavigateHomeAsync();

    public async Task NavigateHomeAsync()
    {
        if (_api is null) return;
        CloseDetailInternal();
        SetActiveNavigation(HomeNavButton);
        SetPageTitle(string.Empty, visible: false);
        UpdateBackButton(visible: false);
        ShowMainView(HomePageView);
        _mainView = MainViewKind.Home;
        await HomePageView.LoadAsync();
    }

    private async void LibrariesNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;
        CloseDetailInternal();
        SetActiveNavigation(LibrariesNavButton);
        SetPageTitle("媒体库", visible: true);
        UpdateBackButton(visible: false);
        ShowMainView(BrowsePageView);
        _mainView = MainViewKind.Browse;
        var token = BeginOperation();
        ShowBusy("正在加载媒体库…");
        try
        {
            var items = await _api.GetViewsAsync(token);
            BrowsePageView.ResetBackStack();
            await BrowsePageView.ShowAsync(new NavigationState(BrowseKind.LibraryRoot, "媒体库"), items, false, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowMainError("媒体库加载失败", ex); }
        finally { HideBusy(); }
    }

    private async void FavoritesNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;
        CloseDetailInternal();
        SetActiveNavigation(FavoritesNavButton);
        SetPageTitle("收藏", visible: true);
        UpdateBackButton(visible: false);
        ShowMainView(BrowsePageView);
        _mainView = MainViewKind.Browse;
        var token = BeginOperation();
        ShowBusy("正在加载收藏…");
        try
        {
            var items = await _api.GetFavoriteItemsAsync(token);
            BrowsePageView.ResetBackStack();
            await BrowsePageView.ShowAsync(new NavigationState(BrowseKind.Favorites, "收藏"), items, false, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowMainError("收藏加载失败", ex); }
        finally { HideBusy(); }
    }

    /// <summary>卡片点击的跨页分发：可浏览 → 下钻；人物 → 作品页；可播 → 详情。</summary>
    public async Task HandleCardClickAsync(MediaCardViewModel card)
    {
        if (card.Item.CanBrowse)
        {
            await BrowseIntoAsync(card.Item);
            return;
        }
        if (string.Equals(card.Item.Type, "Person", StringComparison.OrdinalIgnoreCase))
        {
            await BrowsePersonAsync(card.Item);
            return;
        }
        if (card.Item.CanPlay)
        {
            await OpenDetailAsync(card.Item);
        }
    }

    /// <summary>卡片悬停预热（180ms 驻留防抖）：预热下钻列表与播放协商元数据。</summary>
    public async Task HandleCardHoverAsync(FrameworkElement? element, MediaCardViewModel card)
    {
        if (_api is null || element is null) return;
        if (_prefetchedCardIds.Contains(card.Item.Id)) return;

        try { await Task.Delay(180, OperationToken); }
        catch (OperationCanceledException) { return; }
        if (!element.IsMouseOver || _api is null || !_prefetchedCardIds.Add(card.Item.Id)) return;

        if (card.Item.CanBrowse) _api.PrefetchChildren(card.Item.Id);
        if (card.Item.CanPlay) _api.PrefetchItem(card.Item.Id);
    }

    /// <summary>详情页“相关卡片”下钻入口（先关详情再进入目录列表）。</summary>
    public Task OpenBrowseIntoAsync(EmbyItem parent) => BrowseIntoAsync(parent);

    private async Task BrowseIntoAsync(EmbyItem parent)
    {
        if (_api is null) return;
        var token = BeginOperation();
        ShowBusy("正在加载内容…");
        try
        {
            IReadOnlyList<EmbyItem> items = await _api.GetItemsAsync(parent.Id, token);
            items = BrowseDedupe.DeduplicateBrowseItems(items);

            // Single-file movie folders: skip the one-card intermediate list and open the
            // detail page directly; 返回 still returns to the list we just left.
            if (items.Count == 1 && items[0].CanPlay && !items[0].CanBrowse)
            {
                await OpenDetailAsync(items[0]);
                return;
            }

            if (BrowsePageView.Visibility == Visibility.Visible)
                BrowsePageView.PushSnapshot();
            ShowMainView(BrowsePageView);
            _mainView = MainViewKind.Browse;
            SetPageTitle(parent.DisplayName, visible: true);
            await BrowsePageView.ShowAsync(new NavigationState(BrowseKind.Parent, parent.DisplayName, parent.Id), items, true, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowMainError("内容加载失败", ex); }
        finally { HideBusy(); }
    }

    private async Task BrowsePersonAsync(EmbyItem person)
    {
        if (_api is null) return;
        var token = BeginOperation();
        ShowBusy($"正在加载 {person.Name} 的作品…");
        try
        {
            var items = await _api.GetPersonItemsAsync(person.Id, token);
            if (BrowsePageView.Visibility == Visibility.Visible)
                BrowsePageView.PushSnapshot();
            ShowMainView(BrowsePageView);
            _mainView = MainViewKind.Browse;
            SetPageTitle(person.Name ?? string.Empty, visible: true);
            await BrowsePageView.ShowAsync(new NavigationState(BrowseKind.Parent, person.Name ?? string.Empty, person.Id), items, true, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowMainError("人物作品加载失败", ex); }
        finally { HideBusy(); }
    }

    private void SearchCommitAsync()
    {
        if (_api is null || string.IsNullOrWhiteSpace(SearchTextBox.Text)) return;
        SetActiveNavigation(null);
        var term = SearchTextBox.Text.Trim();
        var token = BeginOperation();
        ShowBusy($"正在搜索“{term}”…");
        _ = SearchCommitCoreAsync(term, token);
    }

    private async Task SearchCommitCoreAsync(string term, CancellationToken token)
    {
        try
        {
            var items = await _api!.SearchAsync(term, token);
            // Searching is a navigation step, not a stack reset: the previous browse
            // context survives so 返回 restores it with its scroll offset.
            if (BrowsePageView.Visibility == Visibility.Visible)
                BrowsePageView.PushSnapshot();
            ShowMainView(BrowsePageView);
            _mainView = MainViewKind.Browse;
            SetPageTitle($"搜索：{term}", visible: true);
            await BrowsePageView.ShowAsync(new NavigationState(BrowseKind.Search, $"搜索：{term}", SearchTerm: term), items, false, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowMainError("搜索失败", ex); }
        finally { HideBusy(); }
    }

    private void TopBackButton_Click(object sender, RoutedEventArgs e) => _ = GoBackAsync();

    /// <summary>统一返回：详情 → 回主页面；浏览 → 出栈；空栈 → 首页。返回 true 表示已处理。</summary>
    public async Task<bool> GoBackAsync()
    {
        if (DetailPageView.Visibility == Visibility.Visible)
        {
            CloseDetail();
            return true;
        }
        if (ConnectedArea.Visibility == Visibility.Visible && BrowsePageView.Visibility == Visibility.Visible)
        {
            if (await BrowsePageView.GoBackAsync()) return true;
            await NavigateHomeAsync();
            return true;
        }
        return false;
    }

    // ===================================================================
    // 详情页路由
    // ===================================================================

    public async Task OpenDetailAsync(EmbyItem listItem)
    {
        HomePageView.OnHidden();
        UpdateBackButton(visible: false);
        SetPageTitle(string.Empty, visible: false);
        ShowMainView(DetailPageView);
        _mainView = MainViewKind.Detail;
        await DetailPageView.ShowAsync(listItem);
    }

    /// <summary>关闭详情并恢复进入前的主页面（含视口图片会话与 Hero 恢复）。</summary>
    public void CloseDetail()
    {
        DetailPageView.Hide();
        BeginViewportImageSession();
        if (_mainView == MainViewKind.Browse)
        {
            ShowMainView(BrowsePageView);
            SetPageTitle(BrowsePageView.CurrentTitle, visible: true);
            UpdateBackButton(BrowsePageView.CanGoBack);
            BrowsePageView.OnResumed();
        }
        else
        {
            ShowMainView(HomePageView);
            SetPageTitle(string.Empty, visible: false);
            UpdateBackButton(visible: false);
            HomePageView.OnShown();
        }
    }

    private void CloseDetailInternal()
    {
        if (DetailPageView.Visibility != Visibility.Visible) return;
        DetailPageView.Hide();
        BeginViewportImageSession();
    }

    // ===================================================================
    // 播放器窗口托管
    // ===================================================================

    public async Task StartPlaybackAsync(EmbyItem item, string? sourceId = null, CancellationToken token = default)
    {
        var api = _api;
        if (api is null || _openingPlayer || _shellClosing) return;

        if (_playerPage is not null)
        {
            EnsurePlayerOverlayVisible();
            return;
        }

        _openingPlayer = true;
        using var open = CancellationTokenSource.CreateLinkedTokenSource(token);
        _playerOpenCts = open;
        try
        {
            await OpenPlayerAsync(api, item, sourceId, open.Token);
        }
        finally
        {
            _playerOpenCts = null;
            _openingPlayer = false;
        }
    }

    private async Task OpenPlayerAsync(EmbyApiClient api, EmbyItem item, string? sourceId, CancellationToken token)
    {
        // Hijack-proxy servers publish unscraped movies as "Folder"/"VideoFolder" shells with
        // no MediaSources of their own; PlaybackInfo on them answers 410 Gone. Resolve the
        // shell to the real playable item inside it before negotiating.
        if (!item.CanPlay)
        {
            var resolved = await ResolvePlayableItemAsync(item, token);
            if (resolved is null)
                throw new EmbyApiException("该条目没有可直接播放的视频内容。");
            item = resolved;
            sourceId = null;
        }

        PlaybackPlan plan;
        if (ReferenceEquals(item, DetailPageView.CurrentItem))
        {
            try
            {
                var playbackInfo = await DetailPageView.GetPlaybackInfoAsync(item, token);
                plan = api.CreatePlaybackPlan(item, playbackInfo, sourceId);
            }
            catch (Exception prefetchError) when (prefetchError is not OperationCanceledException)
            {
                LogService.Warning("Prefetched PlaybackInfo could not be reused; retrying negotiation.", prefetchError);
                plan = await api.CreatePlaybackPlanAsync(item, sourceId, token);
            }
        }
        else
        {
            plan = await api.CreatePlaybackPlanAsync(item, sourceId, token);
        }

        var player = await PlayerPage.CreateAsync(api, plan, _settings, SaveSettings, token);
        if (token.IsCancellationRequested || _shellClosing || !ReferenceEquals(api, _api))
        {
            player.Close();
            return;
        }

        // 播放期间主页面退后台：停掉 Hero 轮播计时器、挂起视口图片会话，
        // 不让看不见的页面和播放抢带宽；关闭时在 PlayerPage_Closed 里恢复。
        HomePageView.OnHidden();
        SuspendViewportImageSession();

        player.Shell = this;
        _playerPage = player;
        player.Closed += PlayerPage_Closed;
        PreparePlaybackWindow();
        PlayerHost.Children.Add(player);
        EnsurePlayerOverlayVisible();
    }

    private void PreparePlaybackWindow()
    {
        _restoreBrowseMaximized = WindowState == WindowState.Maximized;
        if (_restoreBrowseMaximized) WindowState = WindowState.Normal;
    }

    private void RestoreBrowseWindow()
    {
        if (_restoreBrowseMaximized && !_shellClosing) WindowState = WindowState.Maximized;
        _restoreBrowseMaximized = false;
    }

    private void EnsurePlayerOverlayVisible()
    {
        PlayerHost.Visibility = Visibility.Visible;
        TopBar.Visibility = Visibility.Collapsed;
        // 收起主页面区：各页面滚动/视口调度的守卫随即停止，不再与播放抢带宽
        AppArea.Visibility = Visibility.Collapsed;
        Activate();
        if (_playerPage is { IsKeyboardFocusWithin: false } player) player.Focus();
    }

    /// <summary>
    /// Resolves a non-playable item (Folder shell / boxset / series) to the first real video
    /// beneath it. Uses the recursive typed query that works on hijack proxies, then the
    /// detail-item hydration as last resort.
    /// </summary>
    private async Task<EmbyItem?> ResolvePlayableItemAsync(EmbyItem item, CancellationToken token)
    {
        if (_api is null) return null;

        // 1. Recursive typed query — the only shape hijack proxies answer for folder shells.
        try
        {
            var found = await _api.GetPlayableChildrenAsync(item.Id, token);
            var pick = found.FirstOrDefault(i => i.CanPlay && i.MediaSources is { Count: > 0 })
                       ?? found.FirstOrDefault(i => i.CanPlay);
            if (pick is not null) return pick;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { LogService.Warning($"Playable-children lookup failed for {item.Id}.", ex); }

        // 2. Hydrated detail item sometimes carries MediaSources even when the list did not.
        try
        {
            var hydrated = await _api.GetItemAsync(item.Id, token);
            if (hydrated.CanPlay && hydrated.MediaSources is { Count: > 0 }) return hydrated;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { LogService.Warning($"Detail hydration failed for {item.Id}.", ex); }

        return null;
    }

    private async void PlayerPage_Closed(object? sender, EventArgs e)
    {
        if (sender is PlayerPage player)
        {
            player.Closed -= PlayerPage_Closed;
            PlayerHost.Children.Remove(player);
        }
        var playedItemIds = _playerPage?.PlayedItemIds?.ToArray() ?? Array.Empty<string>();
        _playerPage = null;

        PlayerHost.Visibility = Visibility.Collapsed;
        TopBar.Visibility = Visibility.Visible;
        AppArea.Visibility = Visibility.Visible;
        RestoreBrowseWindow();
        if (_shellClosing) return;
        BeginViewportImageSession();
        HomePageView.OnShown();

        // Progress/UserData are the pieces that really changed. Invalidate only played items and
        // Resume; posters/library structure stay hot in memory and on disk.
        foreach (var playedItemId in playedItemIds)
            _api?.InvalidatePlaybackDerivedMetadata(playedItemId);
        if (ConnectedArea.Visibility == Visibility.Visible)
            await HomePageView.RefreshResumeSectionAsync();
    }

    public void ClosePlayer()
    {
        // 播放页的关闭是异步流水线（停流上报 → VLC 释放 → Closed 事件），
        // 覆盖层的隐藏与主界面恢复统一在 PlayerPage_Closed 里完成。
        _playerPage?.Close();
    }

    // ===================================================================
    // 搜索框（顶栏）
    // ===================================================================

    private void SearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SearchCommitAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(SearchTextBox.Text))
            {
                SearchTextBox.Text = string.Empty;
            }
            else
            {
                Keyboard.ClearFocus();
            }
        }
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(SearchTextBox.Text);
        SearchPlaceholderText.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        SearchClearButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        SearchShortcutBadge.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SearchClearButton_Click(object sender, RoutedEventArgs e)
    {
        SearchTextBox.Text = string.Empty;
        SearchTextBox.Focus();
    }

    // ===================================================================
    // 壳级交互：侧边栏 / 快捷键 / 窗口
    // ===================================================================

    private void OpenDebugConsoleButton_Click(object sender, RoutedEventArgs e)
    {
        UserMenuPopup.IsOpen = false;
        DebugConsoleWindow.ShowFor(this);
    }

    private void UserAvatarButton_Click(object sender, RoutedEventArgs e)
    {
        UserMenuPopup.IsOpen = !UserMenuPopup.IsOpen;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 内嵌播放时按键交给播放页处理（Preview 隧道从窗口根开始，
        // 这里只保留 F12 诊断，其余全部放行给 PlayerPage 的快捷键逻辑）。
        if (PlayerHost.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.F12)
            {
                DebugConsoleWindow.ShowFor(this);
                e.Handled = true;
            }
            else if (_playerPage is { IsKeyboardFocusWithin: false } player)
            {
                player.HandlePlaybackKey(e);
            }
            return;
        }

        var navigateBack = (Keyboard.Modifiers & ModifierKeys.Alt) != 0 &&
                           (e.Key == Key.Left || e.SystemKey == Key.Left);
        if (navigateBack)
        {
            _ = GoBackAsync();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (DetailPageView.Visibility == Visibility.Visible)
            {
                CloseDetail();
                e.Handled = true;
            }
            else if (ConnectPageView.IsLoginState)
            {
                ConnectPageView.ShowListState();
                e.Handled = true;
            }
            else if (ConnectedArea.Visibility == Visibility.Visible && BrowsePageView.Visibility == Visibility.Visible)
            {
                _ = GoBackAsync();
                e.Handled = true;
            }
            if (e.Handled) return;
        }

        if (e.Key == Key.F12)
        {
            DebugConsoleWindow.ShowFor(this);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && (e.Key == Key.F || e.Key == Key.K))
        {
            FocusSearchBoxFromAnywhere();
            e.Handled = true;
        }
    }

    private void FocusSearchBoxFromAnywhere()
    {
        if (_api is null || ConnectedArea.Visibility != Visibility.Visible) return;
        if (DetailPageView.Visibility == Visibility.Visible)
            CloseDetail();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SearchTextBox.Focus();
            SearchTextBox.SelectAll();
        }), DispatcherPriority.Input);
    }

    private void WindowMinimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void WindowMaximizeRestore_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void WindowClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowMaximizeIcon is not null)
        {
            WindowMaximizeIcon.Data = WindowState == WindowState.Maximized
                ? Geometry.Parse("M 4,8 L 4,18 L 14,18 L 14,8 Z M 7,5 L 17,5 L 17,15 L 14,15 M 7,8 L 7,5")
                : (Geometry)FindResource("GeoWindowMax");
        }
        if (WindowMaximizeButton is not null)
        {
            WindowMaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "还原" : "最大化";
        }
    }

    private void SwitchServerButton_Click(object sender, RoutedEventArgs e)
    {
        UserMenuPopup.IsOpen = false;
        ClosePlayer();
        RequestLogin(null, null);
    }

    private async void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        UserMenuPopup.IsOpen = false;
        if (_activeProfile is null) return;
        if (MessageBox.Show("退出当前账号并清除本机保存的访问令牌？", "退出账号", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        ClosePlayer();
        try { if (_api is not null) await _api.LogoutAsync(); } catch { }
        UserAvatarImage.Source = null;
        UserAvatarImage.Visibility = Visibility.Collapsed;
        UserAvatarInitialsText.Text = "U";
        _profileStore.ClearToken(_activeProfile);
        RequestLogin(_activeProfile, "已退出，请重新登录。");
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_windowCloseReady) return;
        if (_shellClosing)
        {
            e.Cancel = true;
            return;
        }

        _shellClosing = true;
        HomePageView.OnWindowClosing();
        CancelCurrentOperation();
        _playerOpenCts?.Cancel();
        if (_playerPage is { } player)
        {
            e.Cancel = true;
            try { await player.CloseAsync(); }
            catch (Exception ex) { LogService.Warning("Player cleanup during window close failed.", ex); }
            ReplaceApi(null);
            _windowCloseReady = true;
            // Closing may complete synchronously; leave the current Closing event first.
            _ = Dispatcher.BeginInvoke(new Action(Close));
            return;
        }

        ReplaceApi(null);
        _windowCloseReady = true;
    }
}
