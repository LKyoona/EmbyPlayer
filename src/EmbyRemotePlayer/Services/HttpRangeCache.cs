using System.Net.Http.Headers;

namespace EmbyRemotePlayer.Services;

/// <summary>One media resource, one reader, bounded in-memory LRU. No bytes are written to disk.</summary>
internal sealed class HttpRangeCache(HttpClient client, Uri uri, IReadOnlyDictionary<string, string>? headers,
    int blockSize = 1024 * 1024, int capacity = 96)
{
    private readonly Dictionary<long, (byte[] Data, LinkedListNode<long> Node)> _blocks = new();
    private readonly LinkedList<long> _lru = new();
    private EntityTagHeaderValue? _validator;
    private long _lastReadBlock = -1;
    private long _networkBytes;
    private long _cacheHits;
    private (long Start, long End)[] _cachedRanges = [];
    public (long Start, long End)[] CachedRanges => Volatile.Read(ref _cachedRanges);
    public long Length { get; private set; }
    public long NetworkBytes => Interlocked.Read(ref _networkBytes);
    public long CacheHits => Interlocked.Read(ref _cacheHits);

    public async Task OpenAsync(CancellationToken token)
    {
        if (Length == 0) await FetchAsync(0, token).ConfigureAwait(false);
    }

    public async Task<ArraySegment<byte>> ReadAsync(long position, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (position >= Length || count == 0) return default;
        var start = position / blockSize * blockSize;
        byte[] data;
        if (_blocks.TryGetValue(start, out var cached))
        {
            if (start != _lastReadBlock) Interlocked.Increment(ref _cacheHits);
            _lru.Remove(cached.Node);
            _lru.AddLast(cached.Node);
            data = cached.Data;
        }
        else data = await FetchAsync(start, token).ConfigureAwait(false);
        _lastReadBlock = start;
        var offset = (int)(position - start);
        return new ArraySegment<byte>(data, offset, Math.Min(count, data.Length - offset));
    }

    private async Task<byte[]> FetchAsync(long start, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (headers is not null)
            foreach (var (name, value) in headers)
                if (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Referer", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    request.Headers.TryAddWithoutValidation(name, value.Replace("\r", "").Replace("\n", ""));
        if (!request.Headers.Contains("User-Agent")) request.Headers.UserAgent.ParseAdd("VLC/3.0 LibVLC/3.0");
        var requestedEnd = start + blockSize - 1;
        if (Length > 0) requestedEnd = Math.Min(requestedEnd, Length - 1);
        request.Headers.Range = new RangeHeaderValue(start, requestedEnd);
        if (_validator is not null) request.Headers.IfRange = new RangeConditionHeaderValue(_validator);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes"
            || range.Length is not long total || total <= start || range.From != start
            || range.To != Math.Min(requestedEnd, total - 1) || (Length != 0 && Length != total)
            || response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase))
            || response.Content.Headers.ContentType?.MediaType is string type
                && (type.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) || type.StartsWith("text/", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Unsupported media range response.");
        if (_validator is not null && response.Headers.ETag is { } tag && !_validator.Equals(tag))
            throw new IOException("The media resource changed during playback.");

        var bytes = new byte[(int)(range.To!.Value - start + 1)];
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(bytes, deadline.Token).ConfigureAwait(false);
        Interlocked.Add(ref _networkBytes, bytes.Length);
        _validator ??= response.Headers.ETag is { IsWeak: false } strong ? strong : null;
        Length = total;
        if (_blocks.Count >= capacity && _lru.First is { } oldest)
        {
            _blocks.Remove(oldest.Value);
            _lru.RemoveFirst();
        }
        _blocks.Add(start, (bytes, _lru.AddLast(start)));
        var ranges = new List<(long Start, long End)>();
        foreach (var (offset, block) in _blocks.OrderBy(entry => entry.Key))
        {
            var end = offset + block.Data.Length;
            if (ranges.Count > 0 && ranges[^1].End == offset)
                ranges[^1] = (ranges[^1].Start, end);
            else ranges.Add((offset, end));
        }
        Volatile.Write(ref _cachedRanges, ranges.ToArray());
        return bytes;
    }
}
