namespace UniversalCast.Core.Security;

/// <summary>
/// Bounded nonce replay guard with expiration. Rejects duplicate nonces within the window (US-15).
/// </summary>
public sealed class ReplayGuard
{
    private readonly TimeSpan _window;
    private readonly int _maxEntries;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private readonly Queue<(string Nonce, DateTimeOffset SeenAt)> _order = new();

    public ReplayGuard(TimeSpan? window = null, int maxEntries = 4096)
    {
        _window = window ?? TimeSpan.FromMinutes(5);
        _maxEntries = Math.Max(64, maxEntries);
    }

    /// <summary>
    /// Returns true if the nonce is valid and fresh (records it); false if empty or already seen.
    /// </summary>
    public bool TryAccept(string nonce, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(nonce) || nonce.Length > 256)
            return false;

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_lock)
        {
            Prune(now);
            if (_seen.ContainsKey(nonce))
                return false;

            _seen[nonce] = now;
            _order.Enqueue((nonce, now));

            while (_order.Count > _maxEntries)
            {
                var oldest = _order.Dequeue();
                if (_seen.TryGetValue(oldest.Nonce, out var recorded) && recorded == oldest.SeenAt)
                    _seen.Remove(oldest.Nonce);
            }

            return true;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        var cutoff = now - _window;
        while (_order.Count > 0 && _order.Peek().SeenAt < cutoff)
        {
            var item = _order.Dequeue();
            if (_seen.TryGetValue(item.Nonce, out var recorded) && recorded == item.SeenAt)
                _seen.Remove(item.Nonce);
        }
    }
}
