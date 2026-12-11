using System.Runtime.InteropServices;
using LibVLCSharp.Shared;

namespace EmbyRemotePlayer.Services;

internal sealed class CachedMediaInput : MediaInput
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
    private readonly HttpRangeCache _cache;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private long _position;
    private volatile bool _readFailed;
    public bool ReadFailed => _readFailed;
    public long NetworkBytes => _cache.NetworkBytes;
    public long Length => _cache.Length;
    public (long Start, long End)[] CachedRanges => _cache.CachedRanges;
    public long CacheHits => _cache.CacheHits;

    public CachedMediaInput(Uri uri, IReadOnlyDictionary<string, string>? headers)
    {
        CanSeek = true;
        _cache = new HttpRangeCache(Client, uri, headers);
    }
    public override bool Open(out ulong size)
    {
        lock (_gate)
        {
            size = 0;
            try
            {
                _cache.OpenAsync(_lifetime.Token).GetAwaiter().GetResult();
                _position = 0;
                size = (ulong)_cache.Length;
                return true;
            }
            catch (Exception) { _readFailed = !_lifetime.IsCancellationRequested; return false; }
        }
    }

    public override int Read(IntPtr buffer, uint length)
    {
        lock (_gate)
        {
            try
            {
                var segment = _cache.ReadAsync(_position, (int)Math.Min(length, (uint)int.MaxValue), _lifetime.Token)
                    .GetAwaiter().GetResult();
                if (segment.Count == 0) return 0;
                Marshal.Copy(segment.Array!, segment.Offset, buffer, segment.Count);
                _position += segment.Count;
                return segment.Count;
            }
            catch (Exception) { _readFailed = !_lifetime.IsCancellationRequested; return -1; }
        }
    }

    public override bool Seek(ulong offset)
    {
        lock (_gate)
        {
            if (offset > (ulong)_cache.Length || _lifetime.IsCancellationRequested) return false;
            _position = (long)offset;
            return true;
        }
    }

    public override void Close() { }
    public void Cancel() => _lifetime.Cancel();
    protected override void Dispose(bool disposing)
    {
        if (disposing) _lifetime.Dispose();
        base.Dispose(disposing);
    }
}
