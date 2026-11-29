using System.Diagnostics.CodeAnalysis;

namespace Orbit.Domain.Models;

/// <summary>
/// The redirect URI forms of an OAuth client: https, loopback http on any port, or a private-use scheme.
/// https://www.rfc-editor.org/rfc/rfc8252 sections 7.1 and 7.3
/// </summary>
public static class OAuthRedirectUri
{
    private static readonly string[] LoopbackHosts = ["127.0.0.1", "[::1]", "localhost"];
    private static readonly string[] ForbiddenSchemes = ["javascript", "data", "file", "vbscript", "about", "blob", "ftp", "ws", "wss"];

    public static bool IsValid(string? value) => TryParse(value, out _);

    /// <summary>True for a loopback URI or a private-use scheme: the callback returns to an app on the same device.</summary>
    public static bool IsLocal(string value) => TryParse(value, out var uri) && uri.Scheme != "https";

    /// <summary>A registered URI matches exactly. A loopback URI also matches on any port.</summary>
    public static bool Matches(string registered, string requested) =>
        TryParse(registered, out var expected) && TryParse(requested, out var actual)
        && (registered == requested || IsLoopback(expected) && IsLoopback(actual)
            && expected.Host == actual.Host && expected.PathAndQuery == actual.PathAndQuery);

    private static bool IsLoopback(Uri uri) => uri.Scheme == "http" && LoopbackHosts.Contains(uri.Host);

    private static bool TryParse(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 || value.Any(c => char.IsWhiteSpace(c) || c is '#' or '\\')
            || !Uri.TryCreate(value, UriKind.Absolute, out var parsed) || parsed.UserInfo.Length != 0)
            return false;
        var valid = parsed.Scheme switch
        {
            "https" => parsed.Host.Length > 0,
            "http" => IsLoopback(parsed),
            var scheme => !ForbiddenSchemes.Contains(scheme) && value.StartsWith(scheme + ":/", StringComparison.OrdinalIgnoreCase)
        };
        uri = valid ? parsed : null;
        return valid;
    }
}
