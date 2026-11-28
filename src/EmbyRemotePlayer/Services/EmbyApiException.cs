namespace EmbyRemotePlayer.Services;

/// <summary>带 HTTP 状态码的 Emby API 业务异常；UI 层用它区分登录过期 / 权限 / 不存在。</summary>
public sealed class EmbyApiException : Exception
{
    public EmbyApiException(string message, HttpStatusCode? statusCode = null, Exception? innerException = null) : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode? StatusCode { get; }
}

/// <summary>媒体流带外探针结果，用于区分“服务端/CDN 断流”与“本地解码器故障”。</summary>
public sealed record MediaProbeResult(
    bool Success,
    int? StatusCode,
    string Summary,
    string Detail,
    bool ServerOrUpstreamFailure);

/// <summary>Trickplay 雪碧图清单（Emby 4.8+）。Interval 为每格缩略图覆盖的毫秒数。</summary>
public sealed record TrickplayManifest(
    int Level,
    int IntervalMs,
    int TileWidth,
    int TileHeight,
    int Columns,
    int Rows,
    int ThumbnailCount);
