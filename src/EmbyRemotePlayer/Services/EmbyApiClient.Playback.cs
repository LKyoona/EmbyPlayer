using System.Text.RegularExpressions;
using EmbyRemotePlayer.Models;

namespace EmbyRemotePlayer.Services;

/// <summary>
/// Emby REST 客户端 · 播放分部（partial）。
/// PlaybackInfo 协商（POST → GET → 条目元数据三级降级）、直连/转码流地址构建、
/// 带外媒体探针与播放进度上报。
/// </summary>
public sealed partial class EmbyApiClient
{
    public async Task<PlaybackInfoResponse> GetPlaybackInfoAsync(string itemId, long startTimeTicks = 0, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        startTimeTicks = Math.Max(0, startTimeTicks);
        var endpoint = AddQuery($"Items/{EscapePath(itemId)}/PlaybackInfo", new Dictionary<string, string?>
        {
            ["UserId"] = UserId,
            ["StartTimeTicks"] = startTimeTicks.ToString(),
            ["IsPlayback"] = "true",
            ["AutoOpenLiveStream"] = "true"
        });

        using var request = CreateRequest(HttpMethod.Post, endpoint, true);
        request.Content = JsonContent.Create(new
        {
            UserId,
            DeviceProfile = CreateDeviceProfile(),
            MaxStreamingBitrate = _maxStreamingBitrate
        }, options: JsonOptions);

        try
        {
            using var response = await SendAsync(request, false, cancellationToken).ConfigureAwait(false);
            return await ReadJsonResponseAsync<PlaybackInfoResponse>(response, cancellationToken).ConfigureAwait(false);
        }
        catch (EmbyApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest
                                                or HttpStatusCode.NotFound
                                                or HttpStatusCode.MethodNotAllowed
                                                or HttpStatusCode.Gone)
        {
            // A number of Emby-compatible reverse proxies only hijack the legacy GET
            // PlaybackInfo request. Their POST endpoint deliberately answers 410 Gone
            // ("hijack playback required"), so retry the same negotiation as GET.
            try
            {
                return await GetJsonAsync<PlaybackInfoResponse>(endpoint, true, cancellationToken).ConfigureAwait(false);
            }
            catch (EmbyApiException fallbackError) when (fallbackError.StatusCode is HttpStatusCode.BadRequest
                                                               or HttpStatusCode.NotFound
                                                               or HttpStatusCode.MethodNotAllowed
                                                               or HttpStatusCode.Gone)
            {
                // Some proxies reject both PlaybackInfo shapes even though the hydrated
                // item already contains fully usable MediaSources. Preserve direct play
                // instead of failing before LibVLC receives a URL.
                var item = await GetItemAsync(itemId, cancellationToken).ConfigureAwait(false);
                if (item.MediaSources is not { Count: > 0 }) throw;

                LogService.Warning($"PlaybackInfo negotiation was rejected for {itemId}; using media sources from item metadata.", fallbackError);
                return new PlaybackInfoResponse
                {
                    MediaSources = item.MediaSources,
                    PlaySessionId = Guid.NewGuid().ToString("N")
                };
            }
        }
    }

    public async Task<PlaybackPlan> CreatePlaybackPlanAsync(EmbyItem listItem, string? mediaSourceId = null, CancellationToken cancellationToken = default)
    {
        var item = listItem.MediaSources is { Count: > 0 } ? listItem : await GetItemAsync(listItem.Id, cancellationToken).ConfigureAwait(false);
        var resumePositionTicks = Math.Max(0, item.UserData?.PlaybackPositionTicks ?? 0);
        var playbackInfo = await GetPlaybackInfoAsync(item.Id, resumePositionTicks, cancellationToken).ConfigureAwait(false);
        return CreatePlaybackPlan(item, playbackInfo, mediaSourceId);
    }

