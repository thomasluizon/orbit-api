using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Http;
using Microsoft.Extensions.Logging;
using FluentAssertions;
using NSubstitute;
using Orbit.Domain.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Services;

public sealed partial class PushNotificationServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly OrbitDbContext _dbContext;
    private readonly VapidSettings _vapidSettings;
    private readonly string _receiverP256dh;
    private readonly string _receiverAuth;
    private readonly Guid _userId = Guid.NewGuid();

    public PushNotificationServiceTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<OrbitDbContext>()
            .UseSqlite(_connection)
            .Options;

        _dbContext = new SqliteCompatOrbitDbContext(options);
        _dbContext.Database.EnsureCreated();

        var user = User.Create("Push Tester", "push@useorbit.org").Value;
        typeof(User).GetProperty("Id")!.SetValue(user, _userId);
        _dbContext.Users.Add(user);
        _dbContext.SaveChanges();

        var (publicKey, privateKey) = GenerateVapidKeyPair();
        _vapidSettings = new VapidSettings
        {
            PublicKey = publicKey,
            PrivateKey = privateKey,
            Subject = "mailto:push-tests@useorbit.org"
        };

        (_receiverP256dh, _receiverAuth) = GenerateReceiverKeys();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private PushNotificationService CreateService(StubHttpMessageHandler handler) =>
        new(_dbContext, Options.Create(_vapidSettings), NullLogger<PushNotificationService>.Instance, new HttpClient(handler), Substitute.For<IApnsPushSender>(), Substitute.For<IWnsPushSender>());

    private async Task<PushSubscription> SeedWebPushSubscription(string endpoint)
    {
        var sub = PushSubscription.Create(_userId, endpoint, _receiverP256dh, _receiverAuth).Value;
        _dbContext.PushSubscriptions.Add(sub);
        await _dbContext.SaveChangesAsync();
        return sub;
    }

    [Fact]
    public async Task Apns_MissingConfiguration_IsQuietAndFcmStillDelivers()
    {
        _dbContext.PushSubscriptions.AddRange(
            PushSubscription.Create(_userId, "fcm-device-token", "fcm", "auth").Value,
            PushSubscription.Create(_userId, "apns-device-token", "apns", "auth").Value);
        await _dbContext.SaveChangesAsync();
        var fcmHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"name\":\"projects/test-project/messages/test-message\"}")
        });
        var app = FirebaseApp.Create(new AppOptions
        {
            Credential = GoogleCredential.FromAccessToken("test-access-token"),
            ProjectId = "test-project",
            HttpClientFactory = new FcmHttpClientFactory(fcmHandler)
        });
        try
        {
            var apnsLogger = Substitute.For<ILogger<ApnsPushSender>>();
            using var sender = new ApnsPushSender(new HttpClient(), Options.Create(new ApnsSettings()), apnsLogger, TimeProvider.System);
            var service = new PushNotificationService(_dbContext, Options.Create(_vapidSettings),
                NullLogger<PushNotificationService>.Instance, new HttpClient(), sender, Substitute.For<IWnsPushSender>());
            (await service.TrySendToUserAsync(_userId, "Title", "Body", "/today")).Should().BeTrue();
            fcmHandler.CallCount.Should().Be(1);
            apnsLogger.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == "Log" && (LogLevel)call.GetArguments()[0]! >= LogLevel.Warning);
            (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(2);
        }
        finally { app.Delete(); }
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone, 0)]
    [InlineData(HttpStatusCode.NotFound, 0)]
    [InlineData(HttpStatusCode.Forbidden, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 1)]
    public async Task Wns_Response_PrunesOnlyGoneChannels(HttpStatusCode status, int remaining)
    {
        const string endpoint = "https://dm3p.notify.windows.com/?token=channel";
        _dbContext.PushSubscriptions.Add(PushSubscription.Create(_userId, endpoint, "wns", "wns", deviceId: Guid.NewGuid()).Value);
        await _dbContext.SaveChangesAsync();
        var handler = new StubHttpMessageHandler(request => request.RequestUri!.Host == "login.microsoftonline.com"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"test-token\",\"expires_in\":3599}") }
            : new HttpResponseMessage(status));
        using var sender = new WnsPushSender(new HttpClient(handler), Options.Create(new WnsSettings
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            ClientId = "22222222-2222-2222-2222-222222222222",
            ClientSecret = "secret"
        }), NullLogger<WnsPushSender>.Instance, TimeProvider.System);
        var service = new PushNotificationService(_dbContext, Options.Create(_vapidSettings),
            NullLogger<PushNotificationService>.Instance, new HttpClient(), Substitute.For<IApnsPushSender>(), sender);
        (await service.TrySendToUserAsync(_userId, "Title", "Body", "/")).Should().BeFalse();
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(remaining);
    }

    [Theory]
    [InlineData("org.useorbit.desktop", false)]
    [InlineData("org.useorbit.desktop.staging", true)]
    public async Task DesktopTransports_PreserveWebPushContent_ForBothLocalesAndAllDestinations(string desktopTopic, bool sandbox)
    {
        _dbContext.PushSubscriptions.AddRange(
            PushSubscription.Create(_userId, "ios-token", "apns", "apns").Value,
            PushSubscription.Create(_userId, "mac-token", "apns", "apns", desktopTopic).Value,
            PushSubscription.Create(_userId, "https://dm3p.notify.windows.com/?token=channel", "wns", "wns", deviceId: Guid.NewGuid()).Value);
        await _dbContext.SaveChangesAsync();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var apnsPayloads = new System.Collections.Concurrent.ConcurrentBag<string>();
        var topics = new System.Collections.Concurrent.ConcurrentBag<string>();
        var handler = new StubHttpMessageHandler(request =>
        {
            request.RequestUri!.Host.Should().Be(sandbox ? "api.sandbox.push.apple.com" : "api.push.apple.com");
            topics.Add(request.Headers.GetValues("apns-topic").Single());
            apnsPayloads.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var apns = new ApnsPushSender(new HttpClient(handler), Options.Create(new ApnsSettings
        {
            KeyId = "KEY",
            TeamId = "TEAM",
            PrivateKey = key.ExportPkcs8PrivateKeyPem(),
            Topic = "org.useorbit.app",
            DesktopTopic = desktopTopic,
            UseSandbox = sandbox
        }), NullLogger<ApnsPushSender>.Instance, TimeProvider.System);
        var wns = Substitute.For<IWnsPushSender>();
        wns.SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(WnsDeliveryOutcome.Delivered);
        var service = new PushNotificationService(_dbContext, Options.Create(_vapidSettings),
            NullLogger<PushNotificationService>.Instance, new HttpClient(), apns, wns);
        foreach (var locale in new[] { "en", "pt-BR" })
        {
            var goal = Goal.Create(_userId, "Ler 📚", 10, "books").Value;
            var contents = new[]
            {
                PeriodCloseNotificationService.BuildNotification(9, locale),
                StreakFreezeAutoActivationService.BuildNotification(12, locale),
                (goal.Title, GoalDeadlineNotificationService.FormatDeadlineBody(goal, 3, 1, locale)),
                ("Orbit", locale == "en" ? "Time to read 📚" : "Hora de ler 📚"),
                (new string('a', 300) + "\n", new string('é', 500) + "\t")
            };
            foreach (var (title, body) in contents)
                foreach (var url in new string?[] { null, "/", "/progress", "/chat", "/profile", "/calendar-sync", "/calendar-sync?mode=review", "/progress?wrapped=month&year=2026&month=9" })
                {
                    apnsPayloads.Clear();
                    topics.Clear();
                    wns.ClearReceivedCalls();
                    (await service.TrySendToUserAsync(_userId, title, body, url)).Should().BeTrue();
                    var safeTitle = PushNotificationService.SanitizeForDelivery(title, PushNotificationService.MaxTitleBytes);
                    var safeBody = PushNotificationService.SanitizeForDelivery(body, PushNotificationService.MaxBodyBytes);
                    var webPayload = PushNotificationService.CreateWebPushPayload(safeTitle, safeBody, url);
                    await wns.Received(1).SendAsync("https://dm3p.notify.windows.com/?token=channel", webPayload, Arg.Any<CancellationToken>());
                    topics.Should().BeEquivalentTo(new[] { "org.useorbit.app", desktopTopic });
                    apnsPayloads.Should().HaveCount(2);
                    foreach (var payload in apnsPayloads)
                    {
                        using var document = JsonDocument.Parse(payload);
                        var alert = document.RootElement.GetProperty("aps").GetProperty("alert");
                        alert.GetProperty("title").GetString().Should().Be(safeTitle);
                        alert.GetProperty("body").GetString().Should().Be(safeBody);
                        document.RootElement.GetProperty("body").GetProperty("url").GetString().Should().Be(url);
                    }
                }
        }
    }

    [Fact]
    public async Task Apns_ExplicitTopicOutsideConfiguredEnvironment_IsInert()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("No send expected"));
        using var sender = new ApnsPushSender(new HttpClient(handler), Options.Create(new ApnsSettings
        {
            KeyId = "KEY",
            TeamId = "TEAM",
            PrivateKey = key.ExportPkcs8PrivateKeyPem(),
            Topic = "org.useorbit.app",
            DesktopTopic = "org.useorbit.desktop"
        }), NullLogger<ApnsPushSender>.Instance, TimeProvider.System);
        (await sender.SendAsync("token", "Title", "Body", null, default, "org.useorbit.desktop.staging"))
            .Should().Be(ApnsDeliveryOutcome.Retained);
        handler.CallCount.Should().Be(0);
    }

    private sealed class FcmHttpClientFactory(HttpMessageHandler handler) : Google.Apis.Http.HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => handler;
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone, "Unregistered", 0)]
    [InlineData(HttpStatusCode.BadRequest, "BadDeviceToken", 0)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable", 1)]
    [InlineData(HttpStatusCode.TooManyRequests, "TooManyRequests", 1)]
    public async Task Apns_Response_RemovesOnlyStaleTokens(HttpStatusCode status, string reason, int remaining)
    {
        _dbContext.PushSubscriptions.Add(PushSubscription.Create(_userId, "device-token", "apns", "auth").Value);
        await _dbContext.SaveChangesAsync();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { reason }))
        });
        using var sender = new ApnsPushSender(new HttpClient(handler), Options.Create(new ApnsSettings
        {
            KeyId = "KEY",
            TeamId = "TEAM",
            Topic = "org.useorbit.app",
            PrivateKey = key.ExportPkcs8PrivateKeyPem()
        }), NullLogger<ApnsPushSender>.Instance, TimeProvider.System);
        var service = new PushNotificationService(_dbContext, Options.Create(_vapidSettings),
            NullLogger<PushNotificationService>.Instance, new HttpClient(), sender, Substitute.For<IWnsPushSender>());

        (await service.TrySendToUserAsync(_userId, "Title", "Body", "/today")).Should().BeFalse();
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(remaining);
    }

    private static HttpResponseMessage ApnsAnswer(HttpStatusCode status, string? reason = null) => new(status)
    {
        Content = new StringContent(reason is null ? "" : JsonSerializer.Serialize(new { reason }))
    };

    private async Task<(int Remaining, List<string> Hosts, bool Delivered)> SendApnsWithFallbackAsync(bool fallback, Func<string, HttpResponseMessage> answer, bool useSandbox = false)
    {
        _dbContext.PushSubscriptions.Add(PushSubscription.Create(_userId, "device-token", "apns", "auth").Value);
        await _dbContext.SaveChangesAsync();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var hosts = new List<string>();
        var handler = new StubHttpMessageHandler(request =>
        {
            hosts.Add(request.RequestUri!.Host);
            return answer(request.RequestUri.Host);
        });
        using var sender = new ApnsPushSender(new HttpClient(handler), Options.Create(new ApnsSettings
        {
            KeyId = "KEY",
            TeamId = "TEAM",
            Topic = "org.useorbit.app",
            PrivateKey = key.ExportPkcs8PrivateKeyPem(),
            UseSandbox = useSandbox,
            SandboxFallback = fallback
        }), NullLogger<ApnsPushSender>.Instance, TimeProvider.System);
        var service = new PushNotificationService(_dbContext, Options.Create(_vapidSettings),
            NullLogger<PushNotificationService>.Instance, new HttpClient(), sender, Substitute.For<IWnsPushSender>());
        var delivered = await service.TrySendToUserAsync(_userId, "Title", "Body", "/today");
        return (await _dbContext.PushSubscriptions.CountAsync(), hosts, delivered);
    }

    [Fact]
    public async Task Apns_SandboxFallback_BadDeviceTokenFromProduction_SendsOnceToSandboxAndKeepsRow()
    {
        var result = await SendApnsWithFallbackAsync(true, host => host == "api.push.apple.com"
            ? ApnsAnswer(HttpStatusCode.BadRequest, "BadDeviceToken")
            : ApnsAnswer(HttpStatusCode.OK));

        result.Hosts.Should().Equal("api.push.apple.com", "api.sandbox.push.apple.com");
        result.Delivered.Should().BeTrue();
        result.Remaining.Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "BadDeviceToken")]
    [InlineData(HttpStatusCode.Gone, "Unregistered")]
    public async Task Apns_SandboxFallback_RefusalByBothHosts_MarksTokenStale(HttpStatusCode sandboxStatus, string sandboxReason)
    {
        var result = await SendApnsWithFallbackAsync(true, host => host == "api.push.apple.com"
            ? ApnsAnswer(HttpStatusCode.BadRequest, "BadDeviceToken")
            : ApnsAnswer(sandboxStatus, sandboxReason));

        result.Hosts.Should().Equal("api.push.apple.com", "api.sandbox.push.apple.com");
        result.Remaining.Should().Be(0);
    }

    [Fact]
    public async Task Apns_SandboxFallback_SandboxFailureThatIsNotARefusal_KeepsRow()
    {
        var result = await SendApnsWithFallbackAsync(true, host => host == "api.push.apple.com"
            ? ApnsAnswer(HttpStatusCode.BadRequest, "BadDeviceToken")
            : ApnsAnswer(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable"));

        result.Remaining.Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, null)]
    [InlineData(HttpStatusCode.Gone, "Unregistered")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable")]
    public async Task Apns_SandboxFallback_ProductionAnswerOtherThanBadDeviceToken_NeverReachesSandbox(HttpStatusCode status, string? reason)
    {
        var result = await SendApnsWithFallbackAsync(true, _ => ApnsAnswer(status, reason));

        result.Hosts.Should().Equal("api.push.apple.com");
    }

    [Fact]
    public async Task Apns_SandboxFallbackOff_BadDeviceTokenFromProduction_RemovesRowWithoutSandboxSend()
    {
        var result = await SendApnsWithFallbackAsync(false, _ => ApnsAnswer(HttpStatusCode.BadRequest, "BadDeviceToken"));

        result.Hosts.Should().Equal("api.push.apple.com");
        result.Remaining.Should().Be(0);
    }

    [Fact]
    public async Task Apns_SandboxFallback_WithSandboxHostConfigured_DoesNotRetry()
    {
        var result = await SendApnsWithFallbackAsync(true, _ => ApnsAnswer(HttpStatusCode.BadRequest, "BadDeviceToken"), useSandbox: true);

        result.Hosts.Should().Equal("api.sandbox.push.apple.com");
        result.Remaining.Should().Be(0);
    }

    [Fact]
    public async Task Apns_PayloadAndToken_AreCompatibleAndReused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var tokens = new List<string>();
        var handler = new StubHttpMessageHandler(request =>
        {
            request.Version.Should().Be(HttpVersion.Version20);
            request.Headers.GetValues("apns-topic").Single().Should().Be("org.useorbit.app");
            request.Headers.GetValues("apns-push-type").Single().Should().Be("alert");
            tokens.Add(request.Headers.Authorization!.Parameter!);
            using var payload = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            payload.RootElement.GetProperty("aps").GetProperty("alert").GetProperty("title").GetString().Should().Be("Title");
            payload.RootElement.GetProperty("aps").GetProperty("alert").GetProperty("body").GetString().Should().Be("Body");
            payload.RootElement.GetProperty("aps").GetProperty("sound").GetString().Should().Be("default");
            payload.RootElement.GetProperty("body").GetProperty("url").GetString().Should().Be("/today");
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var sender = new ApnsPushSender(new HttpClient(handler), Options.Create(new ApnsSettings
        {
            KeyId = "KEY",
            TeamId = "TEAM",
            Topic = "org.useorbit.app",
            PrivateKey = key.ExportPkcs8PrivateKeyPem()
        }), NullLogger<ApnsPushSender>.Instance, TimeProvider.System);
        for (var i = 0; i < 2; i++)
            (await sender.SendAsync("device-token", "Title", "Body", "/today", default)).Should().Be(ApnsDeliveryOutcome.Delivered);
        tokens[0].Should().Be(tokens[1]);
        var parts = tokens[0].Split('.');
        byte[] Decode(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));
        key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Decode(parts[2]), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation).Should().BeTrue();
    }

    [Fact]
    public async Task Apns_MissingConfiguration_DoesNotUseNetwork()
    {
        var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("Network must stay unused"));
        using var sender = new ApnsPushSender(new HttpClient(handler), Options.Create(new ApnsSettings()),
            NullLogger<ApnsPushSender>.Instance, TimeProvider.System);
        (await sender.SendAsync("token", "Title", "Body", null, default)).Should().Be(ApnsDeliveryOutcome.Retained);
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task SendToUserAsync_NoSubscriptions_DoesNothing()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        var service = CreateService(handler);

        var delivered = await service.TrySendToUserAsync(Guid.NewGuid(), "Title", "Body");

        delivered.Should().BeFalse();
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task SendToUserAsync_FcmSubscriptionAndFirebaseNotInitialized_KeepsSubscription()
    {
        var fcmSub = PushSubscription.Create(_userId, "fcm-device-token", PushSubscription.FcmSentinel, "auth").Value;
        _dbContext.PushSubscriptions.Add(fcmSub);
        await _dbContext.SaveChangesAsync();

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        var service = CreateService(handler);

        var delivered = await service.TrySendToUserAsync(_userId, "Title", "Body");

        delivered.Should().BeFalse();
        handler.CallCount.Should().Be(0);
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("https://example.com/push")]
    [InlineData("https://fcm.googleapis.com.example.com/push")]
    [InlineData("https://web.push.apple.com.example.com/push")]
    [InlineData("https://cloud.notify.windows.com.example.com/push")]
    [InlineData("https://127.0.0.1/push")]
    [InlineData("http://fcm.googleapis.com/push")]
    public async Task SendToUserAsync_UnsupportedStoredEndpoint_SkipsDeliveryAndKeepsSubscription(string endpoint)
    {
        var subscription = await SeedWebPushSubscription("https://fcm.googleapis.com/fcm/send/legacy");
        _dbContext.Entry(subscription).Property(s => s.Endpoint).CurrentValue = endpoint;
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        var service = CreateService(handler);

        var delivered = await service.TrySendToUserAsync(_userId, "Title", "Body");

        delivered.Should().BeFalse();
        handler.CallCount.Should().Be(0);
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(1);
    }

    /// <summary>
    /// Sources: https://web.dev/articles/codelab-notifications-push-server,
    /// https://mozilla-services.github.io/autopush-rs/http.html,
    /// https://github.com/andreinwald/webpush-ios-example#subscription-and-saving-token, and
    /// WNS: https://learn.microsoft.com/en-us/windows/apps/develop/notifications/push-notifications/wns-overview; Edge: https://learn.microsoft.com/en-us/answers/questions/5593523/why-notifications-fail-in-azure-notification-hub-a.
    /// </summary>
    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/cpqAgzGzkzQ:APA9...")]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v1/...")]
    [InlineData("https://web.push.apple.com/QGuQyavXutnMH...")]
    [InlineData("https://cloud.notify.windows.com/?token=test-channel")]
    [InlineData("https://wns2-sg2p.notify.windows.com/w/?token=...")]
    public async Task SendToUserAsync_WebPushDelivered_KeepsSubscription(string endpoint)
    {
        await SeedWebPushSubscription(endpoint);

        var handler = new StubHttpMessageHandler(request =>
        {
            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.Should().Be(new Uri(endpoint));
            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        var service = CreateService(handler);

        var delivered = await service.TrySendToUserAsync(_userId, "Title", "Body", "/habits");

        delivered.Should().BeTrue();
        handler.CallCount.Should().Be(1);
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task SendToUserAsync_MixedSupportedAndUnsupportedStoredEndpoints_SendsOnlyToProvider()
    {
        const string supportedEndpoint = "https://fcm.googleapis.com/fcm/send/live";
        var legacy = await SeedWebPushSubscription("https://fcm.googleapis.com/fcm/send/legacy");
        _dbContext.Entry(legacy).Property(s => s.Endpoint).CurrentValue = "https://example.com/push";
        await _dbContext.SaveChangesAsync();
        await SeedWebPushSubscription(supportedEndpoint);
        _dbContext.ChangeTracker.Clear();
        var destinations = new List<Uri>();
        var handler = new StubHttpMessageHandler(request =>
        {
            destinations.Add(request.RequestUri!);
            return new HttpResponseMessage(HttpStatusCode.Created);
        });

        var delivered = await CreateService(handler).TrySendToUserAsync(_userId, "Title", "Body");

        delivered.Should().BeTrue();
        destinations.Should().ContainSingle().Which.Should().Be(new Uri(supportedEndpoint));
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(2);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.SeeOther)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task SendToUserAsync_RedirectResponse_DoesNotRetryOrReportDelivery(HttpStatusCode status)
    {
        await SeedWebPushSubscription("https://fcm.googleapis.com/fcm/send/redirect");
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(status)
        {
            Headers = { Location = new Uri("https://example.com/redirected") }
        });

        var delivered = await CreateService(handler).TrySendToUserAsync(_userId, "Title", "Body");

        delivered.Should().BeFalse();
        handler.CallCount.Should().Be(1);
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task SendToUserAsync_WebPushSubscriptionDead_PrunesSubscription(HttpStatusCode deadStatus)
    {
        await SeedWebPushSubscription("https://fcm.googleapis.com/sub/dead");

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(deadStatus));
        var service = CreateService(handler);

        var delivered = await service.TrySendToUserAsync(_userId, "Title", "Body");

        delivered.Should().BeFalse();
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SendToUserAsync_WebPushTransientFailure_KeepsSubscriptionAndDoesNotThrow()
    {
        await SeedWebPushSubscription("https://fcm.googleapis.com/sub/flaky");

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var service = CreateService(handler);

        var delivered = await service.TrySendToUserAsync(_userId, "Title", "Body");

        delivered.Should().BeFalse();
        handler.CallCount.Should().Be(3);
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task SendToUserAsync_MixedLiveAndDeadWebPush_PrunesOnlyDeadSubscription()
    {
        const string liveEndpoint = "https://fcm.googleapis.com/sub/keep";
        const string deadEndpoint = "https://fcm.googleapis.com/sub/drop";
        await SeedWebPushSubscription(liveEndpoint);
        await SeedWebPushSubscription(deadEndpoint);

        var handler = new StubHttpMessageHandler(request =>
            request.RequestUri!.AbsoluteUri == deadEndpoint
                ? new HttpResponseMessage(HttpStatusCode.Gone)
                : new HttpResponseMessage(HttpStatusCode.Created));
        var service = CreateService(handler);

        var delivered = await service.TrySendToUserAsync(_userId, "Title", "Body");

        delivered.Should().BeTrue();
        var remaining = await _dbContext.PushSubscriptions.Select(s => s.Endpoint).ToListAsync();
        remaining.Should().ContainSingle().Which.Should().Be(liveEndpoint);
    }

    [Fact]
    public async Task SendToUserAsync_WebPushTransientThenSuccess_RetriesAndKeepsSubscription()
    {
        await SeedWebPushSubscription("https://fcm.googleapis.com/sub/retry");

        var calls = 0;
        var handler = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(calls++ == 0 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created));
        var service = CreateService(handler);

        await service.SendToUserAsync(_userId, "Title", "Body");

        handler.CallCount.Should().Be(2);
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task SendToUserAsync_WebPushTransportError_DoesNotRetryAndKeepsSubscription()
    {
        await SeedWebPushSubscription("https://fcm.googleapis.com/sub/transport");

        var calls = 0;
        var handler = new StubHttpMessageHandler(_ => calls++ == 0
            ? throw new HttpRequestException("connection reset")
            : new HttpResponseMessage(HttpStatusCode.Created));
        var service = CreateService(handler);

        await service.SendToUserAsync(_userId, "Title", "Body");

        handler.CallCount.Should().Be(1);
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task SendToUserAsync_WebPushSubscriptionGone_MarksStaleWithoutRetry()
    {
        await SeedWebPushSubscription("https://fcm.googleapis.com/sub/gone");

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Gone));
        var service = CreateService(handler);

        await service.SendToUserAsync(_userId, "Title", "Body");

        handler.CallCount.Should().Be(1);
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SendToUserAsync_WebPushNonTransientStatus_DoesNotRetryOrPruneSubscription()
    {
        await SeedWebPushSubscription("https://fcm.googleapis.com/sub/rejected");

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest));
        var service = CreateService(handler);

        await service.SendToUserAsync(_userId, "Title", "Body");

        handler.CallCount.Should().Be(1);
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task SendToUserAsync_HostileOverlongContent_DeliversPayloadUnderPlatformLimit()
    {
        await SeedWebPushSubscription("https://fcm.googleapis.com/sub/hostile");

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        var service = CreateService(handler);

        var hostileTitle = "Alert" + (char)0 + (char)27 + (char)127 + new string('A', 5_000);
        var hostileBody = "Body" + (char)10 + (char)13 + (char)9 + new string('B', 20_000);

        await service.SendToUserAsync(_userId, hostileTitle, hostileBody, "/habits");

        handler.CallCount.Should().Be(1);
        handler.LastRequestContentLength.Should().BeLessThanOrEqualTo(4096);
        (await _dbContext.PushSubscriptions.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(MessagingErrorCode.InvalidArgument)]
    [InlineData(MessagingErrorCode.QuotaExceeded)]
    [InlineData(MessagingErrorCode.ThirdPartyAuthError)]
    [InlineData(MessagingErrorCode.Internal)]
    [InlineData(MessagingErrorCode.Unavailable)]
    [InlineData(null)]
    public void IsStaleFcmError_RateLimitAuthAndTransientErrors_KeepsSubscription(MessagingErrorCode? code) =>
        PushNotificationService.IsStaleFcmError(code).Should().BeFalse();

    [Theory]
    [InlineData(MessagingErrorCode.Unregistered)]
    [InlineData(MessagingErrorCode.SenderIdMismatch)]
    public void IsStaleFcmError_PermanentlyInvalidTokens_PrunesSubscription(MessagingErrorCode code) =>
        PushNotificationService.IsStaleFcmError(code).Should().BeTrue();

    [Fact]
    public void CreateFcmMessage_NullUrl_OmitsDestination()
    {
        var message = PushNotificationService.CreateFcmMessage("device-token", "Title", "Body", null);

        message.Token.Should().Be("device-token");
        message.Notification.Title.Should().Be("Title");
        message.Notification.Body.Should().Be("Body");
        message.Data.Should().BeEmpty();
    }

    [Fact]
    public void CreateFcmMessage_RealUrl_PreservesEveryField()
    {
        var message = PushNotificationService.CreateFcmMessage("device-token", "Title", "Body", "/progress");

        message.Token.Should().Be("device-token");
        message.Notification.Title.Should().Be("Title");
        message.Notification.Body.Should().Be("Body");
        message.Data.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>("url", "/progress"));
    }

    [Fact]
    public void CreateWebPushPayload_NullUrl_OmitsDestination()
    {
        using var payload = JsonDocument.Parse(PushNotificationService.CreateWebPushPayload("Title", "Body", null));

        payload.RootElement.EnumerateObject().Should().HaveCount(2);
        payload.RootElement.GetProperty("title").GetString().Should().Be("Title");
        payload.RootElement.GetProperty("body").GetString().Should().Be("Body");
        payload.RootElement.TryGetProperty("url", out _).Should().BeFalse();
    }

    [Fact]
    public void CreateWebPushPayload_RealUrl_PreservesEveryField()
    {
        using var payload = JsonDocument.Parse(PushNotificationService.CreateWebPushPayload("Title", "Body", "/progress"));

        payload.RootElement.EnumerateObject().Should().HaveCount(3);
        payload.RootElement.GetProperty("title").GetString().Should().Be("Title");
        payload.RootElement.GetProperty("body").GetString().Should().Be("Body");
        payload.RootElement.GetProperty("url").GetString().Should().Be("/progress");
    }

    [Fact]
    public void SanitizeForDelivery_StripsControlCharacters()
    {
        var controlChars = new[] { 0, 7, 9, 10, 13, 27, 127, 133 };
        var input = "Hello" + string.Concat(controlChars.Select(c => (char)c)) + "World";

        var result = PushNotificationService.SanitizeForDelivery(input, PushNotificationService.MaxBodyBytes);

        result.Should().Be("HelloWorld");
    }

    [Fact]
    public void SanitizeForDelivery_TruncatesOverlongContentToByteBudget()
    {
        var input = new string('a', 5_000);

        var result = PushNotificationService.SanitizeForDelivery(input, PushNotificationService.MaxTitleBytes);

        result.Length.Should().Be(PushNotificationService.MaxTitleBytes);
        Encoding.UTF8.GetByteCount(result).Should().Be(PushNotificationService.MaxTitleBytes);
    }

    [Fact]
    public void SanitizeForDelivery_NeverSplitsMultiByteRuneAtBoundary()
    {
        var input = string.Concat(Enumerable.Repeat("\U0001F600", 10));

        var result = PushNotificationService.SanitizeForDelivery(input, 10);

        Encoding.UTF8.GetByteCount(result).Should().Be(8);
        result.Should().Be("\U0001F600\U0001F600");
        result.Should().NotContain("�");
    }

    [Fact]
    public void SanitizeForDelivery_PreservesValidContentUnchanged()
    {
        const string input = "Great job! You kept your streak \U0001F525 café";

        var result = PushNotificationService.SanitizeForDelivery(input, PushNotificationService.MaxBodyBytes);

        result.Should().Be(input);
    }

    [Fact]
    public void SanitizeForDelivery_EmptyString_ReturnsEmpty()
    {
        PushNotificationService.SanitizeForDelivery(string.Empty, PushNotificationService.MaxBodyBytes)
            .Should().BeEmpty();
    }

    private static (string PublicKey, string PrivateKey) GenerateVapidKeyPair()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(true);
        return (Base64UrlEncode(UncompressedPoint(parameters)), Base64UrlEncode(LeftPad(parameters.D!, 32)));
    }

    private static (string P256dh, string Auth) GenerateReceiverKeys()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p256dh = Base64UrlEncode(UncompressedPoint(key.ExportParameters(false)));
        var auth = Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
        return (p256dh, auth);
    }

    private static byte[] UncompressedPoint(ECParameters parameters)
    {
        var buffer = new byte[65];
        buffer[0] = 0x04;
        LeftPad(parameters.Q.X!, 32).CopyTo(buffer, 1);
        LeftPad(parameters.Q.Y!, 32).CopyTo(buffer, 33);
        return buffer;
    }

    private static byte[] LeftPad(byte[] bytes, int size)
    {
        if (bytes.Length == size) return bytes;
        var padded = new byte[size];
        bytes.CopyTo(padded, size - bytes.Length);
        return padded;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public long? LastRequestContentLength { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            if (request.Content is not null)
                LastRequestContentLength = request.Content.ReadAsByteArrayAsync(cancellationToken).GetAwaiter().GetResult().LongLength;
            return Task.FromResult(responder(request));
        }
    }

    private sealed class SqliteCompatOrbitDbContext(DbContextOptions<OrbitDbContext> options)
        : OrbitDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    var defaultSql = property.GetDefaultValueSql();
                    if (defaultSql is not null && defaultSql.Contains("::", StringComparison.Ordinal))
                        property.SetDefaultValueSql(null);
                }

                foreach (var index in entityType.GetIndexes())
                    index.SetFilter(null);
            }
        }
    }
}
