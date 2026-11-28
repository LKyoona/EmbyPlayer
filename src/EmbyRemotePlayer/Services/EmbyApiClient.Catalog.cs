using EmbyRemotePlayer.Models;

namespace EmbyRemotePlayer.Services;

/// <summary>
/// Emby REST 客户端 · 目录分部（partial）。
/// 媒体库视图、条目列表、剧集/季、搜索、人物、相似推荐与图片下载。
/// </summary>
public sealed partial class EmbyApiClient
{
    public async Task<List<EmbyItem>> GetViewsAsync(CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var result = await GetCachedJsonAsync<ItemsResult>(EmbyEndpoints.Views(UserId!), CachePolicy.Library, cancellationToken).ConfigureAwait(false);
        return result.Items;
    }

    public async Task<List<EmbyItem>> GetItemsAsync(string? parentId, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();

        // Hijack-proxy Emby servers (LongEmby family) expose every unscraped movie as BOTH a
        // real Movie item and a raw "Folder" shell whose Children endpoint answers 404. A flat
        // Recursive=false listing therefore floods the grid with unplayable shells, and clicking
        // one dies at PlaybackInfo (410 Gone) or browse (404). A recursive typed query returns
        // the real entities directly: Movie,Series keeps movie libraries flat and TV libraries
        // structured (Series rows drill into Seasons/Episodes afterwards).
        var endpoint = AddQuery(EmbyEndpoints.UserItems(UserId!), new Dictionary<string, string?>
        {
            ["ParentId"] = parentId,
            ["Recursive"] = "true",
            ["IncludeItemTypes"] = "Movie,Series,MusicVideo,Trailer",
            ["SortBy"] = "SortName",
            ["SortOrder"] = "Ascending",
            ["Fields"] = EmbyEndpoints.ListFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });
        var items = (await GetCachedJsonAsync<ItemsResult>(endpoint, CachePolicy.Browse, cancellationToken).ConfigureAwait(false)).Items;
        if (items.Count > 0 || parentId is null) return items;

        // Plain Folder children (scraped series libraries) may legitimately return zero typed
        // entries; fall back to the unfiltered listing so Season/Folder structures survive.
        var fallback = AddQuery(EmbyEndpoints.UserItems(UserId!), new Dictionary<string, string?>
        {
            ["ParentId"] = parentId,
            ["Recursive"] = "false",
            ["SortBy"] = "SortName",
            ["SortOrder"] = "Ascending",
            ["Fields"] = EmbyEndpoints.ListFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });
        return (await GetCachedJsonAsync<ItemsResult>(fallback, CachePolicy.Browse, cancellationToken).ConfigureAwait(false)).Items;
    }

    /// <summary>
    /// Direct-playable videos beneath any container, in server-recommended order. Used to
    /// resolve Folder shells to real movies on hijack proxies whose Children endpoints 404.
    /// </summary>
    public async Task<List<EmbyItem>> GetPlayableChildrenAsync(string parentId, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var endpoint = AddQuery(EmbyEndpoints.UserItems(UserId!), new Dictionary<string, string?>
        {
            ["ParentId"] = parentId,
            ["Recursive"] = "true",
            ["IncludeItemTypes"] = "Movie,Episode,Video,MusicVideo,Trailer",
            ["SortBy"] = "SortName",
            ["SortOrder"] = "Ascending",
            ["Limit"] = "10",
            ["Fields"] = EmbyEndpoints.ListFields + ",MediaSources",
            ["EnableImages"] = "false"
        });
        return (await GetCachedJsonAsync<ItemsResult>(endpoint, CachePolicy.Browse, cancellationToken).ConfigureAwait(false)).Items;
    }