    /// <summary>
    /// Builds a plan from an already negotiated PlaybackInfo response. This is intentionally
    /// separate from the network call so the detail page can pre-negotiate playback while the
    /// user is reading metadata and make the Play click effectively instant.
    /// </summary>
    public PlaybackPlan CreatePlaybackPlan(EmbyItem item, PlaybackInfoResponse playbackInfo, string? mediaSourceId = null)
    {
        var resumePositionTicks = Math.Max(0, item.UserData?.PlaybackPositionTicks ?? 0);
        var sources = playbackInfo.MediaSources.Count > 0 ? playbackInfo.MediaSources : item.MediaSources ?? [];
        var source = sources.FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.Ordinal))
                     ?? sources.FirstOrDefault()
                     ?? throw new EmbyApiException("该项目没有可播放的媒体源。");
        var playSessionId = string.IsNullOrWhiteSpace(playbackInfo.PlaySessionId) ? Guid.NewGuid().ToString("N") : playbackInfo.PlaySessionId!;
        var directUri = BuildDirectUri(item, source, playSessionId);
        var transcodeUri = BuildTranscodeUri(item, source, playSessionId, resumePositionTicks);
        var transcodingSupported = source.SupportsTranscoding || !string.IsNullOrWhiteSpace(source.TranscodingUrl) || transcodeUri is not null;

        return new PlaybackPlan(
            item,
            source,
            playSessionId,
            directUri,
            transcodeUri,
            resumePositionTicks,
            source.SupportsDirectPlay || source.SupportsDirectStream || !string.IsNullOrWhiteSpace(source.DirectStreamUrl),
            transcodingSupported,
            sources.ToList());
    }

    /// <summary>
    /// Trickplay 预览清单（Emby 4.8+）。服务器未生成或接口不可用时返回 null，
    /// 播放器自动降级为章节插图 / 纯时间气泡，绝不影响主播放链路。
    /// </summary>
    public async Task<TrickplayManifest?> GetTrickplayManifestAsync(string itemId, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        try
        {
            var json = await GetJsonAsync<JsonElement>($"Videos/{EscapePath(itemId)}/Trickplay", true, cancellationToken).ConfigureAwait(false);
            if (json.ValueKind != JsonValueKind.Object) return null;

            TrickplayManifest? best = null;
            foreach (var level in json.EnumerateObject())
            {
                var o = level.Value;
                if (o.ValueKind != JsonValueKind.Object) continue;

                int interval = o.TryGetProperty("Interval", out var iv) && iv.TryGetInt32(out var i) ? i : 0;
                int tileW = o.TryGetProperty("Width", out var tw) && tw.TryGetInt32(out var twv) ? twv : 0;
                int tileH = o.TryGetProperty("Height", out var th) && th.TryGetInt32(out var thv) ? thv : 0;
                int count = o.TryGetProperty("ThumbnailCount", out var tc) && tc.TryGetInt32(out var cv) ? cv : 0;
                int cols = o.TryGetProperty("TileWidth", out var cw) && cw.TryGetInt32(out var cwv) ? cwv : 0;
                int rows = o.TryGetProperty("TileHeight", out var rh) && rh.TryGetInt32(out var rhv) ? rhv : 0;
                if (!int.TryParse(level.Name, out var levelId)) continue;
                if (interval <= 0 || tileW <= 0 || tileH <= 0 || count <= 0 || cols <= 0 || rows <= 0) continue;

                // 多档分辨率时取最小的那档：预览缩略图 160px 足够，解码内存也最小
                if (best is null || tileW < best.TileWidth)
                    best = new TrickplayManifest(levelId, interval, tileW, tileH, cols, rows, count);
            }
            return best;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            LogService.Info($"Trickplay manifest unavailable for {itemId} (fallback previews remain active). {ex.Message}");
            return null;
        }
    }

    /// <summary>下载 Trickplay 雪碧图（单一 tiles.jpg，含全部瓦片）。</summary>
    public async Task<byte[]> DownloadTrickplayTilesAsync(string itemId, int level, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var endpoint = AddQuery($"Videos/{EscapePath(itemId)}/Trickplay/{level}/tiles.jpg", new Dictionary<string, string?>
        {
            ["api_key"] = AccessToken
        });
        using var request = CreateRequest(HttpMethod.Get, endpoint, true);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
        using var response = await SendAsync(request, false, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>章节插图（Trickplay 不可用时的预览降级源）。</summary>
    public async Task<byte[]> DownloadChapterImageAsync(string itemId, int chapterIndex, int maxWidth, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var endpoint = AddQuery($"Items/{EscapePath(itemId)}/Images/Chapter/{chapterIndex}", new Dictionary<string, string?>
        {
            ["maxWidth"] = maxWidth.ToString(),
            ["quality"] = "80",
            ["api_key"] = AccessToken
        });
        using var request = CreateRequest(HttpMethod.Get, endpoint, true);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
        using var response = await SendAsync(request, false, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new EmbyApiException($"章节插图不可用（HTTP {(int)response.StatusCode}）。", response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    public Uri BuildTranscodeUri(PlaybackPlan plan, long startTimeTicks) =>
        BuildTranscodeUri(plan.Item, plan.MediaSource, plan.PlaySessionId, startTimeTicks)
        ?? throw new EmbyApiException("服务器没有提供可用的转码地址。");

    public Uri ResolveMediaUri(string url, bool addApiKeyIfMissing = true)
    {
        EnsureAuthenticated();
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("媒体地址不能为空。", nameof(url));

        var resolved = url.Trim();
        if (addApiKeyIfMissing && !resolved.Contains("api_key=", StringComparison.OrdinalIgnoreCase))
        {
            var isAbsolute = Uri.TryCreate(resolved, UriKind.Absolute, out var absolute);
            if (!isAbsolute || string.Equals(absolute!.Host, ServerBaseUri.Host, StringComparison.OrdinalIgnoreCase))
                resolved = AddQuery(resolved, new Dictionary<string, string?> { ["api_key"] = AccessToken });
        }
        return MakeUri(resolved);
    }

    /// <summary>
    /// Reads only a small, bounded portion of a media endpoint. Keeping this check outside
    /// LibVLC lets the UI distinguish a rejected/empty server stream from a local decoder error.
    /// </summary>
    public async Task<MediaProbeResult> ProbeMediaUriAsync(
        Uri uri,
        IReadOnlyDictionary<string, string>? requiredHeaders = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(9));

        try
        {
            return await ProbeMediaUriCoreAsync(uri, requiredHeaders, 0, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new MediaProbeResult(false, null, "媒体服务器响应超时", "连接或上游片源在 9 秒内没有返回媒体数据。", true);
        }
        catch (HttpRequestException ex)
        {
            return new MediaProbeResult(false, null, "无法连接媒体地址", ex.Message, true);
        }
        catch (Exception ex)
        {
            return new MediaProbeResult(false, null, "媒体地址检查失败", ex.Message, false);
        }
    }

    private async Task<MediaProbeResult> ProbeMediaUriCoreAsync(
        Uri uri,
        IReadOnlyDictionary<string, string>? requiredHeaders,
        int playlistDepth,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(0, 131071);
        if (string.Equals(uri.Host, ServerBaseUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            var auth = $"MediaBrowser Client=\"{ClientName}\", Device=\"Windows\", DeviceId=\"{DeviceId}\", Version=\"{ClientVersion}\", Token=\"{AccessToken}\"";
            request.Headers.TryAddWithoutValidation("X-Emby-Authorization", auth);
            request.Headers.TryAddWithoutValidation("Authorization", auth);
            request.Headers.TryAddWithoutValidation("X-Emby-Token", AccessToken);
            request.Headers.TryAddWithoutValidation("X-MediaBrowser-Token", AccessToken);
        }
        ApplyRequiredProbeHeaders(request, requiredHeaders);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var statusCode = (int)response.StatusCode;
        var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var bytes = await ReadAtMostAsync(response.Content, 131072, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var detail = TryReadText(bytes, contentType);
            if (string.IsNullOrWhiteSpace(detail)) detail = response.ReasonPhrase ?? "服务器拒绝了媒体请求。";
            return new MediaProbeResult(false, statusCode, $"服务器返回 HTTP {statusCode}", detail, true);
        }

        var looksLikePlaylist = uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                                || contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);
        if (looksLikePlaylist)
        {
            var playlist = Encoding.UTF8.GetString(bytes);
            if (!playlist.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            {
                return new MediaProbeResult(false, statusCode, "服务器返回的不是有效 HLS 清单",
                    CompactResponseText(playlist), true);
            }

            var child = playlist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .FirstOrDefault(line => !line.StartsWith('#') && !string.IsNullOrWhiteSpace(line));
            if (string.IsNullOrWhiteSpace(child))
            {
                return new MediaProbeResult(false, statusCode, "HLS 清单没有媒体分片",
                    "Emby 已返回播放清单，但清单中没有可读取的视频轨或分片。", true);
            }

            if (playlistDepth >= 3)
                return new MediaProbeResult(false, statusCode, "HLS 清单层级异常", "播放清单连续嵌套且没有找到媒体分片。", true);

            var childUri = new Uri(uri, child);
            var childResult = await ProbeMediaUriCoreAsync(childUri, requiredHeaders, playlistDepth + 1, cancellationToken).ConfigureAwait(false);
            return childResult.Success
                ? childResult with { Summary = "服务器已返回 HLS 媒体分片" }
                : childResult;
        }

        if (bytes.Length == 0)
            return new MediaProbeResult(false, statusCode, "媒体响应为空", "服务器返回成功状态，但没有返回任何媒体字节。", true);

        if (contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("html", StringComparison.OrdinalIgnoreCase))
        {
            return new MediaProbeResult(false, statusCode, "媒体地址返回了文本错误页",
                CompactResponseText(Encoding.UTF8.GetString(bytes)), true);
        }

        return new MediaProbeResult(true, statusCode, $"服务器媒体数据正常（HTTP {statusCode}）",
            $"已读取 {bytes.Length / 1024d:0.#} KB 媒体数据。", false);
    }

    private static void ApplyRequiredProbeHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null) return;
        foreach (var pair in headers)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)) continue;
            request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        }
    }

    private static async Task<byte[]> ReadAtMostAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream(Math.Min(limit, 32768));
        var block = new byte[16384];
        while (buffer.Length < limit)
        {
            var wanted = (int)Math.Min(block.Length, limit - buffer.Length);
            var read = await stream.ReadAsync(block.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            buffer.Write(block, 0, read);
        }
        return buffer.ToArray();
    }

    private static string TryReadText(byte[] bytes, string contentType)
    {
        if (bytes.Length == 0) return string.Empty;
        if (!contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            && !contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            && !contentType.Contains("html", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        return CompactResponseText(Encoding.UTF8.GetString(bytes));
    }

    private static string CompactResponseText(string value)
    {
        var compact = Regex.Replace(value, @"\s+", " ").Trim();
        if (compact.Length > 260) compact = compact[..260] + "…";
        return compact;
    }

    public Task ReportPlaybackStartedAsync(PlaybackReport report, CancellationToken cancellationToken = default) =>
        PostPlaybackReportAsync("Sessions/Playing", report, cancellationToken);

    public Task ReportPlaybackProgressAsync(PlaybackReport report, CancellationToken cancellationToken = default) =>
        PostPlaybackReportAsync("Sessions/Playing/Progress", report, cancellationToken);

    public Task ReportPlaybackStoppedAsync(PlaybackReport report, CancellationToken cancellationToken = default) =>
        PostPlaybackReportAsync("Sessions/Playing/Stopped", report, cancellationToken);

    public async Task StopActiveEncodingsAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(AccessToken)) return;
        using var request = CreateRequest(HttpMethod.Delete, "Videos/ActiveEncodings", true);
        using var response = await SendAsync(request, false, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NotFound)
            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task PostPlaybackReportAsync(string endpoint, PlaybackReport report, CancellationToken cancellationToken)
    {
        EnsureAuthenticated();
        var payload = new
        {
            report.ItemId,
            report.MediaSourceId,
            report.PlaySessionId,
            report.PositionTicks,
            IsPaused = report.IsPaused,
            IsMuted = report.IsMuted,
            report.VolumeLevel,
            PlayMethod = report.Method.ToString(),
            EventName = report.EventName,
            AudioStreamIndex = report.AudioStreamIndex,
            SubtitleStreamIndex = report.SubtitleStreamIndex,
            CanSeek = true,
            QueueableMediaTypes = new[] { "Video" }
        };
        using var request = CreateRequest(HttpMethod.Post, endpoint, true);
        request.Content = JsonContent.Create(payload, options: JsonOptions);
        using var response = await SendAsync(request, false, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private Uri BuildDirectUri(EmbyItem item, MediaSourceInfo source, string playSessionId)
    {
        EnsureAuthenticated();
        if (!string.IsNullOrWhiteSpace(source.DirectStreamUrl))
        {
            var direct = source.DirectStreamUrl!;
            var isAbsolute = Uri.TryCreate(direct, UriKind.Absolute, out _);
            if (!direct.Contains("api_key=", StringComparison.OrdinalIgnoreCase)
                && (source.AddApiKeyToDirectStreamUrl || !isAbsolute))
            {
                direct = AddQuery(direct, new Dictionary<string, string?> { ["api_key"] = AccessToken });
            }
            return MakeUri(direct);
        }

        var extension = string.IsNullOrWhiteSpace(source.Container) ? "mkv" : source.Container!.Split(',')[0];
        var endpoint = AddQuery($"Videos/{EscapePath(item.Id)}/stream.{EscapePath(extension)}", new Dictionary<string, string?>
        {
            ["Static"] = "true",
            ["MediaSourceId"] = source.Id ?? item.Id,
            ["DeviceId"] = DeviceId,
            ["PlaySessionId"] = playSessionId,
            ["api_key"] = AccessToken
        });
        return MakeUri(endpoint);
    }

    private Uri? BuildTranscodeUri(EmbyItem item, MediaSourceInfo source, string playSessionId, long startTimeTicks)
    {
        EnsureAuthenticated();
        if (!string.IsNullOrWhiteSpace(source.TranscodingUrl))
        {
            var url = source.TranscodingUrl!;
            if (startTimeTicks > 0) url = SetQueryValue(url, "StartTimeTicks", startTimeTicks.ToString());
            if (!url.Contains("api_key=", StringComparison.OrdinalIgnoreCase))
                url = AddQuery(url, new Dictionary<string, string?> { ["api_key"] = AccessToken });
            return MakeUri(url);
        }

        // Generic HLS fallback. A realtime server transcode must actually keep up with playback:
        // asking for 40 Mbps 4K H.264 was beyond most CPUs and produced segments slower than
        // playback consumed them, i.e. permanent buffering. Cap the fallback at a value the
        // server can encode in real time; the user's MaxStreamingBitrate still governs when
        // the server itself negotiated the transcode URL.
        var transcodeBitrate = Math.Min(_maxStreamingBitrate, 20_000_000);
        var endpoint = AddQuery($"Videos/{EscapePath(item.Id)}/master.m3u8", new Dictionary<string, string?>
        {
            ["MediaSourceId"] = source.Id ?? item.Id,
            ["DeviceId"] = DeviceId,
            ["PlaySessionId"] = playSessionId,
            ["Container"] = "ts",
            ["VideoCodec"] = "h264",
            ["AudioCodec"] = "aac",
            ["VideoBitRate"] = transcodeBitrate.ToString(),
            ["AudioBitRate"] = "320000",
            ["MaxAudioChannels"] = "8",
            ["MaxWidth"] = "3840",
            ["MaxHeight"] = "2160",
            ["EnableAutoStreamCopy"] = "true",
            ["AllowVideoStreamCopy"] = "true",
            ["AllowAudioStreamCopy"] = "true",
            ["StartTimeTicks"] = startTimeTicks > 0 ? startTimeTicks.ToString() : null,
            ["api_key"] = AccessToken
        });
        return MakeUri(endpoint);
    }

    private DeviceProfile CreateDeviceProfile() => new()
    {
        // MaxStaticBitrate is the server's DirectStream/DirectPlay gate. Reporting a hardcoded
        // 120 Mbps told the server any 4K remux was safe to send as-is, which starved slower
        // links into endless buffering. Tie it to the user's negotiated ceiling instead.
        MaxStreamingBitrate = _maxStreamingBitrate,
        MaxStaticBitrate = _maxStreamingBitrate,
        DirectPlayProfiles =
        [
            new() { Container = "mkv,mp4,m4v,mov,webm,avi,ts,m2ts,mpg,mpeg,wmv,flv,ogm,ogg", Type = "Video" },
            new() { Container = "mp3,aac,m4a,flac,ogg,oga,wav,wma,opus", Type = "Audio" }
        ],
        TranscodingProfiles =
        [
            new() { Container = "ts", Type = "Video", VideoCodec = "h264", AudioCodec = "aac,mp3,ac3,eac3", Protocol = "hls", MaxAudioChannels = 8 }
        ],
        SubtitleProfiles =
        [
            new() { Format = "srt", Method = "External" },
            new() { Format = "ass", Method = "External" },
            new() { Format = "ssa", Method = "External" },
            new() { Format = "vtt", Method = "External" },
            new() { Format = "sub", Method = "Embed" },
            new() { Format = "pgs", Method = "Embed" },
            new() { Format = "dvdsub", Method = "Embed" }
        ]
    };
}
