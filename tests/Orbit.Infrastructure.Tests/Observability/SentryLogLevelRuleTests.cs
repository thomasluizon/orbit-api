using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Npgsql;
using Orbit.Api.Extensions;
using Orbit.Api.Observability;
using Sentry;
using Sentry.AspNetCore;

namespace Orbit.Infrastructure.Tests.Observability;

/// <summary>
/// Holds the effective minimum level that the <c>appsettings.json</c> logging rules give the Sentry
/// breadcrumb and event logger provider, through the real configuration and the real <c>UseSentry</c> registration.
/// </summary>
[Collection("Sentry SDK")]
public class SentryLogLevelRuleTests
{
    private const string HangfireServerCategory = "Hangfire.Processing.BackgroundExecution";
    private const string AiIntentCategory = "Orbit.Infrastructure.Services.AiIntentService";
    private const string UnlistedCategory = "Orbit.Api.Probe.UnlistedCategory";

    [Theory]
    [InlineData("Orbit.Api.Middleware.UnhandledExceptionHandler")]
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command")]
    [InlineData("Microsoft.EntityFrameworkCore.Database.Connection")]
    [InlineData("Microsoft.EntityFrameworkCore.Update")]
    [InlineData("Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService")]
    public void CategoryRuleAtNone_KeepsItsLogsOutOfSentryBreadcrumbsAndEvents(string category)
    {
        using var capture = SentryCapture.Start();

        var logger = capture.LoggerFactory.CreateLogger(category);
        logger.LogInformation("Silenced probe information");
        logger.LogError(new InvalidOperationException("probe"), "Silenced probe error");

        capture.Breadcrumbs.Should().BeEmpty();
        capture.Events.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Staging")]
    [InlineData("Production")]
    public async Task UnhealthyDatabaseHealthCheck_ReturnsUnhealthyReportAndCreatesZeroSentryEvents(string environmentName)
    {
        using var capture = SentryCapture.Start(environmentName, services =>
            services.AddHealthChecks()
                .AddCheck("database", () => HealthCheckResult.Unhealthy("Database unreachable")));

        var report = await capture.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        report.Status.Should().Be(HealthStatus.Unhealthy);
        report.Entries["database"].Description.Should().Be("Database unreachable");
        capture.Breadcrumbs.Should().BeEmpty();
        capture.Events.Should().BeEmpty();
    }

    [Fact]
    public void UnlistedCategory_ReachesSentryAsBreadcrumbAndErrorEvent()
    {
        using var capture = SentryCapture.Start();

        var logger = capture.LoggerFactory.CreateLogger(UnlistedCategory);
        logger.LogInformation("Unlisted probe information");
        logger.LogError("Unlisted probe error");

        capture.Breadcrumbs.Select(breadcrumb => breadcrumb.Message)
            .Should().Contain("Unlisted probe information");
        capture.Events.Should().ContainSingle()
            .Which.Message!.Formatted.Should().Be("Unlisted probe error");
    }

    [Fact]
    public void HangfireServerLog_WithTransientConnectionFailure_CreatesZeroSentryEvents()
    {
        using var capture = SentryCapture.Start();

        capture.LoggerFactory.CreateLogger(HangfireServerCategory).LogError(
            new NpgsqlException("Failed to connect to 10.0.0.1:5432", new SocketException()), "Server process failed");

        capture.Events.Should().BeEmpty();
    }

    [Fact]
    public void HangfireServerLog_WithShuttingDownPostgresException_CreatesZeroSentryEvents()
    {
        using var capture = SentryCapture.Start();

        capture.LoggerFactory.CreateLogger(HangfireServerCategory).LogError(
            new PostgresException("terminating connection", "FATAL", "FATAL", "57P03", "the database system is shutting down"),
            "Server process failed");

        capture.Events.Should().BeEmpty();
    }

    [Fact]
    public void HangfireServerLog_WithOtherException_CreatesOneSentryEvent()
    {
        using var capture = SentryCapture.Start();

        capture.LoggerFactory.CreateLogger(HangfireServerCategory).LogError(
            new InvalidOperationException("probe"), "Server process failed");

        capture.Events.Should().ContainSingle();
    }

    [Fact]
    public void OtherCategoryLog_WithTransientConnectionFailure_CreatesOneSentryEvent()
    {
        using var capture = SentryCapture.Start();

        capture.LoggerFactory.CreateLogger(UnlistedCategory).LogError(
            new NpgsqlException("Failed to connect to 10.0.0.1:5432", new SocketException()), "Request path failed");

        capture.Events.Should().ContainSingle();
    }

    [Fact]
    public void AiProviderLog_WithTransportFailureAndNoResponse_CreatesZeroSentryEvents()
    {
        using var capture = SentryCapture.Start();

        capture.LoggerFactory.CreateLogger(AiIntentCategory).LogError(
            AiProviderFailureFactory.WithoutResponse(), "AI API call failed");

        capture.Events.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData((HttpStatusCode)520)]
    public void AiProviderLog_WithTransientStatus_CreatesZeroSentryEvents(HttpStatusCode status)
    {
        using var capture = SentryCapture.Start();

        capture.LoggerFactory.CreateLogger(AiIntentCategory).LogError(
            AiProviderFailureFactory.WithStatus(status), "AI API call failed");

        capture.Events.Should().BeEmpty();
    }

    [Fact]
    public void AiProviderLog_WithWrappedTransientFailure_CreatesZeroSentryEvents()
    {
        using var capture = SentryCapture.Start();

        capture.LoggerFactory.CreateLogger(AiIntentCategory).LogError(
            new InvalidOperationException("wrapper", AiProviderFailureFactory.WithStatus(HttpStatusCode.ServiceUnavailable)),
            "AI API call failed");

        capture.Events.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public void AiProviderLog_WithPermanentStatus_CreatesOneSentryEvent(HttpStatusCode status)
    {
        using var capture = SentryCapture.Start();

        capture.LoggerFactory.CreateLogger(AiIntentCategory).LogError(
            AiProviderFailureFactory.WithStatus(status), "AI API call failed");

        capture.Events.Should().ContainSingle();
    }

    [Fact]
    public void AiProviderLog_WithQuotaExhausted429_CreatesOneSentryEvent()
    {
        using var capture = SentryCapture.Start();
        const string quotaBody = "{\"error\":{\"code\":\"insufficient_quota\",\"type\":\"insufficient_quota\"}}";

        capture.LoggerFactory.CreateLogger(AiIntentCategory).LogError(
            AiProviderFailureFactory.WithStatus(HttpStatusCode.TooManyRequests, quotaBody), "AI API call failed");

        capture.Events.Should().ContainSingle();
    }

    [Fact]
    public void AiProviderLog_WithJsonException_CreatesOneSentryEvent()
    {
        using var capture = SentryCapture.Start();

        capture.LoggerFactory.CreateLogger(AiIntentCategory).LogError(
            new JsonException("Unexpected token"), "AI API call failed");

        capture.Events.Should().ContainSingle();
    }

    private sealed class SentryCapture : IDisposable
    {
        private readonly WebApplication _app;

        private SentryCapture(WebApplication app, List<Breadcrumb> breadcrumbs, List<SentryEvent> events)
        {
            _app = app;
            Breadcrumbs = breadcrumbs;
            Events = events;
            Services = app.Services;
            LoggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
        }

        public List<Breadcrumb> Breadcrumbs { get; }

        public List<SentryEvent> Events { get; }

        public IServiceProvider Services { get; }

        public ILoggerFactory LoggerFactory { get; }

        public static SentryCapture Start(
            string environmentName = "Production",
            Action<IServiceCollection>? configureServices = null)
        {
            var breadcrumbs = new List<Breadcrumb>();
            var events = new List<SentryEvent>();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = environmentName,
            });
            builder.AddOrbitObservability();
            configureServices?.Invoke(builder.Services);
            builder.Services.PostConfigure<SentryAspNetCoreOptions>(options =>
            {
                options.Dsn = "https://key@localhost/1";
                options.Transport = Substitute.For<Sentry.Extensibility.ITransport>();
                options.SetBeforeBreadcrumb(breadcrumb =>
                {
                    breadcrumbs.Add(breadcrumb);
                    return null;
                });
                options.SetBeforeSend((sentryEvent, hint) =>
                {
                    if (SentryEventScrubber.Scrub(sentryEvent, hint) is { } reported)
                        events.Add(reported);
                    return null;
                });
            });

            return new SentryCapture(builder.Build(), breadcrumbs, events);
        }

        public void Dispose() => ((IDisposable)_app).Dispose();
    }
}
