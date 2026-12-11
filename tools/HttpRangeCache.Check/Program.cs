using System.Net.Http.Headers;
using EmbyRemotePlayer.Services;

static void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine($"PASS {label}");
}

static async Task<bool> RejectsAsync(HttpRangeCache cache)
{
    try { await cache.OpenAsync(default); return false; }
    catch (IOException) { return cache.Length == 0 && cache.NetworkBytes == 0; }
}

var uri = new Uri("https://fixture.invalid/media");
using var handler = new RangeFixture();
using var http = new HttpClient(handler);
var cache = new HttpRangeCache(http, uri, null, 4, 2);
await cache.OpenAsync(default);
Check(cache.Length == 13 && handler.Requests.SequenceEqual([(0L, 3L)]), "cold open requests first block only");
Check((await cache.ReadAsync(0, 4, default)).SequenceEqual(new byte[] { 0, 1, 2, 3 }), "initial bytes");
Check((await cache.ReadAsync(4, 4, default)).SequenceEqual(new byte[] { 4, 5, 6, 7 }), "read next block");
Check((await cache.ReadAsync(1, 2, default)).SequenceEqual(new byte[] { 1, 2 }) && handler.Requests.Count == 2,
    "backward seek hits cache without a request");
Check((await cache.ReadAsync(8, 4, default)).SequenceEqual(new byte[] { 8, 9, 10, 11 }) && handler.Requests.Count == 3,
    "cold seek fetches exactly one missing block");
Check(cache.CachedRanges.SequenceEqual([(0L, 4L), (8L, 12L)]), "cache map shows holes and removes evicted ranges");
await cache.ReadAsync(0, 4, default);
Check(handler.Requests.Count == 3, "LRU protects recently revisited block");
await cache.ReadAsync(4, 4, default);
Check(handler.Requests.Count == 4 && cache.NetworkBytes == 16, "LRU evicts oldest; network bytes exclude hits");
Check(cache.CachedRanges.SequenceEqual([(0L, 8L)]), "cache map merges adjacent blocks");
Check((await cache.ReadAsync(12, 4, default)).SequenceEqual(new byte[] { 12 }) && handler.Requests[^1] == (12L, 12L), "EOF range clamped");
Check((await cache.ReadAsync(13, 1, default)).Count == 0 && handler.Requests.Count == 5, "no request past EOF");
Check(handler.ConditionalRequests == 4, "subsequent requests carry If-Range");
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
try { await cache.ReadAsync(0, 1, cancelled.Token); throw new Exception("expected cancellation"); }
catch (OperationCanceledException) { Check(handler.Requests.Count == 5, "cancelled read does not touch transport"); }
handler.Mode = "full";
Check(await RejectsAsync(new HttpRangeCache(http, uri, null, 4, 2)), "HTTP 200 bypasses range cache");
handler.Mode = "invalid";
Check(await RejectsAsync(new HttpRangeCache(http, uri, null, 4, 2)), "invalid Content-Range bypasses cache");
handler.Mode = "short";
Check(await RejectsAsync(new HttpRangeCache(http, uri, null, 4, 2)), "truncated body never enters cache");

sealed class RangeFixture : HttpMessageHandler
{
    public List<(long, long)> Requests { get; } = new();
    public int ConditionalRequests { get; private set; }
    public string? Mode { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var range = request.Headers.Range!.Ranges.Single();
        var start = range.From!.Value;
        var end = Math.Min(range.To!.Value, 12);
        Requests.Add((start, end));
        if (request.Headers.IfRange?.EntityTag?.Tag == "\"fixture\"") ConditionalRequests++;
        var data = Enumerable.Range((int)start, (int)(end - start + (Mode == "short" ? 0 : 1))).Select(x => (byte)x).ToArray();
        var response = new HttpResponseMessage(Mode == "full" ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(data)
        };
        response.Headers.ETag = new EntityTagHeaderValue("\"fixture\"");
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, Mode == "invalid" ? end + 1 : end, 13);
        return Task.FromResult(response);
    }
}
