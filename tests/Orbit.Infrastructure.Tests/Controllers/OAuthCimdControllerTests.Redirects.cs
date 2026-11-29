using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using NSubstitute;
using Orbit.Api.OAuth;
using Orbit.Application.Auth.Commands;
using Orbit.Domain.Entities;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class OAuthCimdControllerTests
{
    private const string AntigravityClientId = "https://antigravity.google/oauth/client-metadata.json";
    private const string AntigravityRedirect = "https://antigravity.google/oauth-callback";
    private const string AttackerRedirect = "https://attacker.example/cb";

    [Fact]
    public async Task Antigravity_SignsInThroughConsentAndReceivesACodeOnItsOwnOrigin()
    {
        _handler.Body = Document(AntigravityClientId, AntigravityRedirect);
        (await Authorize(AntigravityClientId, AntigravityRedirect)).Should().BeOfType<ContentResult>();
        var verified = await Verify(AntigravityClientId, AntigravityRedirect);
        var ticket = Query(verified.Should().BeOfType<OkObjectResult>().Subject.Value!, "redirectUrl", "ticket");
        _controller.Consent(ticket).Should().BeOfType<ContentResult>().Subject.Content
            .Should().Contain("Antigravity · antigravity.google → antigravity.google");
        var granted = _controller.GrantConsent(ticket, "requested").Should().BeOfType<RedirectResult>().Subject;
        granted.Url.Should().StartWith(AntigravityRedirect + "?");
        var code = QueryHelpers.ParseQuery(new Uri(granted.Url).Query)["code"].ToString();
        (await _controller.Token("authorization_code", code, Verifier, AntigravityRedirect, default, client_id: AntigravityClientId))
            .Should().BeOfType<OkObjectResult>();
        _minted!.OAuthClientId.Should().Be(AntigravityClientId);
    }

    [Fact]
    public async Task DocumentRedirectOnAnotherOriginThanTheClientId_IsRejectedEverywhere()
    {
        _handler.Body = Document(AntigravityClientId, AttackerRedirect);
        Error(await Authorize(AntigravityClientId, AttackerRedirect)).Should().Be("invalid_redirect_uri");
        Error(await Verify(AntigravityClientId, AttackerRedirect)).Should().Be("invalid_redirect_uri");
        Error(await _controller.GoogleStart(AntigravityClientId, AttackerRedirect, "state", Challenge(), "S256"))
            .Should().Be("invalid_redirect_uri");
        await _mediator.DidNotReceive().Send(Arg.Any<VerifyCodeCommand>(), Arg.Any<CancellationToken>());
        _db.Context.OAuthStates.Where(state => state.Kind != "browser").Should().BeEmpty();
        var code = _store.CreateCode(UserId, Challenge(), AttackerRedirect, AntigravityClientId);
        Error(await _controller.Token("authorization_code", code, Verifier, AttackerRedirect, default, client_id: AntigravityClientId))
            .Should().Be("invalid_redirect_uri");
        _minted.Should().BeNull();
    }

    [Theory]
    [InlineData(AntigravityRedirect, "https://antigravity.google/other")]
    [InlineData(AntigravityRedirect, "https://antigravity.google:8443/oauth-callback")]
    [InlineData(AntigravityRedirect, "https://sub.antigravity.google/oauth-callback")]
    [InlineData(AntigravityRedirect, "http://antigravity.google/oauth-callback")]
    [InlineData("http://antigravity.google/oauth-callback", "http://antigravity.google/oauth-callback")]
    [InlineData(AntigravityRedirect + "?x=1", AntigravityRedirect + "?x=1")]
    public async Task RedirectNotExactlyInTheDocumentOrNotHttpsOnTheSameOrigin_IsNeverRedirectedTo(string documented, string requested)
    {
        _handler.Body = Document(AntigravityClientId, documented);
        Error(await Authorize(AntigravityClientId, requested)).Should().Be("invalid_redirect_uri");
        Error(await Verify(AntigravityClientId, requested)).Should().Be("invalid_redirect_uri");
        _db.Context.OAuthStates.Where(state => state.Kind != "browser").Should().BeEmpty();
    }

    [Fact]
    public async Task RegisteredClient_StillNeedsTheGlobalRedirectList()
    {
        var rogue = OAuthClient.Create("Rogue", [AntigravityRedirect]);
        _db.Context.OAuthClients.Add(rogue);
        await _db.Context.SaveChangesAsync();
        Error(await Authorize(rogue.Id.ToString(), AntigravityRedirect)).Should().Be("invalid_redirect_uri");
        Error(await Verify(rogue.Id.ToString(), AntigravityRedirect)).Should().Be("invalid_redirect_uri");
        _handler.Requests.Should().Be(0);
    }

    [Fact]
    public async Task PendingConsentOnAnotherOrigin_IsNotGrantedOrCancelled()
    {
        var entry = new ConsentEntry(UserId, Challenge(), AttackerRedirect, AntigravityClientId, "state", null, "en",
            null, "Antigravity");
        var ticket = OAuthTestClient.Consent(_store, _controller.HttpContext, entry);
        _controller.GrantConsent(ticket, "requested").Should().NotBeOfType<RedirectResult>();
        var cancelTicket = OAuthTestClient.Consent(_store, _controller.HttpContext, entry);
        _controller.CancelConsent(cancelTicket).Should().NotBeOfType<RedirectResult>();
        _db.Context.OAuthStates.Where(state => state.Kind == "code").Should().BeEmpty();
    }

    private static string Document(string clientId, string redirectUri) => JsonSerializer.Serialize(new
    {
        client_id = clientId,
        client_name = "Antigravity",
        redirect_uris = new[] { redirectUri },
        grant_types = new[] { "authorization_code", "refresh_token" },
        response_types = new[] { "code" },
        token_endpoint_auth_method = "none"
    });
}
