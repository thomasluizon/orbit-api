using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using NSubstitute;
using Orbit.Application.Auth.Commands;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class OAuthCimdControllerTests
{
    private const string AntigravityClientId = "https://antigravity.google/oauth/client-metadata.json";
    private const string AntigravityRedirect = "https://antigravity.google/oauth-callback";
    private const string Loopback = "http://127.0.0.1:53111/callback";
    private const string PrivateUse = "com.example.app:/cb";

    [Theory]
    [InlineData(AntigravityRedirect, AntigravityRedirect)]
    [InlineData(Loopback, "http://127.0.0.1:61022/callback")]
    [InlineData("http://localhost/cb?x=1", "http://localhost:9999/cb?x=1")]
    [InlineData(PrivateUse, PrivateUse)]
    public async Task DocumentClient_SignsInWithAnyDocumentedCallbackKind(string documented, string requested)
    {
        _handler.Body = Document(documented);
        (await SignIn(AntigravityClientId, requested)).Should().StartWith(requested + (requested.Contains('?') ? "&" : "?"));
    }

    [Theory]
    [InlineData(Loopback, "http://127.0.0.1:61022/callback")]
    [InlineData("https://app.example.net/cb", "https://app.example.net/cb")]
    [InlineData(PrivateUse, PrivateUse)]
    public async Task RegisteredClient_SignsInWithItsOwnCallbackKind(string registered, string requested)
    {
        (await SignIn(await Register(registered), requested)).Should().StartWith(requested + "?");
        _handler.Requests.Should().Be(0);
    }

    [Theory]
    [InlineData("https://app.example.net/cb", "https://evil.example/cb")]
    [InlineData("https://app.example.net/cb", "http://app.example.net/cb")]
    [InlineData(Loopback, "http://127.0.0.1:61022/other")]
    [InlineData(Loopback, "http://localhost:53111/callback")]
    [InlineData(PrivateUse, "com.example.other:/cb")]
    public async Task RegisteredClient_RedirectNotRegistered_IsRefusedWithNoRedirect(string registered, string requested)
    {
        var clientId = await Register(registered);
        Error(await Authorize(clientId, requested)).Should().Be("invalid_redirect_uri");
        Error(await Verify(clientId, requested)).Should().Be("invalid_redirect_uri");
        Error(await _controller.GoogleStart(clientId, requested, "state", Challenge(), "S256")).Should().Be("invalid_redirect_uri");
        var code = _store.CreateCode(UserId, Challenge(), requested, clientId);
        Error(await _controller.Token("authorization_code", code, Verifier, requested, default, client_id: clientId))
            .Should().Be("invalid_redirect_uri");
        _db.Context.OAuthStates.Where(state => state.Kind != "browser" && state.Kind != "code").Should().BeEmpty();
        await _mediator.DidNotReceive().Send(Arg.Any<VerifyCodeCommand>(), Arg.Any<CancellationToken>());
        _minted.Should().BeNull();
    }

    [Theory]
    [InlineData("http://evil.example/cb")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("http://127.0.0.1.evil.example/cb")]
    public async Task InvalidCallbackForm_IsRefusedAtRegistrationAndInADocument(string redirectUri)
    {
        var result = await _controller.Register(JsonSerializer.SerializeToElement(new { client_name = "Rogue", redirect_uris = new[] { redirectUri } }));
        JsonSerializer.SerializeToElement(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value)
            .GetProperty("error").GetString().Should().Be("invalid_redirect_uri");
        _db.Context.OAuthClients.Should().BeEmpty();
        _handler.Body = Document(redirectUri);
        Error(await Authorize(AntigravityClientId, redirectUri)).Should().Be("invalid_client");
    }

    [Theory]
    [InlineData("https://antigravity.google:8443/oauth-callback")]
    public async Task DocumentClient_RedirectNotInTheDocument_IsNeverRedirectedTo(string requested)
    {
        _handler.Body = Document(AntigravityRedirect);
        Error(await Authorize(AntigravityClientId, requested)).Should().Be("invalid_redirect_uri");
        Error(await Verify(AntigravityClientId, requested)).Should().Be("invalid_redirect_uri");
        _db.Context.OAuthStates.Where(state => state.Kind != "browser").Should().BeEmpty();
    }

    private async Task<string> Register(string redirectUri)
    {
        var registered = (await _controller.Register(JsonSerializer.SerializeToElement(new
        {
            client_name = "Registered MCP",
            redirect_uris = new[] { redirectUri }
        }))).Should().BeOfType<ObjectResult>().Subject;
        return JsonSerializer.SerializeToElement(registered.Value).GetProperty("client_id").GetString()!;
    }

    private async Task<string> SignIn(string clientId, string redirectUri)
    {
        (await Authorize(clientId, redirectUri)).Should().BeOfType<ContentResult>();
        var ticket = Query(((OkObjectResult)await Verify(clientId, redirectUri)).Value!, "redirectUrl", "ticket");
        var granted = _controller.GrantConsent(ticket, "requested").Should().BeOfType<RedirectResult>().Subject;
        var code = QueryHelpers.ParseQuery(new Uri(granted.Url).Query)["code"].ToString();
        (await _controller.Token("authorization_code", code, Verifier, redirectUri, default, client_id: clientId))
            .Should().BeOfType<OkObjectResult>();
        return granted.Url;
    }

    private static string Document(string redirectUri) => JsonSerializer.Serialize(new
    {
        client_id = AntigravityClientId,
        client_name = "Antigravity",
        redirect_uris = new[] { redirectUri },
        grant_types = new[] { "authorization_code", "refresh_token" },
        response_types = new[] { "code" },
        token_endpoint_auth_method = "none"
    });
}
