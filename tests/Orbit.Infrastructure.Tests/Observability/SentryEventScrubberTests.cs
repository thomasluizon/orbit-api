using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Orbit.Api.Observability;
using Orbit.Infrastructure.Common;
using Sentry;
using Sentry.Protocol;

namespace Orbit.Infrastructure.Tests.Observability;

public class SentryEventScrubberTests
{
    [Fact]
    public void Scrub_RemovesResponseBodyHeadersAndCookies_WhenResponseContextPresent()
    {
        var sentryEvent = new SentryEvent();
        var response = sentryEvent.Contexts.Response;
        response.Data = "{\"token\":\"live-secret\"}";
        response.Cookies = "session=abc";
        response.Headers["Set-Cookie"] = "session=abc";

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint());

        var scrubbed = sentryEvent.Contexts.Response;
        scrubbed.Data.Should().BeNull();
        scrubbed.Cookies.Should().BeNull();
        scrubbed.Headers.Should().BeEmpty();
    }

    [Fact]
    public void Scrub_ReturnsNull_WhenHangfireServerLogsTransientNpgsqlException()
    {
        var sentryEvent = new SentryEvent(new NpgsqlException("Failed to connect to 10.0.0.1:5432", new SocketException()))
        {
            Logger = "Hangfire.Processing.BackgroundExecution",
        };

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint()).Should().BeNull();
    }

    [Fact]
    public void Scrub_KeepsEvent_WhenHangfireServerLogsNonTransientNpgsqlException()
    {
        var sentryEvent = new SentryEvent(new NpgsqlException("Password authentication failed"))
        {
            Logger = "Hangfire.Processing.BackgroundExecution",
        };

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint()).Should().NotBeNull();
    }

    [Fact]
    public void Scrub_KeepsEvent_WhenTransientNpgsqlExceptionHasNoLogger()
    {
        var sentryEvent = new SentryEvent(new NpgsqlException("Failed to connect to 10.0.0.1:5432", new SocketException()));

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint()).Should().NotBeNull();
    }

    [Fact]
    public void Scrub_KeepsEvent_WhenRequestFailsWithRetryLimitExceeded()
    {
        var sentryEvent = new SentryEvent(new RetryLimitExceededException(
            "Retry limit exceeded", new NpgsqlException("Failed to connect", new SocketException())));

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint()).Should().NotBeNull();
    }

    [Fact]
    public void Scrub_ReturnsNull_WhenAiProviderFailsWithoutResponse()
    {
        var sentryEvent = new SentryEvent(AiProviderFailureFactory.WithoutResponse());

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint()).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData((HttpStatusCode)520)]
    public void Scrub_ReturnsNull_WhenAiProviderStatusIsTransient(HttpStatusCode status)
    {
        HttpRetryPolicy.IsTransient(status).Should().BeTrue();
        var sentryEvent = new SentryEvent(AiProviderFailureFactory.WithStatus(status));

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint()).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public void Scrub_KeepsEvent_WhenAiProviderStatusIsPermanent(HttpStatusCode status)
    {
        HttpRetryPolicy.IsTransient(status).Should().BeFalse();
        var sentryEvent = new SentryEvent(AiProviderFailureFactory.WithStatus(status));

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint()).Should().NotBeNull();
    }

    [Fact]
    public void Scrub_KeepsEvent_WhenAiProviderReportsExhaustedQuota()
    {
        const string quotaBody = "{\"error\":{\"code\":\"insufficient_quota\"}}";
        var sentryEvent = new SentryEvent(AiProviderFailureFactory.WithStatus(HttpStatusCode.TooManyRequests, quotaBody));

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint()).Should().NotBeNull();
    }

    [Fact]
    public void Scrub_ReturnsNull_WhenTransientAiProviderFailureIsWrappedOnce()
    {
        var sentryEvent = new SentryEvent(new InvalidOperationException(
            "wrapper", AiProviderFailureFactory.WithStatus(HttpStatusCode.BadGateway)));

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint()).Should().BeNull();
    }

    [Fact]
    public void Scrub_KeepsEvent_WhenTransientAiProviderFailureIsWrappedTwice()
    {
        var sentryEvent = new SentryEvent(new InvalidOperationException(
            "outer", new InvalidOperationException("inner", AiProviderFailureFactory.WithStatus(HttpStatusCode.BadGateway))));

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint()).Should().NotBeNull();
    }

    [Fact]
    public void Scrub_DoesNotAddResponseContext_WhenNonePresent()
    {
        var sentryEvent = new SentryEvent();

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint());

        sentryEvent.Contexts.ContainsKey(Response.Type).Should().BeFalse();
    }

    [Fact]
    public void Scrub_ClearsUserPii_IncludingOtherDictionary()
    {
        var sentryEvent = new SentryEvent
        {
            User = new SentryUser
            {
                Email = "alice@example.com",
                Username = "alice",
                IpAddress = "203.0.113.7",
            },
        };
        sentryEvent.User.Other["ssn"] = "123-45-6789";

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint());

        sentryEvent.User.Email.Should().BeNull();
        sentryEvent.User.Username.Should().BeNull();
        sentryEvent.User.IpAddress.Should().BeNull();
        sentryEvent.User.Other.Should().BeEmpty();
    }

    [Fact]
    public void Scrub_ClearsRequestBodyCookiesHeadersAndQueryString()
    {
        var sentryEvent = new SentryEvent
        {
            Request = new SentryRequest
            {
                Data = "{\"password\":\"hunter2\"}",
                Cookies = "session=abc",
                QueryString = "token=live-secret&email=alice@example.com",
            },
        };
        sentryEvent.Request.Headers["Authorization"] = "Bearer live-secret";

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint());

        sentryEvent.Request.Data.Should().BeNull();
        sentryEvent.Request.Cookies.Should().BeNull();
        sentryEvent.Request.QueryString.Should().BeNull();
        sentryEvent.Request.Headers.Should().BeEmpty();
    }

    [Fact]
    public void Scrub_RedactsKnownPiiKeysInExtra_ButKeepsBenignKeys()
    {
        var sentryEvent = new SentryEvent();
        sentryEvent.SetExtra("authToken", "live-secret");
        sentryEvent.SetExtra("userEmail", "alice@example.com");
        sentryEvent.SetExtra("habitCount", 7);

        SentryEventScrubber.Scrub(sentryEvent, new SentryHint());

        sentryEvent.Extra["authToken"].Should().Be("[Filtered]");
        sentryEvent.Extra["userEmail"].Should().Be("[Filtered]");
        sentryEvent.Extra["habitCount"].Should().Be(7);
    }

    [Fact]
    public void Scrub_ReturnsSameEvent_WhenNoSensitiveDataPresent()
    {
        var sentryEvent = new SentryEvent();

        var result = SentryEventScrubber.Scrub(sentryEvent, new SentryHint());

        result.Should().BeSameAs(sentryEvent);
    }
}
