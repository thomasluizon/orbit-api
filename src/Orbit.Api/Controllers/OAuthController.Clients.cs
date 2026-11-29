using Orbit.Domain.Models;

namespace Orbit.Api.Controllers;

public partial class OAuthController
{
    private async Task<(string? ClientName, string? Error)> ValidateClientAsync(string clientId, string? redirectUri,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > OAuthClientMetadata.MaxClientIdLength)
            return (null, "invalid_client");
        var identity = await ResolveClientIdentityAsync(clientId, ct);
        if (identity is null || string.IsNullOrWhiteSpace(identity.ClientName))
            return (null, "invalid_client");
        return redirectUri is null || (IsRedirectUriAllowedFor(clientId, redirectUri)
            && identity.RedirectUris.Contains(redirectUri, StringComparer.Ordinal))
            ? (identity.ClientName, null) : (null, "invalid_redirect_uri");
    }

    private static bool IsMetadataDocumentClientId(string clientId) =>
        clientId.Contains(':') || clientId.StartsWith("//", StringComparison.Ordinal);

    /// <summary>
    /// A client identified by a Client ID Metadata Document may redirect only to an https URI on the origin of its
    /// <c>client_id</c>. The caller still has to match the URI exactly against the document. Every other client
    /// uses the exact <c>OAuth:AllowedRedirectUris</c> list. https://datatracker.ietf.org/doc/html/draft-ietf-oauth-client-id-metadata-document-03#section-4.4
    /// </summary>
    private bool IsRedirectUriAllowedFor(string? clientId, string redirectUri)
    {
        if (string.IsNullOrWhiteSpace(clientId) || !IsMetadataDocumentClientId(clientId))
            return IsRedirectUriAllowed(redirectUri);
        return OAuthClientMetadata.TryParseMetadataUrl(clientId, out var clientUri)
            && Uri.TryCreate(redirectUri, UriKind.Absolute, out var redirect)
            && redirect.Scheme == "https" && redirect.Query.Length == 0 && redirect.Fragment.Length == 0
            && redirect.UserInfo.Length == 0
            && string.Equals(redirect.Host, clientUri.Host, StringComparison.OrdinalIgnoreCase)
            && redirect.Port == clientUri.Port;
    }

    private async Task<ClientIdentity?> ResolveClientIdentityAsync(string clientId, CancellationToken ct)
    {
        if (IsMetadataDocumentClientId(clientId))
        {
            var metadata = await clientMetadata.GetAsync(clientId, ct);
            return metadata is null ? null : new(metadata.ClientName, metadata.RedirectUris);
        }

        if (!Guid.TryParse(clientId, out var id))
            return null;
        var client = await clients.GetByIdAsync(id, ct);
        return client is null || !string.Equals(client.Id.ToString(), clientId, StringComparison.Ordinal)
            ? null : new(client.ClientName, client.RedirectUris);
    }

    private sealed record ClientIdentity(string ClientName, IReadOnlyList<string> RedirectUris);
}
