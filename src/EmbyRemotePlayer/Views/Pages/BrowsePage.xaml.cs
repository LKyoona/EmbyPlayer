using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using EmbyRemotePlayer.ViewModels;
using System.Collections.ObjectModel;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// 浏览页：媒体库根 / 收藏 / 搜索结果 / 目录下钻共用同一网格。
/// 内存快照返回栈（列表 + 滚动位置）让“返回”完全不走网络；
/// 混合纵横比列表自动拆分为分类型分组，杜绝瓦片比例错配。
/// </summary>
public partial class BrowsePage : UserControl
{
    public MainWindow Shell { get; set; } = null!;

    private const int BrowseInitialRenderCount = 36;
    private const int BrowseRenderBatchSize = 24;
    private const double PosterCellWidth = 198;
    private const double PosterCellHeight = 285;
    private const double LandscapeCellWidth = 354;
    private const double LandscapeCellHeight = 205;

    private readonly Stack<BrowseSnapshot> _navigation = new();
    private List<MediaCardViewModel> _browseCards = [];
    private readonly ObservableCollection<MediaCardViewModel> _browseVisibleCards = [];
    private List<SearchCardSection> _searchSections = [];
    private bool _browseFlatLandscape;
    private NavigationState? _currentNavigation;

    private static readonly (string Title, string[] Types, bool Landscape)[] SearchSectionOrder =
    {
        ("电影", new[] { "Movie" }, false),
        ("剧集", new[] { "Series", "Season" }, false),
        ("单集", new[] { "Episode", "Video" }, true),
        ("合集", new[] { "BoxSet" }, false),
        ("人物", new[] { "Person" }, false),
    };

    public BrowsePage()
    {
        InitializeComponent();
    }

    public string CurrentTitle => _currentNavigation?.Title ?? string.Empty;
    public bool CanGoBack => _navigation.Count > 0;

    public void ResetState()
    {
        _navigation.Clear();
        _browseCards = [];
        _browseVisibleCards.Clear();
        _browseFlatLandscape = false;
        _currentNavigation = null;
        ClearSearchSections();
        BrowseItemsControl.ItemsSource = null;
        BrowseItemsControl.Visibility = Visibility.Visible;
        SearchSectionsStack.Visibility = Visibility.Collapsed;
        BrowseEmptyText.Visibility = Visibility.Collapsed;
        BrowseBackButton.Visibility = Visibility.Collapsed;
        BrowseStatusText.Text = string.Empty;
    }

    public void ResetBackStack() => _navigation.Clear();

    /// <summary>当前网格入栈：返回时按内存快照恢复（零网络请求）。</summary>
    public void PushSnapshot()
    {
        if (Visibility != Visibility.Visible || _currentNavigation is null) return;
        _navigation.Push(new BrowseSnapshot(
            _currentNavigation,
            _browseCards.Select(card => card.Item).ToList(),
            BrowseScroll.VerticalOffset));
    }

    /// <summary>展示一批条目。可见区先渲染首批，滚动接近底部时增量补渲染。</summary>
    public async Task ShowAsync(NavigationState state, IReadOnlyList<EmbyItem> items, bool canGoBack, CancellationToken token)
    {
        // Shared servers sometimes list the same title twice (a properly scraped entry plus a
        // raw-filename "{tmdb-…}" entry pointing at the same movie). Collapse those before rendering.
        items = BrowseDedupe.DeduplicateBrowseItems(items);
        _currentNavigation = state;
        BrowseBackButton.Visibility = canGoBack || _navigation.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BrowseStatusText.Text = $"内容  {items.Count}";
        BrowseEmptyText.Text = state.Kind == BrowseKind.Search ? "没有找到相关内容" : "这里还没有内容";
        BrowseEmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Shell.BeginViewportImageSession();
        _browseCards = MediaCards.CreateCards(items);
        _browseVisibleCards.Clear();

        // Content-driven layout: episodes/videos carry 16:9 stills and belong in landscape
        // cards; movies/series carry 2:3 posters. Mixed lists split into typed sections so
        // no tile ever hosts a mismatched aspect ratio. Library roots always use wide tiles.
        var landscapeCount = _browseCards.Count(card => IsLandscapeCardItem(card.Item));

        var useSections = state.Kind == BrowseKind.Search
                          || (landscapeCount > 0 && landscapeCount < _browseCards.Count);
        _browseFlatLandscape = !useSections
                               && (state.Kind == BrowseKind.LibraryRoot || landscapeCount == _browseCards.Count);

        if (useSections)
        {
            // Grouped sections are derived purely from the item list, so the existing
            // BrowseSnapshot(State, Items, Offset) back stack restores them for free.
            BrowseItemsControl.Visibility = Visibility.Collapsed;
            SearchSectionsStack.Visibility = Visibility.Visible;
            BuildSearchSections(_browseCards);
            AppendSearchCards(BrowseInitialRenderCount);
        }
        else
        {
            BrowseItemsControl.Visibility = Visibility.Visible;
            SearchSectionsStack.Visibility = Visibility.Collapsed;
            ClearSearchSections();
            BrowseItemsControl.ItemTemplate = (DataTemplate)FindResource(_browseFlatLandscape ? "LandscapeCardTemplate" : "PosterCardTemplate");
            AppendBrowseCards(BrowseInitialRenderCount);
            BrowseItemsControl.ItemsSource = _browseVisibleCards;
        }
        Dispatcher.BeginInvoke(new Action(ScheduleBrowseViewport), DispatcherPriority.Loaded);
        await Task.CompletedTask;
    }

