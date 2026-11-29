using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Domain.Entities;

public sealed class OAuthClient : Entity
{
    public const int MaxNameLength = 200;
    public string ClientName { get; private set; } = string.Empty;
    public string[] RedirectUris { get; private set; } = [];
    public DateTime? AuthorizedAtUtc { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }

    private OAuthClient() { }

    public void MarkAuthorized(DateTime authorizedAtUtc)
    {
        if (authorizedAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("A UTC authorization timestamp is required.", nameof(authorizedAtUtc));
        AuthorizedAtUtc ??= authorizedAtUtc;
    }

    public static OAuthClient Create(string clientName, string[] redirectUris)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientName);
        ArgumentNullException.ThrowIfNull(redirectUris);
        if (clientName.Length > MaxNameLength || redirectUris.Length is 0 or > 50)
            throw new ArgumentException("A client name and between one and fifty redirect URIs are required.");
        if (redirectUris.Any(value => !OAuthRedirectUri.IsValid(value)))
            throw new ArgumentException("Redirect URIs must be https, loopback http or a private-use scheme, with no fragment or userinfo.");
        return new OAuthClient { ClientName = clientName, RedirectUris = redirectUris.Distinct(StringComparer.Ordinal).ToArray(), CreatedAtUtc = DateTime.UtcNow };
    }
}
