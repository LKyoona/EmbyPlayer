namespace EmbyRemotePlayer.Services;

/// <summary>
/// 每个客户端会构建的 Emby REST 端点的唯一出处。
/// 请求路径、缓存失效与预取共享同一批端点字符串：它们必须只在这里构建，
/// 否则任何一处形状漂移都会让缓存键无法命中（缓存按完整端点 URL 作 key）。
/// </summary>
internal static class EmbyEndpoints
{
    /// <summary>列表/卡片请求刻意避开 MediaSources 与 MediaStreams；播放级元数据只在真正播放时获取。</summary>
    public const string ListFields = "PrimaryImageAspectRatio,Genres,RunTimeTicks,UserData,ChildCount,DateCreated,ProductionYear,CommunityRating";
    public const string HomeFields = ListFields + ",Overview";
    public const string EpisodeFields = "PrimaryImageAspectRatio,RunTimeTicks,UserData,ProductionYear,DateCreated,SeriesId,SeriesName,SeasonId,SeasonName,ParentIndexNumber,IndexNumber";

    public static string Escape(string value) => Uri.EscapeDataString(value);

    public static string PublicSystemInfo() => "System/Info/Public";

    public static string Authenticate() => "Users/AuthenticateByName";

    public static string User(string userId) => $"Users/{Escape(userId)}";

    public static string UserItem(string userId, string itemId) => $"{User(userId)}/Items/{Escape(itemId)}";

    public static string UserItems(string userId) => $"{User(userId)}/Items";

    public static string Views(string userId) => $"{User(userId)}/Views";

    public static string Seasons(string seriesId) => $"Shows/{Escape(seriesId)}/Seasons";

    public static string Episodes(string seriesId) => $"Shows/{Escape(seriesId)}/Episodes";

    public static string Similar(string userId, string itemId, int limit) => AddQuery(
        $"Items/{Escape(itemId)}/Similar", new Dictionary<string, string?>
        {
            ["UserId"] = userId,
            ["Limit"] = Math.Clamp(limit, 1, 30).ToString(),
            ["Fields"] = ListFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });

    public static string NextUp(string userId, int limit) => AddQuery("Shows/NextUp", new Dictionary<string, string?>
    {
        ["UserId"] = userId,
        ["Limit"] = Math.Clamp(limit, 1, 50).ToString(),
        ["Fields"] = EpisodeFields + ",Overview",
        ["EnableImages"] = "true",
        ["ImageTypeLimit"] = "1"
    });

    public static string Suggestions(string userId, int limit) => AddQuery(
        $"{UserItems(userId)}/Suggestions", new Dictionary<string, string?>
        {
            ["IncludeItemTypes"] = "Movie,Series",
            ["Limit"] = Math.Clamp(limit, 1, 40).ToString(),
            ["Fields"] = HomeFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });

    public static string TopRated(string userId, int limit) => AddQuery(
        UserItems(userId), new Dictionary<string, string?>
        {
            ["Recursive"] = "true",
            ["IncludeItemTypes"] = "Movie,Series",
            ["SortBy"] = "CommunityRating",
            ["SortOrder"] = "Descending",
            ["MinCommunityRating"] = "7",
            ["Limit"] = Math.Clamp(limit, 1, 50).ToString(),
            ["Fields"] = HomeFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });

    public static string Latest(string userId, string includeItemTypes, int limit) => AddQuery(
        $"{UserItems(userId)}/Latest", new Dictionary<string, string?>
        {
            ["IncludeItemTypes"] = includeItemTypes,
            ["Limit"] = limit.ToString(),
            ["Fields"] = ListFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1",
            ["GroupItems"] = "false"
        });

    public static string Resume(string userId) => AddQuery(
        $"{UserItems(userId)}/Resume", new Dictionary<string, string?>
        {
            ["Recursive"] = "true",
            ["MediaTypes"] = "Video",
            ["Limit"] = "30",
            ["Fields"] = ListFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });

    /// <summary>旧版服务器没有 /Items/Resume 时的 IsResumable 兼容查询。</summary>
    public static string ResumeFallback(string userId) => AddQuery(
        UserItems(userId), new Dictionary<string, string?>
        {
            ["Recursive"] = "true",
            ["Filters"] = "IsResumable",
            ["IncludeItemTypes"] = "Movie,Episode,Video",
            ["SortBy"] = "DatePlayed",
            ["SortOrder"] = "Descending",
            ["Limit"] = "30",
            ["Fields"] = ListFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });

    public static string Favorites(string userId) => AddQuery(
        UserItems(userId), new Dictionary<string, string?>
        {
            ["Recursive"] = "true",
            ["Filters"] = "IsFavorite",
            ["IncludeItemTypes"] = "Movie,Series,Season,Episode,Video,BoxSet",
            ["SortBy"] = "SortName",
            ["SortOrder"] = "Ascending",
            ["Limit"] = "300",
            ["Fields"] = ListFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });

    public static string Search(string userId, string term) => AddQuery(
        UserItems(userId), new Dictionary<string, string?>
        {
            ["SearchTerm"] = term.Trim(),
            ["Recursive"] = "true",
            ["IncludeItemTypes"] = "Movie,Series,Season,Episode,Video,BoxSet,Person",
            ["SortBy"] = "SortName",
            ["SortOrder"] = "Ascending",
            ["Limit"] = "150",
            ["Fields"] = ListFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });

    public static string PersonItems(string userId, string personId) => AddQuery(
        UserItems(userId), new Dictionary<string, string?>
        {
            ["PersonIds"] = personId,
            ["Recursive"] = "true",
            ["IncludeItemTypes"] = "Movie,Series,Episode,Video",
            ["SortBy"] = "SortName",
            ["SortOrder"] = "Ascending",
            ["Limit"] = "150",
            ["Fields"] = ListFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });

    public static string Genres(string userId) => AddQuery("Genres", new Dictionary<string, string?>
    {
        ["UserId"] = userId,
        ["Recursive"] = "true",
        ["IncludeItemTypes"] = "Movie,Series",
        ["SortBy"] = "SortName",
        ["SortOrder"] = "Ascending"
    });

    public static string ByGenre(string userId, string genreName, int limit) => AddQuery(
        UserItems(userId), new Dictionary<string, string?>
        {
            ["Genres"] = genreName,
            ["Recursive"] = "true",
            ["IncludeItemTypes"] = "Movie,Series",
            ["SortBy"] = "CommunityRating",
            ["SortOrder"] = "Descending",
            ["Limit"] = Math.Clamp(limit, 1, 50).ToString(),
            ["Fields"] = HomeFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });

    private static string AddQuery(string endpoint, IReadOnlyDictionary<string, string?> values)
    {
        var parts = values.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}");
        var query = string.Join("&", parts);
        if (string.IsNullOrWhiteSpace(query)) return endpoint;
        return endpoint + (endpoint.Contains('?') ? "&" : "?") + query;
    }
}
