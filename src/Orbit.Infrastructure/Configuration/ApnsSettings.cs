namespace Orbit.Infrastructure.Configuration;

public sealed class ApnsSettings
{
    public const string SectionName = "Apns";
    public string KeyId { get; set; } = "";
    public string TeamId { get; set; } = "";
    public string PrivateKey { get; set; } = "";
    public string Topic { get; set; } = "";
    public string DesktopTopic { get; set; } = "";
    public bool UseSandbox { get; set; }

    /// <summary>
    /// Sends a token to the APNs sandbox host when the production host answers BadDeviceToken. A token is stale only when both hosts refuse it.
    /// An iOS Simulator registers a sandbox token (https://developer.apple.com/documentation/xcode-release-notes/xcode-14-release-notes).
    /// </summary>
    public bool SandboxFallback { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(KeyId) && !string.IsNullOrWhiteSpace(TeamId)
        && !string.IsNullOrWhiteSpace(PrivateKey)
        && (!string.IsNullOrWhiteSpace(Topic) || !string.IsNullOrWhiteSpace(DesktopTopic));
}
