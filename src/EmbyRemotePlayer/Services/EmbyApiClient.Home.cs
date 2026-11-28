using EmbyRemotePlayer.Models;

namespace EmbyRemotePlayer.Services;

/// <summary>
/// Emby REST 客户端 · 首页分部（partial）。
/// 继续观看 / 最新 / NextUp / 推荐 / 高分 / 类型精选，以及与之共享端点键的
/// 预取、播放后失效与 WebSocket 推送失效逻辑。
/// </summary>
public sealed partial class EmbyApiClient
{
    public async Task<List<EmbyItem>> GetResumeItemsAsync(CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        try
        {
            return (await GetCachedJsonAsync<ItemsResult>(EmbyEndpoints.Resume(UserId!), CachePolicy.Resume, cancellationToken).ConfigureAwait(false)).Items;
        }
        catch (EmbyApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            return (await GetCachedJsonAsync<ItemsResult>(EmbyEndpoints.ResumeFallback(UserId!), CachePolicy.Resume, cancellationToken).ConfigureAwait(false)).Items;
        }
    }

    public async Task<List<EmbyItem>> GetLatestAsync(string includeItemTypes, string? parentId = null, int limit = 24, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var endpoint = AddQuery(EmbyEndpoints.Latest(UserId!, includeItemTypes, limit), new Dictionary<string, string?>
        {
            ["ParentId"] = parentId
        });
        return await GetCachedJsonAsync<List<EmbyItem>>(endpoint, CachePolicy.Latest, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Episodes the user should watch next (finished S01E03 → suggests S01E04).</summary>
    public async Task<List<EmbyItem>> GetNextUpAsync(int limit = DefaultHomeRowLimit, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        return (await GetCachedJsonAsync<ItemsResult>(EmbyEndpoints.NextUp(UserId!, limit), CachePolicy.NextUp, cancellationToken).ConfigureAwait(false)).Items;
    }

    public async Task<List<EmbyItem>> GetSuggestionsAsync(int limit = 16, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        return (await GetCachedJsonAsync<ItemsResult>(EmbyEndpoints.Suggestions(UserId!, limit), CachePolicy.Similar, cancellationToken).ConfigureAwait(false)).Items;
    }

    public async Task<List<EmbyItem>> GetTopRatedAsync(int limit = 20, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        return (await GetCachedJsonAsync<ItemsResult>(EmbyEndpoints.TopRated(UserId!, limit), CachePolicy.Browse, cancellationToken).ConfigureAwait(false)).Items;
    }

    public void PrefetchItem(string itemId)
    {
        if (_responseCache is null || string.IsNullOrWhiteSpace(itemId)) return;
        var endpoint = EmbyEndpoints.UserItem(UserId!, itemId);
        _responseCache.Warm(endpoint, CachePolicy.Detail.FreshFor, CachePolicy.Detail.ServeStaleFor,
            token => GetJsonCoreAsync<EmbyItem>(endpoint, true, token));
    }

    public void PrefetchChildren(string parentId)
    {
        if (_responseCache is null || string.IsNullOrWhiteSpace(parentId)) return;
        var endpoint = AddQuery(EmbyEndpoints.UserItems(UserId!), new Dictionary<string, string?>
        {
            ["ParentId"] = parentId,
            ["Recursive"] = "false",
            ["SortBy"] = "SortName",
            ["SortOrder"] = "Ascending",
            ["Fields"] = EmbyEndpoints.ListFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });
        _responseCache.Warm(endpoint, CachePolicy.Browse.FreshFor, CachePolicy.Browse.ServeStaleFor,
            token => GetJsonCoreAsync<ItemsResult>(endpoint, true, token));
    }

    public void PrefetchHome()
    {
        if (_responseCache is null || string.IsNullOrWhiteSpace(UserId)) return;
        _responseCache.Warm(EmbyEndpoints.Views(UserId!), CachePolicy.Library.FreshFor, CachePolicy.Library.ServeStaleFor,
            token => GetJsonCoreAsync<ItemsResult>(EmbyEndpoints.Views(UserId!), true, token));
        WarmEndpoint<ItemsResult>(EmbyEndpoints.Resume(UserId!), CachePolicy.Resume);
        foreach (var type in new[] { "Movie", "Episode" })
        {
            WarmEndpoint<List<EmbyItem>>(EmbyEndpoints.Latest(UserId!, type, 24), CachePolicy.Latest);
        }
        WarmEndpoint<ItemsResult>(EmbyEndpoints.NextUp(UserId!, DefaultHomeRowLimit), CachePolicy.NextUp);
        WarmEndpoint<ItemsResult>(EmbyEndpoints.Suggestions(UserId!, 16), CachePolicy.Similar);
        WarmEndpoint<ItemsResult>(EmbyEndpoints.TopRated(UserId!, 20), CachePolicy.Browse);
    }

    /// <summary>预取工厂必须与真实请求使用同一反序列化类型，否则缓存里存的是失败结果。</summary>
    private void WarmEndpoint<T>(string endpoint, CachePolicy policy) =>
        _responseCache!.Warm(endpoint, policy.FreshFor, policy.ServeStaleFor,
            token => GetJsonCoreAsync<T>(endpoint, true, token));

    public void InvalidatePlaybackDerivedMetadata(string itemId)
    {
        if (_responseCache is null || string.IsNullOrWhiteSpace(UserId)) return;

        if (!string.IsNullOrWhiteSpace(itemId))
            _responseCache.MarkStale(EmbyEndpoints.UserItem(UserId!, itemId));

        // Progress/UserData are the pieces that really change after a playback report.
        _responseCache.MarkStale(EmbyEndpoints.Resume(UserId!));
        _responseCache.MarkStale(EmbyEndpoints.NextUp(UserId!, DefaultHomeRowLimit));
        _responseCache.MarkStale(EmbyEndpoints.Suggestions(UserId!, 16));
        _responseCache.MarkStale(EmbyEndpoints.ResumeFallback(UserId!));
    }

    private void HandleServerEvent(EmbyServerEvent message)
    {
        var cache = _responseCache;
        if (_disposed || cache is null || string.IsNullOrWhiteSpace(UserId)) return;

        try
        {
            switch (message.MessageType)
            {
                case "LibraryChanged":
                    // Keep the old snapshot available. The next reader renders it immediately and
                    // revalidates in the background instead of showing a loading screen.
                    cache.MarkAllStale();
                    PrefetchHome();
                    break;

                case "UserDataChanged":
                    if (message.Data.ValueKind == JsonValueKind.Object &&
                        message.Data.TryGetProperty("UserId", out var changedUser) &&
                        changedUser.ValueKind == JsonValueKind.String &&
                        !string.Equals(changedUser.GetString(), UserId, StringComparison.OrdinalIgnoreCase))
                        return;

                    MarkResumeMetadataStale(cache);
                    MarkFavoriteMetadataStale(cache);
                    foreach (var itemId in ExtractChangedItemIds(message.Data))
                        cache.MarkStale(EmbyEndpoints.UserItem(UserId!, itemId));
                    break;

                case "UserUpdated":
                    cache.MarkStale(EmbyEndpoints.User(UserId!));
                    CurrentUser = null;
                    break;
            }
        }
        catch (Exception ex)
        {
            // Push invalidation must never be able to break playback or navigation.
            LogService.Warning($"Unable to process Emby websocket message {message.MessageType}.", ex);
        }
    }

    private void MarkResumeMetadataStale(ApiResponseCacheService cache)
    {
        cache.MarkStale(EmbyEndpoints.Resume(UserId!));
        cache.MarkStale(EmbyEndpoints.NextUp(UserId!, DefaultHomeRowLimit));
        cache.MarkStale(EmbyEndpoints.Suggestions(UserId!, 16));
        cache.MarkStale(EmbyEndpoints.ResumeFallback(UserId!));
    }

    private void MarkFavoriteMetadataStale(ApiResponseCacheService cache) =>
        cache.MarkStale(EmbyEndpoints.Favorites(UserId!));

    private static IEnumerable<string> ExtractChangedItemIds(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("UserDataList", out var list) ||
            list.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("ItemId", out var id)) continue;
            var value = id.GetString();
            if (!string.IsNullOrWhiteSpace(value)) yield return value;
        }
    }
}
