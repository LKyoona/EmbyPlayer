import io

# ── 1. EmbyApiClient：Trickplay 清单 + 雪碧图下载 + 章节图下载 ──
p = 'Services/EmbyApiClient.Playback.cs'
s = io.open(p, encoding='utf-8').read()

needle = '''    public Uri BuildTranscodeUri(PlaybackPlan plan, long startTimeTicks) =>'''
assert needle in s
add = '''    /// <summary>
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

    public Uri BuildTranscodeUri(PlaybackPlan plan, long startTimeTicks) =>'''
s = s.replace(needle, add, 1)
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('api ok')

# ── 2. TrickplayManifest 模型 ──
p = 'Services/EmbyApiException.cs'
s = io.open(p, encoding='utf-8').read()
s += '''
/// <summary>Trickplay 雪碧图清单（Emby 4.8+）。Interval 为每格缩略图覆盖的毫秒数。</summary>
public sealed record TrickplayManifest(
    int Level,
    int IntervalMs,
    int TileWidth,
    int TileHeight,
    int Columns,
    int Rows,
    int ThumbnailCount);
'''
io.open(p, 'w', encoding='utf-8', newline='').write(s)
print('model ok')
