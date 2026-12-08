using System.Collections.Concurrent;
using System.Diagnostics;

namespace PowerTraces.Collector.Internal;

/// <summary>Each API key's rate limit, counted in this process's memory: a token bucket per key that
/// holds a minute's worth of requests and refills evenly over the minute, so a key can send its
/// limit in a burst and then keeps to the steady rate. With several collector servers, each counts
/// on its own.</summary>
internal sealed class KeyRateLimiter
{
    private readonly ConcurrentDictionary<Guid, Bucket> _buckets = new();

    /// <summary>Takes one request from the key's allowance; false, with how long until the next
    /// one is allowed, when it's used up.</summary>
    public bool TryAcquire(Guid key, int perMinute, out TimeSpan retryAfter)
    {
        var bucket = _buckets.GetOrAdd(key, _ => new Bucket(perMinute));
        return bucket.TryTake(perMinute, out retryAfter);
    }

    private sealed class Bucket(int perMinute)
    {
        private readonly object _lock = new();
        private int _limit = perMinute;
        private double _tokens = perMinute;
        private long _last = Stopwatch.GetTimestamp();

        public bool TryTake(int perMinute, out TimeSpan retryAfter)
        {
            lock (_lock)
            {
                if (perMinute != _limit)
                {
                    // The admin changed the limit: start again from a full allowance at the new rate.
                    _limit = perMinute;
                    _tokens = perMinute;
                }

                var now = Stopwatch.GetTimestamp();
                var perSecond = _limit / 60.0;
                _tokens = Math.Min(_limit, _tokens + (now - _last) / (double)Stopwatch.Frequency * perSecond);
                _last = now;

                if (_tokens >= 1)
                {
                    _tokens -= 1;
                    retryAfter = TimeSpan.Zero;
                    return true;
                }

                retryAfter = TimeSpan.FromSeconds((1 - _tokens) / perSecond);
                return false;
            }
        }
    }
}
