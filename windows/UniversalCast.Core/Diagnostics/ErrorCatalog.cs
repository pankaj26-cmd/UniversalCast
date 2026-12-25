using UniversalCast.Core.Models;

namespace UniversalCast.Core.Diagnostics;

/// <summary>
/// Centralized contextual error definitions for US-02, US-03, US-04, US-05, US-06, US-14, US-15, and US-20.
/// </summary>
public static class ErrorCatalog
{
    public static ErrorInfo InvalidIpFormat(string raw) => new(
        "IP_INVALID_FORMAT",
        "Invalid IP address or port",
        $"\"{raw}\" is not a valid IPv4/IPv6 address (with optional :port).",
        "Enter an IP like 192.168.1.42 or 192.168.1.42:48210. Check the receiver's dashboard for its local address.",
        Retryable: true);

    public static ErrorInfo EndpointUnreachable(string host, int port) => new(
        "ENDPOINT_UNREACHABLE",
        "Receiver is unreachable",
        $"Could not connect to {host}:{port} on your local network.",
        "Confirm both devices are on the same Wi-Fi/Ethernet network, client isolation is disabled, and Windows Firewall allows UniversalCast on private networks.",
        Retryable: true);

    public static ErrorInfo IsolatedNetwork() => new(
        "LAN_ISOLATED",
        "No reachable local devices found",
        "Automatic discovery did not locate any compatible devices.",
        "Guest/public Wi-Fi often enables AP/client isolation. Switch to a private LAN or try Manual IP pairing.",
        Retryable: true);

    public static ErrorInfo NoLocalNetwork() => new(
        "NO_LOCAL_IP",
        "No local IP network available",
        "This device does not currently have an active LAN or Wi-Fi IP address.",
        "Connect to a local Wi-Fi or Ethernet network. Internet access is not required, but a local IP path is needed for video streaming.",
        Retryable: true);

    public static ErrorInfo BluetoothDisabled() => new(
        "BT_DISABLED",
        "Bluetooth is turned off",
        "Bluetooth-assisted discovery requires Bluetooth to be enabled.",
        "Enable Bluetooth in system settings, or use LAN Discovery, QR Code, Invitation Code, or Manual IP instead.",
        Retryable: true);

    public static ErrorInfo BluetoothUnsupported() => new(
        "BT_UNSUPPORTED",
        "Bluetooth is unavailable",
        "No compatible Bluetooth adapter was detected on this device.",
        "Use LAN Discovery, QR Code, Invitation Code, or Manual IP pairing.",
        Retryable: false);

    public static ErrorInfo BluetoothPermissionDenied() => new(
        "BT_PERMISSION_DENIED",
        "Bluetooth permission denied",
        "UniversalCast does not have permission to scan for nearby Bluetooth devices.",
        "Grant Bluetooth / Nearby Devices permission in OS settings and try again.",
        Retryable: true);

    public static ErrorInfo QrInvalid() => new(
        "QR_INVALID",
        "Invalid QR code",
        "This QR code is not a valid UniversalCast pairing code.",
        "Ask the receiver to display a fresh QR code inside UniversalCast and scan it again.",
        Retryable: true);

    public static ErrorInfo QrExpired() => new(
        "QR_EXPIRED",
        "QR code expired",
        "Pairing QR codes expire after 2 minutes for security.",
        "Tap Regenerate QR Code on the receiver and scan the new code.",
        Retryable: true);

    public static ErrorInfo QrAlreadyUsed() => new(
        "QR_CONSUMED",
        "QR code already used",
        "Each QR code can only be used once to prevent replay attacks.",
        "Generate a new QR code on the receiver to start a new pairing attempt.",
        Retryable: true);

    public static ErrorInfo InviteInvalid() => new(
        "INVITE_INVALID",
        "Invalid invitation code",
        "The invitation code was not recognized.",
        "Check the 8-character code shown on the receiver (format XXXX-XXXX) and try again.",
        Retryable: true);

    public static ErrorInfo InviteExpired() => new(
        "INVITE_EXPIRED",
        "Invitation code expired",
        "This invitation code has expired.",
        "Generate a new invitation code on the receiver.",
        Retryable: true);

    public static ErrorInfo InviteAlreadyUsed() => new(
        "INVITE_CONSUMED",
        "Invitation code already used",
        "Each invitation code is single-use.",
        "Generate a new invitation code on the receiver.",
        Retryable: true);

    public static ErrorInfo InviteRateLimited(TimeSpan retryAfter) => new(
        "INVITE_RATE_LIMITED",
        "Too many failed attempts",
        $"Pairing attempts are temporarily locked for {Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))} seconds.",
        "Wait for the cooldown to finish, then double-check the code on the receiver.",
        Retryable: true);

    public static ErrorInfo ReceiverNotLocatedForCode() => new(
        "INVITE_RECEIVER_NOT_FOUND",
        "Valid code format, receiver not found",
        "No active receiver on your local network accepted this invitation code.",
        "Verify the receiver is still on the Receive a Screen panel on the same LAN, or enter its IP manually.",
        Retryable: true);

    public static ErrorInfo PairingRejected(string reason = "") => new(
        "PAIR_REJECTED",
        "Pairing rejected",
        string.IsNullOrWhiteSpace(reason)
            ? "The receiver declined the pairing request."
            : $"The receiver declined the pairing request: {reason}",
        "No trust was established and no screen data was sent. Ask the receiver to approve if this was unintended.",
        Retryable: true);

    public static ErrorInfo TrustRevoked() => new(
        "TRUST_REVOKED",
        "Device trust revoked",
        "This peer is no longer trusted and must be paired again.",
        "Initiate a new pairing request using QR, invitation code, LAN, or manual IP.",
        Retryable: true);

    public static ErrorInfo CapturePermissionDenied(string platform) => new(
        "CAPTURE_PERMISSION_DENIED",
        "Screen capture permission required",
        $"Screen capture permission was denied or revoked on {platform}.",
        "Approve the OS screen-capture prompt to start streaming. Protected/DRM content cannot be captured.",
        Retryable: true);

    public static ErrorInfo MalformedSignaling(string detail = "") => new(
        "SIGNALING_MALFORMED",
        "Rejected invalid signaling message",
        string.IsNullOrWhiteSpace(detail)
            ? "An unexpected or malformed local message was blocked."
            : $"Blocked invalid signaling message: {detail}",
        "Ensure both devices run compatible UniversalCast protocol v1 versions.",
        Retryable: false);

    public static ErrorInfo UnauthenticatedSession() => new(
        "SESSION_UNAUTHORIZED",
        "Authentication required",
        "Blocked an attempt to start streaming without prior pairing and approval.",
        "Complete pairing and receiver approval before starting a session.",
        Retryable: true);

    public static ErrorInfo ReplayDetected() => new(
        "REPLAY_DETECTED",
        "Replayed request blocked",
        "A duplicate or expired nonce was detected and rejected.",
        "Start a fresh pairing request.",
        Retryable: true);

    public static ErrorInfo ReconnectFailed(int attempts) => new(
        "RECONNECT_FAILED",
        "Connection could not be restored",
        $"Reconnection failed after {attempts} attempt(s).",
        "Confirm both devices are still on the same LAN and press Retry to reconnect manually.",
        Retryable: true);

    public static ErrorInfo AudioUnsupported(string reason) => new(
        "AUDIO_UNSUPPORTED",
        "Audio capture unavailable",
        reason,
        "Video casting can continue without audio.",
        Retryable: false);
}
