using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Orbit.Api.OAuth;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public class OAuthConsentPageTests
{
    [Theory]
    [InlineData("en", "Technical permissions")]
    [InlineData("pt-BR", "Permissões técnicas")]
    public void EveryCatalogScope_HasExactlyOneHumanGroup_AndOnlyAppearsInTheDisclosure(string language, string disclosure)
    {
        foreach (var scope in AgentScopes.All)
        {
            var page = Render(language, [scope]);
            var details = Regex.Match(page, "<details>.*?</details>", RegexOptions.Singleline);
            details.Success.Should().BeTrue(scope);
            WebUtility.HtmlDecode(details.Value).Should().Contain($"<summary>{disclosure}</summary>")
                .And.Contain($"<li><code>{scope}</code></li>");
            page.Replace(details.Value, "").Should().NotContain(scope);
            var groups = Regex.Match(page, "<ul id=\"permission-groups\">(.*?)</ul>", RegexOptions.Singleline);
            groups.Success.Should().BeTrue(scope);
            Regex.Matches(groups.Groups[1].Value, "<li>.+?</li>").Count.Should().Be(1, scope);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public void DefaultPermissions_AreDeduplicated_AndUseTheSharedMarkAndActionRow(string language)
    {
        var page = Render(language);
        page.Should().Contain(OAuthPageStyles.Mark).And.Contain(OAuthPageStyles.Css)
            .And.Contain("class=\"action-row\"");
        var groups = Regex.Match(page, "<ul id=\"permission-groups\">(.*?)</ul>", RegexOptions.Singleline);
        var labels = Regex.Matches(groups.Groups[1].Value, "<li>(.*?)</li>")
            .Select(match => WebUtility.HtmlDecode(match.Groups[1].Value)).ToArray();
        labels.Should().HaveCount(8).And.OnlyHaveUniqueItems();
        var rowStyles = Regex.Match(page, @"\.action-row \{([^}]+)\}").Groups[1].Value;
        rowStyles.Should().Contain("flex-wrap: nowrap;").And.Contain("flex-direction: column;")
            .And.Contain("gap: var(--s-3);").And.Contain("justify-content: flex-end;");
        page.Should().NotContain("flex-wrap: wrap;")
            .And.Contain(".action-row .btn { width: 100%; }")
            .And.Contain(".action-row[data-layout=\"row\"] .btn { width: auto; flex: 0 0 auto; }")
            .And.Contain("new ResizeObserver(layoutActions)")
            .And.Contain("document.fonts.ready.then(layoutActions)");
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public void ActionButtons_UseSmallSharedVariants_WithCancelAndRequestedBeforeReadOnly(string language)
    {
        var page = Render(language);
        var copy = OAuthPageStrings.For(language).Consent;
        var row = Regex.Match(page, "<div class=\"action-row\">(.*?)</div>", RegexOptions.Singleline);
        row.Success.Should().BeTrue();
        var buttons = Regex.Matches(row.Groups[1].Value, "<button\\b[^>]*>.*?</button>")
            .Select(match => WebUtility.HtmlDecode(match.Value)).ToArray();
        buttons.Should().HaveCount(3).And.OnlyContain(button => button.Contains("class=\"btn btn-sm ", StringComparison.Ordinal));
        buttons[0].Should().Contain("btn-ghost\"").And.Contain("formaction=\"/oauth/consent/cancel\"")
            .And.Contain($">{copy.Cancel}</button>").And.NotContain("name=\"access\"");
        buttons[1].Should().Contain("btn-ghost\"").And.Contain("name=\"access\" value=\"requested\"")
            .And.Contain($">{copy.Requested}</button>");
        buttons[2].Should().Contain("btn-primary\"").And.Contain("name=\"access\" value=\"read_only\"")
            .And.Contain($">{copy.ReadOnly}</button>");
        page.Should().NotContain("btn-quiet");
    }

    [Fact]
    public void Render_EncodesTheTicket()
    {
        var page = OAuthConsentPage.Render("\"><script>alert(1)</script>", Entry("en", [AgentScopes.ReadHabits]));
        page.Should().Contain("value=\"&quot;&gt;&lt;script&gt;alert(1)&lt;/script&gt;\"")
            .And.NotContain("<script>alert(1)</script>");
    }

    [Theory]
    [InlineData("en", "Talk to <span translate=\"no\">Orbit</span>")]
    [InlineData("pt-BR", "Falar com o <span translate=\"no\">Orbit</span>")]
    public void Render_WrapsOrbitInTranslateNo_AndNamesNoOtherPersona(string language, string chatLabel)
    {
        var page = Render(language, [AgentScopes.ChatInteract]);

        page.Should().Contain(chatLabel).And.NotContain("Astra");
    }

    [Theory]
    [InlineData("https://client.example.org/meta.json", "https://app.example.net/cb", "client.example.org → app.example.net", false)]
    [InlineData("0b9f6f1e-9d3c-4a43-8d5e-6d1a2f2f7a11", "https://app.example.net/cb", "app.example.net", false)]
    [InlineData("0b9f6f1e-9d3c-4a43-8d5e-6d1a2f2f7a11", "http://[::1]:61022/callback", "[::1]", true)]
    [InlineData("0b9f6f1e-9d3c-4a43-8d5e-6d1a2f2f7a11", "com.example.app:/cb", "com.example.app:", true)]
    public void Render_ShowsTheHostsAndWarnsOnlyForALocalCallback(string clientId, string redirectUri, string hosts, bool warns)
    {
        var entry = new ConsentEntry(Guid.NewGuid(), "challenge", redirectUri, clientId, "state", null, "en", null, "Example");
        var page = OAuthConsentPage.Render("ticket", entry);
        page.Should().Contain($"Example · {hosts}<");
        page.Contains(OAuthConsentPage.LocalCallbackWarning("en"), StringComparison.Ordinal).Should().Be(warns);
    }

    private static string Render(string language, IReadOnlyList<string>? scopes = null) =>
        OAuthConsentPage.Render("ticket", Entry(language, scopes));

    private static ConsentEntry Entry(string language, IReadOnlyList<string>? scopes) =>
        new(Guid.NewGuid(), "challenge", "https://claude.ai/callback", "client", "state", null, language, scopes);
}
