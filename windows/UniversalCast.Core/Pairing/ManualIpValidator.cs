using System.Net;
using System.Net.Sockets;
using UniversalCast.Core.Diagnostics;
using UniversalCast.Core.Models;

namespace UniversalCast.Core.Pairing;

public sealed record ManualEndpointParseResult(
    bool IsValid,
    string Host = "",
    int Port = 0,
    ErrorInfo? Error = null);

public sealed record ReachabilityResult(
    bool IsReachable,
    TimeSpan Latency,
    ErrorInfo? Error = null);

/// <summary>
/// Strict IPv4/IPv6 + port parser and cancellable LAN reachability probe (US-06).
/// Distinguishes invalid format errors from unreachable host errors.
/// </summary>
public static class ManualIpValidator
{
    public const int DefaultPort = 48210;

    public static ManualEndpointParseResult Parse(string? rawInput, int defaultPort = DefaultPort)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return new ManualEndpointParseResult(false, Error: ErrorCatalog.InvalidIpFormat(rawInput ?? string.Empty));

        var trimmed = rawInput.Trim();
        // Strip optional ws:// or http:// prefix if user pasted URL
        if (trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[5..].TrimEnd('/');
        if (trimmed.Contains('/'))
            trimmed = trimmed[..trimmed.IndexOf('/')];

        string hostPart;
        var port = defaultPort;

        if (trimmed.StartsWith('['))
        {
            var closeBracket = trimmed.IndexOf(']');
            if (closeBracket <= 1)
                return new ManualEndpointParseResult(false, Error: ErrorCatalog.InvalidIpFormat(rawInput));

            hostPart = trimmed[1..closeBracket];
            var rest = trimmed[(closeBracket + 1)..];
            if (!string.IsNullOrEmpty(rest))
            {
                if (!rest.StartsWith(':') || !TryParsePort(rest[1..], out port))
                    return new ManualEndpointParseResult(false, Error: ErrorCatalog.InvalidIpFormat(rawInput));
            }
        }
        else
        {
            var colonCount = trimmed.Count(c => c == ':');
            if (colonCount == 1)
            {
                var idx = trimmed.IndexOf(':');
                hostPart = trimmed[..idx];
                if (!TryParsePort(trimmed[(idx + 1)..], out port))
                    return new ManualEndpointParseResult(false, Error: ErrorCatalog.InvalidIpFormat(rawInput));
            }
            else
            {
                hostPart = trimmed;
            }
        }

        if (!IPAddress.TryParse(hostPart, out var ip))
            return new ManualEndpointParseResult(false, Error: ErrorCatalog.InvalidIpFormat(rawInput));

        return new ManualEndpointParseResult(true, ip.ToString(), port);
    }

    public static async Task<ReachabilityResult> ProbeTcpAsync(
        string host,
        int port,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();
            return new ReachabilityResult(true, sw.Elapsed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            sw.Stop();
            return new ReachabilityResult(false, sw.Elapsed, ErrorCatalog.EndpointUnreachable(host, port));
        }
    }

    private static bool TryParsePort(string value, out int port)
    {
        if (int.TryParse(value, out port) && port is >= 1 and <= 65535)
            return true;
        port = 0;
        return false;
    }
}