    public async Task<List<EmbyItem>> GetSeasonsAsync(string seriesId, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var endpoint = AddQuery(EmbyEndpoints.Seasons(seriesId), new Dictionary<string, string?>
        {
            ["UserId"] = UserId,
            ["Fields"] = EmbyEndpoints.EpisodeFields,
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1"
        });

        try
        {
            return (await GetCachedJsonAsync<ItemsResult>(endpoint, CachePolicy.Episodes, cancellationToken).ConfigureAwait(false)).Items;
        }
        catch (EmbyApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            return (await GetItemsAsync(seriesId, cancellationToken).ConfigureAwait(false))
                .Where(item => string.Equals(item.Type, "Season", StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.IndexNumber ?? int.MaxValue)
                .ThenBy(item => item.Name)
                .ToList();
        }
    }

    public async Task<List<EmbyItem>> GetEpisodesAsync(string seriesId, string? seasonId = null, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();

        try
        {
            const int pageSize = 50;
            var all = new List<EmbyItem>();
            var startIndex = 0;
            var total = int.MaxValue;

            // Keep every Emby response bounded. Large/long-running series should not allocate a
            // single giant JSON document or stall the player drawer behind hundreds of episodes.
            while (startIndex < total)
            {
                var endpoint = AddQuery(EmbyEndpoints.Episodes(seriesId), new Dictionary<string, string?>
                {
                    ["UserId"] = UserId,
                    ["SeasonId"] = seasonId,
                    ["StartIndex"] = startIndex.ToString(),
                    ["Limit"] = pageSize.ToString(),
                    ["Fields"] = EmbyEndpoints.EpisodeFields,
                    ["EnableImages"] = "true",
                    ["ImageTypeLimit"] = "1"
                });

                var page = await GetCachedJsonAsync<ItemsResult>(endpoint, CachePolicy.Episodes, cancellationToken).ConfigureAwait(false);
                all.AddRange(page.Items);
                if (page.TotalRecordCount > 0) total = page.TotalRecordCount;
                if (page.Items.Count == 0 || page.Items.Count < pageSize) break;
                startIndex += page.Items.Count;
            }

            return all
                .GroupBy(item => item.Id, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(item => item.ParentIndexNumber ?? int.MaxValue)
                .ThenBy(item => item.IndexNumber ?? int.MaxValue)
                .ToList();
        }
        catch (EmbyApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            if (string.IsNullOrWhiteSpace(seasonId)) return [];
            return (await GetItemsAsync(seasonId, cancellationToken).ConfigureAwait(false))
                .Where(item => string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.IndexNumber ?? int.MaxValue)
                .ToList();
        }
    }

    public Task<EmbyItem> GetItemAsync(string itemId, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        return GetCachedJsonAsync<EmbyItem>(EmbyEndpoints.UserItem(UserId!, itemId), CachePolicy.Detail, cancellationToken);
    }

    public async Task<List<EmbyItem>> GetFavoriteItemsAsync(CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        return (await GetCachedJsonAsync<ItemsResult>(EmbyEndpoints.Favorites(UserId!), CachePolicy.Favorites, cancellationToken).ConfigureAwait(false)).Items;
    }

    public async Task<List<EmbyItem>> SearchAsync(string term, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        return (await GetCachedJsonAsync<ItemsResult>(EmbyEndpoints.Search(UserId!, term), CachePolicy.Search, cancellationToken).ConfigureAwait(false)).Items;
    }

    public async Task<List<EmbyItem>> GetPersonItemsAsync(string personId, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        return (await GetCachedJsonAsync<ItemsResult>(EmbyEndpoints.PersonItems(UserId!, personId), CachePolicy.Search, cancellationToken).ConfigureAwait(false)).Items;
    }

    public async Task<List<EmbyItem>> GetSimilarItemsAsync(string itemId, int limit = 12, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var endpoint = EmbyEndpoints.Similar(UserId!, itemId, limit);
        return (await GetCachedJsonAsync<ItemsResult>(endpoint, CachePolicy.Similar, cancellationToken).ConfigureAwait(false)).Items;
    }

    public async Task<List<EmbyItem>> GetGenresAsync(CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var endpoint = EmbyEndpoints.Genres(UserId!);
        return (await GetCachedJsonAsync<ItemsResult>(endpoint, CachePolicy.Library, cancellationToken).ConfigureAwait(false)).Items;
    }

    public async Task<List<EmbyItem>> GetItemsByGenreAsync(string genreName, int limit = 20, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var endpoint = EmbyEndpoints.ByGenre(UserId!, genreName, limit);
        return (await GetCachedJsonAsync<ItemsResult>(endpoint, CachePolicy.Browse, cancellationToken).ConfigureAwait(false)).Items;
    }

    public async Task<byte[]> DownloadImageAsync(string itemId, string imageType, string? tag, int maxWidth, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var baseEndpoint = $"Items/{EscapePath(itemId)}/Images/{EscapePath(imageType)}";
        var endpoints = new List<string>
        {
            AddQuery(baseEndpoint, new Dictionary<string, string?>
            {
                ["tag"] = tag,
                ["maxWidth"] = maxWidth.ToString(),
                ["quality"] = "82",
                ["api_key"] = AccessToken
            })
        };

        // Proxy/image-enhancer implementations occasionally throw 500 when a tag is
        // supplied, while the canonical untagged or indexed image route still works.
        if (!string.IsNullOrWhiteSpace(tag))
        {
            endpoints.Add(AddQuery(baseEndpoint, new Dictionary<string, string?>
            {
                ["maxWidth"] = maxWidth.ToString(),
                ["quality"] = "82",
                ["api_key"] = AccessToken
            }));
        }
        endpoints.Add(AddQuery($"{baseEndpoint}/0", new Dictionary<string, string?>
        {
            ["maxWidth"] = maxWidth.ToString(),
            ["quality"] = "82",
            ["api_key"] = AccessToken
        }));

        for (var index = 0; index < endpoints.Count; index++)
        {
            using var request = CreateRequest(HttpMethod.Get, endpoints[index], true);
            request.Headers.Accept.Clear();
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
            using var response = await SendAsync(request, false, cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
                return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);

            var canTryCompatibleRoute = index < endpoints.Count - 1
                                        && (response.StatusCode == HttpStatusCode.BadGateway
                                            || response.StatusCode == HttpStatusCode.ServiceUnavailable
                                            || response.StatusCode == HttpStatusCode.GatewayTimeout
                                            || (response.StatusCode == HttpStatusCode.InternalServerError && index == 0 && !string.IsNullOrWhiteSpace(tag)));
            if (canTryCompatibleRoute) continue;

            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        }

        throw new EmbyApiException("服务器没有返回可用的图片数据。");
    }

    public async Task<byte[]> DownloadUserImageAsync(string userId, string? tag, int maxWidth, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var baseEndpoint = $"Users/{EscapePath(userId)}/Images/Primary";
        var query = new Dictionary<string, string?>
        {
            ["maxWidth"] = maxWidth.ToString(),
            ["quality"] = "85",
            ["api_key"] = AccessToken
        };
        if (!string.IsNullOrWhiteSpace(tag))
        {
            query["tag"] = tag;
        }

        var endpoint = AddQuery(baseEndpoint, query);
        using var request = CreateRequest(HttpMethod.Get, endpoint, true);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
        using var response = await SendAsync(request, false, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }
}
