using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Orbit.Api.OAuth;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class OAuthControllerTests
{
    private const string ClaudeClientId = "https://claude.ai/oauth/mcp-oauth-client-metadata";

    [Fact]
    public async Task CompleteConsent_RegisteredCallback_RunsTheActionOnceThenAnswersTheCompletedPage()
    {
        var ticket = OAuthTestClient.Consent(_authStore, _controller.HttpContext, new ConsentEntry(UserId, "challenge",
            "https://claude.ai/api/mcp/auth_callback", ClaudeClientId, "state", null, "en", ClientName: "Claude"));
        var seen = new List<ConsentEntry>();

        var first = await _controller.CompleteConsentAsync(ticket, Record, default);
        var second = await _controller.CompleteConsentAsync(ticket, Record, default);

        first.Should().BeOfType<NoContentResult>();
        second.Should().BeOfType<ContentResult>().Which.StatusCode.Should().Be(200);
        seen.Should().ContainSingle().Which.ClientId.Should().Be(ClaudeClientId);

        IActionResult Record(ConsentEntry entry)
        {
            seen.Add(entry);
            return new NoContentResult();
        }
    }

    [Fact]
    public async Task CompleteConsent_UnregisteredCallback_SkipsTheActionAndKeepsTicketUnconsumed()
    {
        var ticket = OAuthTestClient.Consent(_authStore, _controller.HttpContext, new ConsentEntry(UserId, "challenge",
            "https://untrusted.example/callback", ClaudeClientId, "state", null, "en", ClientName: "Claude"));
        var calls = 0;

        var result = await _controller.CompleteConsentAsync(ticket, _ => { calls++; return new NoContentResult(); }, default);

        OAuthTestClient.ErrorPage(result);
        calls.Should().Be(0);
        _authStore.ReadPendingConsent(ticket)!.IsConsumed.Should().BeFalse();
        _oauthDb.Context.OAuthStates.AsNoTracking().Count(state => state.Kind == "code").Should().Be(0);
    }
}
