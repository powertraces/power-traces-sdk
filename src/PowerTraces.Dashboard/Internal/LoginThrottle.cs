using System.Collections.Concurrent;

namespace PowerTraces.Dashboard.Internal;

/// <summary>Counts failed sign-ins per client address and refuses that address for a while once it
/// has failed too often. Keyed by address, not user name, so nobody can lock a colleague out by
/// guessing at their name. Per process: each server behind a load balancer counts its own.</summary>
internal sealed class LoginThrottle(int maxFailures, TimeSpan lockout)
{
    // Bounds memory if something sprays sign-ins from many addresses; past it, expired entries are
    // dropped first, and if none are, the throttle stops tracking new addresses until some expire.
    private const int MaxTrackedAddresses = 10_000;

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    /// <summary>How long <paramref name="address"/> must still wait, or <see langword="null"/> if
    /// it may try now.</summary>
    public TimeSpan? RetryAfter(string address, DateTimeOffset now)
    {
        if (_entries.TryGetValue(address, out var entry) && entry.LockedUntil is { } until && until > now)
        {
            return until - now;
        }

        return null;
    }

    public void RecordFailure(string address, DateTimeOffset now)
    {
        if (_entries.Count >= MaxTrackedAddresses)
        {
            Prune(now);
            if (_entries.Count >= MaxTrackedAddresses)
            {
                return;
            }
        }

        _entries.AddOrUpdate(
            address,
            _ => Next(new Entry(0, now, null), now),
            (_, current) => Next(current, now));
    }

    public void RecordSuccess(string address) => _entries.TryRemove(address, out _);

    private Entry Next(Entry current, DateTimeOffset now)
    {
        // Failures older than one lockout window no longer count toward the next lockout.
        var fresh = now - current.FirstFailure > lockout || current.LockedUntil is { } until && until <= now;
        var failures = (fresh ? 0 : current.Failures) + 1;
        var first = fresh ? now : current.FirstFailure;
        return failures >= maxFailures ? new Entry(0, now, now + lockout) : new Entry(failures, first, null);
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries)
        {
            var expired = entry.LockedUntil is { } until ? until <= now : now - entry.FirstFailure > lockout;
            if (expired)
            {
                _entries.TryRemove(key, out _);
            }
        }
    }

    private sealed record Entry(int Failures, DateTimeOffset FirstFailure, DateTimeOffset? LockedUntil);
}
