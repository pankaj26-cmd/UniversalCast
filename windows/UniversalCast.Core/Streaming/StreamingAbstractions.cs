using UniversalCast.Core.Models;

namespace UniversalCast.Core.Streaming;

/// <summary>
/// Platform screen capture abstraction implemented by Windows Graphics Capture on Windows
/// and MediaProjection on Android.
/// </summary>
public interface IScreenCaptureSource
{
    bool IsSupported { get; }
    string PlatformDescription { get; }
    IReadOnlyList<CaptureSourceInfo> GetAvailableSources();
}

/// <summary>
/// Platform Bluetooth-assisted discovery/pairing abstraction (US-03).
/// Bluetooth exchanges signed local network metadata; it is NEVER used for 1080p video transport.
/// </summary>
public interface IBluetoothDiscoveryProvider
{
    BluetoothStatus GetStatus();
    Task<IReadOnlyList<DiscoveredDevice>> ScanNearbyPeersAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>
/// Bounded exponential-backoff recovery policy for transient LAN drops (US-14).
/// </summary>
public sealed class ConnectionRecoveryPolicy
{
    public int MaxAttempts { get; }
    public TimeSpan InitialDelay { get; }

    public ConnectionRecoveryPolicy(int maxAttempts = 3, TimeSpan? initialDelay = null)
    {
        MaxAttempts = Math.Clamp(maxAttempts, 0, 10);
        InitialDelay = initialDelay ?? TimeSpan.FromSeconds(1);
    }

    public async Task<bool> ExecuteAsync(
        Func<int, CancellationToken, Task<bool>> attemptAsync,
        Action<int, int>? onAttempt = null,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onAttempt?.Invoke(attempt, MaxAttempts);

            if (await attemptAsync(attempt, cancellationToken).ConfigureAwait(false))
                return true;

            if (attempt < MaxAttempts)
            {
                var delay = TimeSpan.FromMilliseconds(InitialDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        return false;
    }
}