    /// <summary>出栈返回上一层；空栈返回 false（由壳决定回落到首页）。</summary>
    public async Task<bool> GoBackAsync()
    {
        if (_navigation.Count == 0) return false;

        var previous = _navigation.Pop();
        var token = Shell.BeginOperation();
        await ShowAsync(previous.State, previous.Items, _navigation.Count > 0, token);
        await Dispatcher.InvokeAsync(() => BrowseScroll.ScrollToVerticalOffset(previous.VerticalOffset), DispatcherPriority.Loaded);
        return true;
    }

    /// <summary>页面从详情返回后重新调度视口图片。</summary>
    public void OnResumed() => ScheduleBrowseViewport();

    private static bool IsLandscapeCardItem(EmbyItem item) =>
        item.Type is "Episode" or "Video" or "MusicVideo" or "Trailer";

    private bool IsSearchBrowseActive =>
        SearchSectionsStack.Visibility == Visibility.Visible && _searchSections.Count > 0;

    // ===================================================================
    // 分类型分组（搜索 / 混合列表）
    // ===================================================================

    private void BuildSearchSections(IReadOnlyList<MediaCardViewModel> cards)
    {
        SearchSectionsStack.Children.Clear();
        _searchSections.Clear();

        var assigned = new bool[cards.Count];
        foreach (var (title, types, landscape) in SearchSectionOrder)
        {
            var sectionCards = new List<MediaCardViewModel>();
            for (var i = 0; i < cards.Count; i++)
            {
                if (assigned[i]) continue;
                if (types.Contains(cards[i].Item.Type, StringComparer.OrdinalIgnoreCase))
                {
                    sectionCards.Add(cards[i]);
                    assigned[i] = true;
                }
            }
            if (sectionCards.Count > 0)
                _searchSections.Add(CreateSearchSection(title, sectionCards, landscape));
        }

        var rest = new List<MediaCardViewModel>();
        for (var i = 0; i < cards.Count; i++)
        {
            if (!assigned[i]) rest.Add(cards[i]);
        }
        if (rest.Count > 0)
            _searchSections.Add(CreateSearchSection("其他", rest, landscape: false));
    }

