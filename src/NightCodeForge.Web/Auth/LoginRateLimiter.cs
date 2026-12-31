using System.Collections.Concurrent;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// Thread-safe per-IP sliding-window rate limiter protecting <c>POST /auth/login</c>
/// against brute-force guessing of pairing tokens, API keys, or owner passphrases.
/// </summary>
public sealed class LoginRateLimiter
{
    public const int DefaultMaxAttempts = 15;
    public const int PruneBucketThreshold = 256;
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _timeProvider;
    private readonly int _maxAttempts;
    private readonly TimeSpan _window;
    private readonly ConcurrentDictionary<string, AttemptBucket> _buckets = new(StringComparer.Ordinal);

    public LoginRateLimiter(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _maxAttempts = DefaultMaxAttempts;
        _window = DefaultWindow;
    }

    internal LoginRateLimiter(TimeProvider timeProvider, int maxAttempts, TimeSpan window)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        _maxAttempts = maxAttempts;
        _window = window;
    }

    public bool TryAcquire(string clientKey) => TryAcquire(clientKey, out _);

    public bool TryAcquire(string clientKey, out TimeSpan retryAfter)
    {
        var key = NormalizeKey(clientKey);
        var now = _timeProvider.GetUtcNow();

        if (_buckets.Count > PruneBucketThreshold)
        {
            PruneIdleBuckets(now);
        }

        if (!_buckets.TryGetValue(key, out var bucket))
        {
            retryAfter = TimeSpan.Zero;
            return true;
        }

        lock (bucket)
        {
            PruneBucketLocked(bucket, now);
            if (bucket.Failures.Count < _maxAttempts)
            {
                retryAfter = TimeSpan.Zero;
                return true;
            }

            var earliestExpiry = bucket.Failures.Peek() + _window;
            var remaining = earliestExpiry - now;
            retryAfter = remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1);
            return false;
        }
    }

    public void RecordFailure(string clientKey)
    {
        var key = NormalizeKey(clientKey);
        var now = _timeProvider.GetUtcNow();

        while (true)
        {
            var bucket = _buckets.GetOrAdd(key, static _ => new AttemptBucket());

            lock (bucket)
            {
                if (bucket.IsEvicted)
                {
                    ((ICollection<KeyValuePair<string, AttemptBucket>>)_buckets)
                        .Remove(new KeyValuePair<string, AttemptBucket>(key, bucket));
                    continue;
                }

                PruneBucketLocked(bucket, now);
                bucket.Failures.Enqueue(now);
                return;
            }
        }
    }

    public void RecordSuccess(string clientKey)
    {
        var key = NormalizeKey(clientKey);
        _buckets.TryRemove(key, out _);
    }

    internal int ActiveBucketCount => _buckets.Count;

    internal int PruneIdleBuckets(DateTimeOffset now)
    {
        var removed = 0;
        var entries = (ICollection<KeyValuePair<string, AttemptBucket>>)_buckets;

        foreach (var (key, bucket) in _buckets)
        {
            bool shouldRemove;
            lock (bucket)
            {
                PruneBucketLocked(bucket, now);
                shouldRemove = bucket.Failures.Count == 0 && !bucket.IsEvicted;
                if (shouldRemove)
                {
                    bucket.IsEvicted = true;
                }
            }

            if (shouldRemove && entries.Remove(new KeyValuePair<string, AttemptBucket>(key, bucket)))
            {
                removed++;
            }
        }

        return removed;
    }

    private void PruneBucketLocked(AttemptBucket bucket, DateTimeOffset now)
    {
        var cutoff = now - _window;
        while (bucket.Failures.Count > 0 && bucket.Failures.Peek() < cutoff)
        {
            bucket.Failures.Dequeue();
        }
    }

    private static string NormalizeKey(string? clientKey) =>
        string.IsNullOrWhiteSpace(clientKey) ? "unknown" : clientKey.Trim();

    private sealed class AttemptBucket
    {
        public Queue<DateTimeOffset> Failures { get; } = new();
        public bool IsEvicted { get; set; }
    }
}
