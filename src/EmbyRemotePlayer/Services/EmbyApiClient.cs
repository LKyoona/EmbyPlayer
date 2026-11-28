using System.IO.Compression;
using System.Text.RegularExpressions;
using EmbyRemotePlayer.Models;

namespace EmbyRemotePlayer.Services;

/// <summary>
/// Emby REST 客户端 · 核心分部（partial）。
/// 只承担 HTTP 管线、身份会话与生命周期；目录/首页/播放端点分别在
/// Catalog / Home / Playback 分部文件中，端点字符串统一来自 <see cref="EmbyEndpoints"/>。
/// </summary>
public sealed partial class EmbyApiClient : IDisposable
{
    public const string ClientName = "Emby Remote Player";
    public const string ClientVersion = "0.13.0.0";
    public const int DefaultHomeRowLimit = 24;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly int _maxStreamingBitrate;
    private ApiResponseCacheService? _responseCache;
    private EmbyEventSocketService? _eventSocket;
    private bool _disposed;

    public EmbyApiClient(string serverUrl, string deviceId, int maxStreamingBitrate = 40_000_000)
    {
        ServerBaseUri = NormalizeServerUri(serverUrl);
        DeviceId = string.IsNullOrWhiteSpace(deviceId) ? $"erp-{Guid.NewGuid():N}" : deviceId;
        _maxStreamingBitrate = Math.Clamp(maxStreamingBitrate, 1_000_000, 120_000_000);

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(12),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 16,
            EnableMultipleHttp2Connections = true
        };

        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(35),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd($"EmbyRemotePlayer/{ClientVersion}");
    }

    public Uri ServerBaseUri { get; }
    public string DeviceId { get; }
    public string? AccessToken { get; private set; }
    public string? UserId { get; private set; }
    public string? ServerId { get; private set; }
    public EmbyUser? CurrentUser { get; private set; }

    public event Action<string>? MetadataUpdated;

    public void SetSession(string accessToken, string userId, string? serverId)
    {
        AccessToken = accessToken;
        UserId = userId;
        ServerId = serverId;

        _eventSocket?.Dispose();
        _eventSocket = null;
        _responseCache?.Dispose();
        _responseCache = new ApiResponseCacheService($"{ServerBaseUri.AbsoluteUri}|{userId}");
        _responseCache.Updated += endpoint =>
        {
            try { MetadataUpdated?.Invoke(endpoint); } catch { }
        };

        // Emby recommends websocket notifications to reduce repeated HTTP polling. The socket is an
        // optimization only: if it cannot connect, the SWR freshness windows remain the fallback.
        _eventSocket = new EmbyEventSocketService(ServerBaseUri, accessToken, DeviceId);
        _eventSocket.MessageReceived += HandleServerEvent;
        _eventSocket.Start();
    }

    public Task<PublicSystemInfo> GetPublicSystemInfoAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync<PublicSystemInfo>(EmbyEndpoints.PublicSystemInfo(), false, cancellationToken);

    public async Task<AuthenticationResult> AuthenticateAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Post, EmbyEndpoints.Authenticate(), false);
        request.Content = JsonContent.Create(new { Username = username.Trim(), Pw = password }, options: JsonOptions);
        using var response = await SendAsync(request, false, cancellationToken).ConfigureAwait(false);
        var result = await ReadJsonResponseAsync<AuthenticationResult>(response, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(result.AccessToken) || string.IsNullOrWhiteSpace(result.User?.Id))
            throw new EmbyApiException("服务器没有返回有效的访问令牌或用户 ID。");

        SetSession(result.AccessToken, result.User.Id, result.ServerId ?? result.User.ServerId);
        CurrentUser = result.User;
        return result;
    }

    public async Task<EmbyUser> ValidateSessionAsync(CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var user = await GetCachedJsonAsync<EmbyUser>(EmbyEndpoints.User(UserId!), CachePolicy.User, cancellationToken).ConfigureAwait(false);
        CurrentUser = user;
        return user;
    }

    public Task<EmbyUser> GetCurrentUserAsync(CancellationToken cancellationToken = default) =>
        CurrentUser is not null ? Task.FromResult(CurrentUser) : ValidateSessionAsync(cancellationToken);

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(AccessToken)) return;
        try
        {
            using var request = CreateRequest(HttpMethod.Post, "Sessions/Logout", true);
            using var response = await SendAsync(request, false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogService.Warning("Server logout request failed.", ex);
        }
    }

    private Task<T> GetCachedJsonAsync<T>(string endpoint, CachePolicy policy, CancellationToken cancellationToken)
    {
        if (_responseCache is null)
            return GetJsonCoreAsync<T>(endpoint, true, cancellationToken);
        return _responseCache.GetAsync(endpoint, policy.FreshFor, policy.ServeStaleFor,
            token => GetJsonCoreAsync<T>(endpoint, true, token), cancellationToken);
    }

    private Task<T> GetJsonAsync<T>(string endpoint, bool includeToken, CancellationToken cancellationToken) =>
        GetJsonCoreAsync<T>(endpoint, includeToken, cancellationToken);

    private async Task<T> GetJsonCoreAsync<T>(string endpoint, bool includeToken, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, endpoint, includeToken);
        using var response = await SendAsync(request, true, cancellationToken).ConfigureAwait(false);
        return await ReadJsonResponseAsync<T>(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, bool retryable, CancellationToken cancellationToken)
    {
        using var snapshot = retryable ? await CloneRequestAsync(request, cancellationToken).ConfigureAwait(false) : null;
        var requestId = NetworkDebugService.NextRequestId();
        for (var attempt = 0; ; attempt++)
        {
            HttpRequestMessage current = attempt == 0
                ? request
                : await CloneRequestAsync(snapshot!, cancellationToken).ConfigureAwait(false);
            var disposeCurrent = attempt > 0;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            await NetworkDebugService.LogRequestAsync(current, requestId, attempt + 1, cancellationToken).ConfigureAwait(false);
            try
            {
                var response = await _httpClient.SendAsync(current, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                stopwatch.Stop();
                await NetworkDebugService.LogResponseAsync(response, requestId, attempt + 1, stopwatch.Elapsed, cancellationToken).ConfigureAwait(false);
                if (!retryable || attempt >= 2 || !IsTransient(response.StatusCode))
                    return response;
                response.Dispose();
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                stopwatch.Stop();
                NetworkDebugService.LogFailure(requestId, attempt + 1, stopwatch.Elapsed, ex);
                if (!retryable || attempt >= 2)
                    throw new EmbyApiException("连接服务器超时，请检查地址、网络或反向代理。", innerException: ex);
            }
            catch (HttpRequestException ex)
            {
                stopwatch.Stop();
                NetworkDebugService.LogFailure(requestId, attempt + 1, stopwatch.Elapsed, ex);
                if (!retryable || attempt >= 2)
                    throw new EmbyApiException("无法连接 Emby 服务器：" + ex.Message, innerException: ex);
            }
            finally
            {
                if (disposeCurrent) current.Dispose();
            }
            await Task.Delay(TimeSpan.FromMilliseconds(300 * Math.Pow(2, attempt)), cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsTransient(HttpStatusCode code) => code is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int)code >= 500;

    private static async Task<HttpRequestMessage> CloneRequestAsync(HttpRequestMessage source, CancellationToken cancellationToken)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri) { Version = source.Version, VersionPolicy = source.VersionPolicy };
        foreach (var header in source.Headers) clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (source.Content is not null)
        {
            var bytes = await source.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            clone.Content = new ByteArrayContent(bytes);
            foreach (var header in source.Content.Headers) clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return clone;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string endpoint, bool includeToken)
    {
        var request = new HttpRequestMessage(method, MakeUri(endpoint))
        {
            // HttpRequestMessage defaults to HTTP/1.1. Set this explicitly because most calls
            // use SendAsync(request), where HttpClient.DefaultRequestVersion is not enough to
            // guarantee HTTP/2 negotiation for a manually-created request.
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        var auth = $"MediaBrowser Client=\"{ClientName}\", Device=\"Windows\", DeviceId=\"{DeviceId}\", Version=\"{ClientVersion}\"";
        if (includeToken)
        {
            EnsureAuthenticated();
            auth += $", Token=\"{AccessToken}\"";
        }
        request.Headers.TryAddWithoutValidation("X-Emby-Authorization", auth);
        request.Headers.TryAddWithoutValidation("Authorization", auth);
        if (includeToken)
        {
            request.Headers.TryAddWithoutValidation("X-Emby-Token", AccessToken);
            request.Headers.TryAddWithoutValidation("X-MediaBrowser-Token", AccessToken);
        }
        return request;
    }

    private async Task<T> ReadJsonResponseAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
        return value ?? throw new EmbyApiException("服务器返回了空数据。");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var text = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "认证失败或登录已过期。",
            HttpStatusCode.Forbidden => "当前账号没有执行此操作的权限。",
            HttpStatusCode.NotFound => "服务器接口或媒体不存在。",
            HttpStatusCode.TooManyRequests => "请求过于频繁，请稍后重试。",
            _ => $"服务器请求失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}"
        };
        if (!string.IsNullOrWhiteSpace(body) && body.Length < 600) text += $"\n{body}";
        throw new EmbyApiException(text, response.StatusCode);
    }

    private Uri MakeUri(string endpoint)
    {
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var absolute)) return absolute;
        if (endpoint.StartsWith("/", StringComparison.Ordinal))
        {
            var origin = new Uri(ServerBaseUri.GetLeftPart(UriPartial.Authority) + "/");
            return new Uri(origin, endpoint.TrimStart('/'));
        }
        return new Uri(ServerBaseUri, endpoint);
    }

    private static Uri NormalizeServerUri(string raw)
    {
        var value = raw.Trim();
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("服务器地址无效，请填写 http:// 或 https:// 地址。", nameof(raw));
        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        if (!builder.Path.EndsWith('/')) builder.Path += "/";
        return builder.Uri;
    }

    private static string AddQuery(string endpoint, IReadOnlyDictionary<string, string?> values)
    {
        var parts = values.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}");
        var query = string.Join("&", parts);
        if (string.IsNullOrWhiteSpace(query)) return endpoint;
        return endpoint + (endpoint.Contains('?') ? "&" : "?") + query;
    }

    private static string SetQueryValue(string url, string key, string value)
    {
        var pattern = $@"(?<=[?&]){Regex.Escape(key)}=[^&]*";
        var replacement = $"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
        return Regex.IsMatch(url, pattern, RegexOptions.IgnoreCase)
            ? Regex.Replace(url, pattern, replacement, RegexOptions.IgnoreCase)
            : AddQuery(url, new Dictionary<string, string?> { [key] = value });
    }

    private static string EscapePath(string value) => EmbyEndpoints.Escape(value);

    private void EnsureAuthenticated()
    {
        if (string.IsNullOrWhiteSpace(AccessToken) || string.IsNullOrWhiteSpace(UserId))
            throw new InvalidOperationException("尚未登录 Emby 服务器。");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_eventSocket is not null) _eventSocket.MessageReceived -= HandleServerEvent;
        _eventSocket?.Dispose();
        _eventSocket = null;
        _responseCache?.Dispose();
        _responseCache = null;
        _httpClient.Dispose();
    }

    private sealed record CachePolicy(TimeSpan FreshFor, TimeSpan ServeStaleFor)
    {
        // WebSocket push is the primary freshness signal. These windows are deliberately generous so
        // normal page switching does not poll the server; they remain a fallback when push is unavailable.
        public static readonly CachePolicy User = new(TimeSpan.FromMinutes(10), TimeSpan.FromHours(4));
        public static readonly CachePolicy Resume = new(TimeSpan.FromMinutes(5), TimeSpan.FromHours(2));
        public static readonly CachePolicy Latest = new(TimeSpan.FromMinutes(15), TimeSpan.FromHours(8));
        public static readonly CachePolicy Library = new(TimeSpan.FromHours(1), TimeSpan.FromDays(2));
        public static readonly CachePolicy Browse = new(TimeSpan.FromMinutes(30), TimeSpan.FromHours(24));
        public static readonly CachePolicy Episodes = new(TimeSpan.FromMinutes(30), TimeSpan.FromHours(12));
        public static readonly CachePolicy Favorites = new(TimeSpan.FromMinutes(10), TimeSpan.FromHours(4));
        public static readonly CachePolicy Search = new(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30));
        public static readonly CachePolicy Detail = new(TimeSpan.FromMinutes(30), TimeSpan.FromDays(2));
        public static readonly CachePolicy Similar = new(TimeSpan.FromHours(2), TimeSpan.FromDays(2));
        public static readonly CachePolicy NextUp = new(TimeSpan.FromMinutes(5), TimeSpan.FromHours(2));
    }
}