    private SearchCardSection CreateSearchSection(string title, List<MediaCardViewModel> sectionCards, bool landscape)
    {
        var section = new SearchCardSection(title, sectionCards, landscape);
        var accent = (Brush)FindResource("AccentBrush");
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 16)
        };

        header.Children.Add(new Border
        {
            Width = 4,
            Height = 26,
            Background = accent,
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center
        });

        var titleText = new TextBlock
        {
            Text = title,
            Foreground = Brushes.White,
            FontSize = 24,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(titleText);

        SearchSectionsStack.Children.Add(header);

        var control = new ItemsControl
        {
            ItemTemplate = (DataTemplate)FindResource(landscape ? "LandscapeCardTemplate" : "PosterCardTemplate"),
            ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(WrapPanel))),
            ItemsSource = section.VisibleCards,
            Margin = new Thickness(0, 0, 0, 24)
        };
        section.ItemsControl = control;
        SearchSectionsStack.Children.Add(control);
        return section;
    }

    private void ClearSearchSections()
    {
        _searchSections.Clear();
        SearchSectionsStack.Children.Clear();
    }

    private void AppendSearchCards(int count)
    {
        // Fill sections in order until the budget runs out. This guarantees every visible
        // header is followed by rendered cards while the first screen stays cheap.
        var remaining = count;
        foreach (var section in _searchSections)
        {
            if (remaining <= 0) break;
            var start = section.VisibleCards.Count;
            var addCount = Math.Min(remaining, section.Cards.Count - start);
            for (var i = 0; i < addCount; i++)
                section.VisibleCards.Add(section.Cards[start + i]);
            remaining -= addCount;
        }
    }

    private void AppendBrowseCards(int count)
    {
        if (count <= 0 || _browseVisibleCards.Count >= _browseCards.Count) return;
        var end = Math.Min(_browseCards.Count, _browseVisibleCards.Count + count);
        for (var i = _browseVisibleCards.Count; i < end; i++)
            _browseVisibleCards.Add(_browseCards[i]);
    }

    private void EnsureBrowseRenderWindow()
    {
        if (Visibility != Visibility.Visible) return;
        if (BrowseScroll.ExtentHeight <= 0 || BrowseScroll.ViewportHeight <= 0) return;

        var cellHeight = _browseFlatLandscape ? LandscapeCellHeight : PosterCellHeight;
        var remaining = BrowseScroll.ExtentHeight - (BrowseScroll.VerticalOffset + BrowseScroll.ViewportHeight);
        if (remaining > cellHeight * 2.5) return;

        if (IsSearchBrowseActive)
        {
            if (_searchSections.Any(section => section.VisibleCards.Count < section.Cards.Count))
                AppendSearchCards(BrowseRenderBatchSize);
            return;
        }
        if (_browseVisibleCards.Count < _browseCards.Count)
            AppendBrowseCards(BrowseRenderBatchSize);
    }

    // ===================================================================
    // 视口图片调度
    // ===================================================================

    private void BrowseScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        EnsureBrowseRenderWindow();
        ScheduleBrowseViewport();
        Shell.UpdateTopBarScrim(BrowseScroll.VerticalOffset > 24);
    }

    private void ScheduleBrowseViewport()
    {
        if (Shell.Images is null || _browseCards.Count == 0 || Visibility != Visibility.Visible || Shell.ViewportImageToken.IsCancellationRequested) return;

        if (IsSearchBrowseActive)
        {
            ScheduleSearchViewport();
            return;
        }

        var width = BrowseScroll.ViewportWidth > 1 ? BrowseScroll.ViewportWidth : Math.Max(700, ActualWidth - 310);
        var cellWidth = _browseFlatLandscape ? LandscapeCellWidth : PosterCellWidth;
        var cellHeight = _browseFlatLandscape ? LandscapeCellHeight : PosterCellHeight;
        var columns = Math.Max(1, (int)Math.Floor(width / cellWidth));
        var firstVisibleRow = Math.Max(0, (int)Math.Floor(BrowseScroll.VerticalOffset / cellHeight) - 1);
        var visibleRows = Math.Max(2, (int)Math.Ceiling(Math.Max(400, BrowseScroll.ViewportHeight) / cellHeight) + 2);
        var availableCount = _browseVisibleCards.Count;
        var start = Math.Min(availableCount, firstVisibleRow * columns);
        var visibleCount = Math.Min(availableCount - start, visibleRows * columns);

        ScheduleCardRange(_browseCards, preferBackdrop: _browseFlatLandscape, start, visibleCount, ImageRequestPriority.Visible);

        var prefetchStart = start + visibleCount;
        var prefetchCount = Math.Min(columns * 2, availableCount - prefetchStart);
        if (prefetchCount > 0)
            ScheduleCardRange(_browseCards, preferBackdrop: _browseFlatLandscape, prefetchStart, prefetchCount, ImageRequestPriority.Prefetch);
    }

    private void ScheduleSearchViewport()
    {
        if (BrowseScroll.ViewportHeight <= 0) return;
        var viewportTop = BrowseScroll.VerticalOffset;
        var viewportBottom = viewportTop + BrowseScroll.ViewportHeight;
        var width = BrowseScroll.ViewportWidth > 1 ? BrowseScroll.ViewportWidth : Math.Max(700, ActualWidth - 310);

        foreach (var section in _searchSections)
        {
            var availableCount = section.VisibleCards.Count;
            if (availableCount == 0) continue;
            var cellWidth = section.Landscape ? LandscapeCellWidth : PosterCellWidth;
            var cellHeight = section.Landscape ? LandscapeCellHeight : PosterCellHeight;
            var columns = Math.Max(1, (int)Math.Floor(width / cellWidth));

            // Only sections whose WrapPanel is near the vertical viewport enqueue images.
            double sectionTop, sectionHeight;
            try
            {
                var point = section.ItemsControl.TranslatePoint(new Point(0, 0), BrowseScroll);
                sectionTop = point.Y + BrowseScroll.VerticalOffset;
                sectionHeight = Math.Max(120, section.ItemsControl.ActualHeight);
            }
            catch
            {
                continue;
            }

            const double margin = 520;
            if (sectionTop > viewportBottom + margin || sectionTop + sectionHeight < viewportTop - margin) continue;

            var firstRow = Math.Max(0, (int)Math.Floor((viewportTop - sectionTop) / cellHeight) - 1);
            var renderedRows = (int)Math.Ceiling((double)availableCount / columns) - 1;
            var lastRow = Math.Min(renderedRows, (int)Math.Floor((viewportBottom - sectionTop) / cellHeight) + 1);
            if (lastRow < firstRow) continue;

            var start = firstRow * columns;
            var count = Math.Min(availableCount - start, (lastRow - firstRow + 1) * columns);
            if (count > 0)
                ScheduleCardRange(section.VisibleCards, preferBackdrop: section.Landscape, start, count, ImageRequestPriority.Visible);
        }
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
    // 滚动与返回
    // ===================================================================

    private async void BrowseBackButton_Click(object sender, RoutedEventArgs e)
    {
        await Shell.GoBackAsync();
    }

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

    private sealed record BrowseSnapshot(NavigationState State, IReadOnlyList<EmbyItem> Items, double VerticalOffset);

    private sealed class SearchCardSection(string title, List<MediaCardViewModel> cards, bool landscape)
    {
        public string Title { get; } = title;
        public List<MediaCardViewModel> Cards { get; } = cards;
        public bool Landscape { get; } = landscape;
        public ObservableCollection<MediaCardViewModel> VisibleCards { get; } = [];
        public ItemsControl ItemsControl { get; set; } = null!;
    }
}
