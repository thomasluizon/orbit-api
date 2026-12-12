using Asp.Versioning;
using Orbit.Api.Mcp;
using ModelContextProtocol.Protocol;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json.Nodes;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Orbit.Api.Mcp.Tools;
using Orbit.Api.Middleware;
using Orbit.Api.OpenApi;
using Orbit.Api.Serialization;
using Orbit.Application.Common;
using Orbit.Application.Chat;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Services;

namespace Orbit.Api.Extensions;

public static partial class ServiceCollectionExtensions
{
    private static string RequireConfigValue(WebApplicationBuilder builder, string key)
    {
        var value = builder.Configuration[key];
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Configuration key '{key}' is missing or empty.");
        return value;
    }

    internal static void AddEmailAndStorageServices(WebApplicationBuilder builder, TimeSpan httpTimeout)
    {
        if (!BuildTimeDocumentGeneration.IsActive)
        {
            foreach (var key in new[]
            {
                "Storage:S3:Bucket", "Storage:S3:PublicBaseUrl", "Storage:S3:Region",
                "Storage:S3:AccessKeyId", "Storage:S3:SecretAccessKey",
            })
            {
                RequireConfigValue(builder, key);
            }
        }

        builder.Services.Configure<S3StorageSettings>(
            builder.Configuration.GetSection(S3StorageSettings.SectionName));
        builder.Services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client(
            new BasicAWSCredentials(
                RequireConfigValue(builder, "Storage:S3:AccessKeyId"),
                RequireConfigValue(builder, "Storage:S3:SecretAccessKey")),
            RegionEndpoint.GetBySystemName(RequireConfigValue(builder, "Storage:S3:Region"))));
        builder.Services.AddScoped<S3ObjectStorageService>();
        builder.Services.AddScoped<IObjectStorageReadService>(serviceProvider =>
            serviceProvider.GetRequiredService<S3ObjectStorageService>());
        builder.Services.AddScoped<IObjectStorageDeletionService>(serviceProvider =>
            serviceProvider.GetRequiredService<S3ObjectStorageService>());
        builder.Services.AddScoped<IObjectStorageService>(serviceProvider =>
            serviceProvider.GetRequiredService<S3ObjectStorageService>());

        if (!BuildTimeDocumentGeneration.IsActive)
        {
            foreach (var key in new[]
            {
                "Ses:AccessKeyId", "Ses:SecretAccessKey", "Ses:Region", "Ses:FromEmail",
                "Ses:SupportEmail", "Ses:MarketingFromEmail", "Ses:TransactionalConfigurationSet",
                "Ses:MarketingConfigurationSet", "Ses:TopicArn",
            })
            {
                RequireConfigValue(builder, key);
            }
        }

        var ses = builder.Configuration.GetSection(SesSettings.SectionName).Get<SesSettings>()
            ?? new SesSettings();
        builder.Services.Configure<SesSettings>(builder.Configuration.GetSection(SesSettings.SectionName));
        builder.Services.AddSingleton<Amazon.SimpleEmailV2.IAmazonSimpleEmailServiceV2>(_ =>
            new Amazon.SimpleEmailV2.AmazonSimpleEmailServiceV2Client(
                new BasicAWSCredentials(ses.AccessKeyId, ses.SecretAccessKey),
                new Amazon.SimpleEmailV2.AmazonSimpleEmailServiceV2Config
                { RegionEndpoint = RegionEndpoint.GetBySystemName(ses.Region), Timeout = TimeSpan.FromSeconds(30) }));
        builder.Services.AddScoped<IEmailService, SesEmailService>();
        builder.Services.AddHttpClient("SnsCertificate", client => client.Timeout = httpTimeout).ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddHttpClient("SnsConfirmation", client => client.Timeout = httpTimeout).ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddScoped<SnsMessageVerifier>();
        builder.Services.AddScoped<ISesEventProcessor, SesEventProcessor>();

        builder.Services.Configure<WaitlistSettings>(
            builder.Configuration.GetSection(WaitlistSettings.SectionName));
        AddBotProtection(builder, httpTimeout);
        AddOnboardingServices(builder);
        builder.Services.Configure<MarketingSettings>(
            builder.Configuration.GetSection(MarketingSettings.SectionName));
        builder.Services.AddSingleton<IWaitlistConfirmationTokenService, WaitlistConfirmationTokenService>();
        builder.Services.AddSingleton<IMarketingUnsubscribeTokenService, MarketingUnsubscribeTokenService>();
        builder.Services.AddScoped<IMarketingContactsService, DatabaseMarketingContactsService>();
        builder.Services.AddScoped<Orbit.Application.Marketing.Jobs.ILegacyMarketingBroadcastPageStore,
            Orbit.Infrastructure.Persistence.LegacyMarketingBroadcastPageStore>();
    }

    internal static void AddBotProtection(WebApplicationBuilder builder, TimeSpan httpTimeout)
    {
        var settings = builder.Configuration.GetSection(BotProtectionSettings.SectionName).Get<BotProtectionSettings>()
            ?? new BotProtectionSettings();
        if (settings.Enabled && string.IsNullOrWhiteSpace(settings.SecretKey))
            throw new InvalidOperationException("BotProtection:Enabled is true but BotProtection:SecretKey is not configured.");

        if (settings.Enabled && (settings.AllowedHostnames.Length == 0
            || settings.AllowedHostnames.Any(string.IsNullOrWhiteSpace)))
            throw new InvalidOperationException("BotProtection:Enabled is true but BotProtection:AllowedHostnames is empty.");

        builder.Services.Configure<BotProtectionSettings>(
            builder.Configuration.GetSection(BotProtectionSettings.SectionName));
        builder.Services.AddHttpClient(TurnstileVerificationService.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://challenges.cloudflare.com/");
            client.Timeout = httpTimeout;
        });
        builder.Services.AddScoped<ITurnstileVerificationService, TurnstileVerificationService>();
    }

    private static void AddStripeBilling(WebApplicationBuilder builder, TimeSpan httpTimeout)
    {
        builder.Services.Configure<StripeSettings>(
            builder.Configuration.GetSection(StripeSettings.SectionName));
        var stripeKey = builder.Configuration.GetSection(StripeSettings.SectionName).Get<StripeSettings>()?.SecretKey;
        Stripe.StripeConfiguration.MaxNetworkRetries = 2;
        if (!string.IsNullOrEmpty(stripeKey))
        {
            Stripe.StripeConfiguration.ApiKey = stripeKey;
            var stripeHttpClient = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = httpTimeout,
            };
            Stripe.StripeConfiguration.StripeClient = new Stripe.StripeClient(
                stripeKey,
                httpClient: new Stripe.SystemNetHttpClient(stripeHttpClient, Stripe.StripeConfiguration.MaxNetworkRetries));
        }

        builder.Services.AddSingleton<Stripe.CustomerService>();
        builder.Services.AddSingleton<Stripe.Checkout.SessionService>();
        builder.Services.AddSingleton<Stripe.BillingPortal.SessionService>();
        builder.Services.AddSingleton<Stripe.SubscriptionService>();
        builder.Services.AddSingleton<Stripe.InvoiceService>();
        builder.Services.AddSingleton<Stripe.PriceService>();
        builder.Services.AddSingleton<Stripe.CouponService>();
        builder.Services.AddSingleton<Stripe.WebhookEndpointService>();
        builder.Services.AddSingleton<Orbit.Infrastructure.Services.StripeWebhookVersionHealthCheck>();
        builder.Services.AddHealthChecks()
            .AddCheck<Orbit.Infrastructure.Services.StripeWebhookVersionHealthCheck>(
                WebApplicationExtensions.StripeHealthCheckName, tags: [WebApplicationExtensions.StripeHealthTag]);
        builder.Services.AddSingleton<Orbit.Infrastructure.Services.StripeServiceClients>();
        builder.Services.AddScoped<Orbit.Application.Common.IBillingService, Orbit.Infrastructure.Services.StripeBillingService>();
        builder.Services.AddScoped<Orbit.Application.Subscriptions.Services.IPriceResolver, Orbit.Application.Subscriptions.Services.PriceResolver>();
    }

    private static void AddAppleIntegrations(WebApplicationBuilder builder, TimeSpan httpTimeout)
    {
        builder.Services.Configure<AppleSignInSettings>(builder.Configuration.GetSection(AppleSignInSettings.SectionName));
        builder.Services.AddHttpClient("AppleIdentity", client => client.Timeout = httpTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton<IAppleIdentityService>(sp => new AppleIdentityService(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("AppleIdentity"),
            sp.GetRequiredService<IOptions<AppleSignInSettings>>(), sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddScoped<Orbit.Application.Auth.Commands.AppleSignInFlow>();
        builder.Services.AddScoped<Orbit.Application.Auth.Services.AppleAuthorizationFlow>();
        builder.Services.Configure<AppStoreSettings>(builder.Configuration.GetSection(AppStoreSettings.SectionName));
        builder.Services.AddSingleton<AppStoreJwsVerifier>();
        builder.Services.AddHttpClient<IAppStoreService, AppStoreService>(client => client.Timeout = httpTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    }

    private static void AddGooglePlayBilling(WebApplicationBuilder builder, TimeSpan httpTimeout)
    {
        builder.Services.Configure<GooglePlaySettings>(
            builder.Configuration.GetSection(GooglePlaySettings.SectionName));
        builder.Services.AddSingleton(sp =>
        {
            var googlePlaySettings = sp.GetRequiredService<IOptions<GooglePlaySettings>>().Value;
            var credential = Google.Apis.Auth.OAuth2.CredentialFactory
                .FromJson<Google.Apis.Auth.OAuth2.ServiceAccountCredential>(googlePlaySettings.ServiceAccountJson)
                .ToGoogleCredential()
                .CreateScoped(Google.Apis.AndroidPublisher.v3.AndroidPublisherService.Scope.Androidpublisher);
            var service = new Google.Apis.AndroidPublisher.v3.AndroidPublisherService(
                new Google.Apis.Services.BaseClientService.Initializer
                {
                    HttpClientInitializer = credential,
                    ApplicationName = "Orbit",
                });
            service.HttpClient.Timeout = httpTimeout;
            return service;
        });
        builder.Services.AddScoped<Orbit.Application.Common.IPlayBillingService, Orbit.Infrastructure.Services.GooglePlayBillingService>();
        builder.Services.AddSingleton<Orbit.Application.Common.IPlayPushTokenValidator, Orbit.Infrastructure.Services.GooglePlayPushTokenValidator>();
        builder.Services.AddScoped<Orbit.Application.Subscriptions.Services.IPlayReferralCouponConsumer, Orbit.Application.Subscriptions.Services.PlayReferralCouponConsumer>();
    }

    internal static void AddPushAndReferralServices(WebApplicationBuilder builder, TimeSpan httpTimeout)
    {
        builder.Services.Configure<WnsSettings>(builder.Configuration.GetSection(WnsSettings.SectionName));
        builder.Services.AddHttpClient("Wns", client => client.Timeout = httpTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton<IWnsPushSender>(sp => new WnsPushSender(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("Wns"),
            sp.GetRequiredService<IOptions<WnsSettings>>(),
            sp.GetRequiredService<ILogger<WnsPushSender>>(), TimeProvider.System));
        builder.Services.Configure<ApnsSettings>(builder.Configuration.GetSection(ApnsSettings.SectionName));
        builder.Services.AddHttpClient("Apns", client => client.Timeout = httpTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                EnableMultipleHttp2Connections = false,
                MaxConnectionsPerServer = 1
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        builder.Services.AddSingleton<IApnsPushSender>(sp => new ApnsPushSender(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("Apns"),
            sp.GetRequiredService<IOptions<ApnsSettings>>(),
            sp.GetRequiredService<ILogger<ApnsPushSender>>(), TimeProvider.System));
        builder.Services.Configure<VapidSettings>(
            builder.Configuration.GetSection(VapidSettings.SectionName));
        builder.Services.AddSingleton<IReminderActionTokenService, ReminderActionTokenService>();
        builder.Services.Configure<PushDeliverySettings>(builder.Configuration.GetSection(PushDeliverySettings.SectionName));
        builder.Services.AddHttpClient<IPushNotificationService, PushNotificationService>()
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddScoped<IReferralRewardService, StripeCouponRewardService>();
        builder.Services.AddScoped<Orbit.Application.Referrals.Commands.ReferralRepositories>(sp =>
            new Orbit.Application.Referrals.Commands.ReferralRepositories(
                sp.GetRequiredService<IGenericRepository<Orbit.Domain.Entities.User>>(),
                sp.GetRequiredService<IGenericRepository<Orbit.Domain.Entities.Referral>>(),
                sp.GetRequiredService<IGenericRepository<Orbit.Domain.Entities.Habit>>(),
                sp.GetRequiredService<IGenericRepository<Orbit.Domain.Entities.HabitLog>>(),
                sp.GetRequiredService<IGenericRepository<Orbit.Domain.Entities.Notification>>()));
    }

    private static void AddOrbitDistributedCache(WebApplicationBuilder builder)
    {
        var redisSettings = builder.Configuration.GetSection(RedisCacheSettings.SectionName).Get<RedisCacheSettings>()
            ?? new RedisCacheSettings();

        if (!redisSettings.Enabled)
        {
            builder.Services.AddDistributedMemoryCache();
            return;
        }

        if (string.IsNullOrWhiteSpace(redisSettings.ConnectionString))
            throw new InvalidOperationException(
                $"{RedisCacheSettings.SectionName}:Enabled is true but {RedisCacheSettings.SectionName}:ConnectionString is not configured.");

        builder.Services.AddStackExchangeRedisCache(options =>
        {
            options.Configuration = redisSettings.ConnectionString;
            options.InstanceName = redisSettings.InstanceName;
        });
    }

    internal static void AddCorsPolicies(WebApplicationBuilder builder)
    {
        var firstPartyOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
            ?? ["http://localhost:3000"];
        var thirdPartyOrigins = builder.Configuration.GetSection("Cors:ThirdPartyOrigins").Get<string[]>()
            ?? [];
        var landingOrigins = builder.Configuration.GetSection("Cors:LandingOrigins").Get<string[]>()
            ?? [];
        var onboardingOrigins = builder.Configuration.GetSection("OnboardingSecurity:AllowedOrigins").Get<string[]>() ?? [];
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("Onboarding", policy => policy.WithOrigins(onboardingOrigins)
                .WithHeaders("Content-Type", "api-version", "X-Orbit-Install-Id")
                .WithExposedHeaders("X-Orbit-Install-Id")
                .WithMethods("POST", "OPTIONS"));
            options.AddDefaultPolicy(policy =>
            {
                policy.WithOrigins(firstPartyOrigins)
                      .WithHeaders("Authorization", "Content-Type", "api-version", "Mcp-Session-Id", "Last-Event-ID", "X-Orbit-Event-Origin", "Idempotency-Key")
                      .WithExposedHeaders("api-supported-versions", "api-deprecated-versions")
                      .WithMethods("GET", "POST", "PUT", "DELETE", "PATCH", "OPTIONS")
                      .AllowCredentials();
            });
            if (thirdPartyOrigins.Length > 0)
            {
                options.AddPolicy("ThirdParty", policy =>
                {
                    policy.WithOrigins(thirdPartyOrigins)
                          .WithHeaders("Authorization", "Content-Type", "api-version", "Mcp-Session-Id")
                          .WithExposedHeaders("api-supported-versions", "api-deprecated-versions")
                          .WithMethods("GET", "POST", "PUT", "DELETE", "PATCH", "OPTIONS");
                });
            }
            if (landingOrigins.Length > 0)
            {
                options.AddPolicy("Landing", policy =>
                {
                    policy.WithOrigins(landingOrigins)
                          .WithHeaders("Content-Type", "api-version")
                          .WithExposedHeaders("api-supported-versions", "api-deprecated-versions")
                          .WithMethods("POST", "OPTIONS");
                });
            }
        });
    }

    internal static void AddCookieAndKestrelLimits(WebApplicationBuilder builder)
    {
        builder.Services.Configure<CookiePolicyOptions>(options =>
        {
            options.HttpOnly = Microsoft.AspNetCore.CookiePolicy.HttpOnlyPolicy.Always;
            options.Secure = CookieSecurePolicy.Always;
            options.MinimumSameSitePolicy = SameSiteMode.Strict;
            options.OnAppendCookie = context =>
            {
                if (Orbit.Api.Controllers.OAuthController.IsBrowserBindingCookie(context.CookieName, context.CookieOptions))
                    context.CookieOptions.SameSite = SameSiteMode.Lax;
            };
        });

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = 10 * 1024 * 1024;
        });
    }

    internal static void AddMcpToolServer(WebApplicationBuilder builder)
    {
        builder.Services.AddMcpServer(options => options.ServerInfo = new Implementation
        {
            Name = "Orbit.Api",
            Version = typeof(ServiceCollectionExtensions).Assembly.GetName().Version?.ToString() ?? "1.0.0",
            Title = "Orbit",
            Description = "Manage your Orbit habits, goals and progress.",
            WebsiteUrl = "https://useorbit.org",
            Icons =
                [
                    new Icon { Source = "https://api.useorbit.org/orbit-icon-512.png", MimeType = "image/png", Sizes = ["512x512"] },
                    new Icon { Source = "https://api.useorbit.org/favicon.svg", MimeType = "image/svg+xml", Sizes = ["any"] }
                ]
        })
            .WithHttpTransport(options => options.Stateless = false)
            .WithTools<AgentTools>()
            .WithTools<HabitTools>()
            .WithTools<TagTools>()
            .WithTools<GoalTools>()
            .WithTools<ProfileTools>()
            .WithTools<GamificationTools>()
            .WithTools<NotificationTools>()
            .WithTools<RecordPageTools>()
            .WithTools<SubscriptionTools>()
            .WithTools<CalendarTools>()
            .WithTools<NotionTools>()
            .WithTools<AccountTools>()
            .WithTools<ApiKeyTools>()
            .WithTools<SupportTools>()
            .WithTools<ChecklistTemplateTools>()
            .WithTools<FeatureTools>()
            .WithTools<FeatureFlagTools>()
            .WithFeatureFlagAccess()
            .WithRequiredArgumentCheck();
    }

    internal static void AddApiPipeline(WebApplicationBuilder builder)
    {
        AddResponseCompression(builder);

        builder.Services.AddScoped<IRequestLanguageResolver, RequestLanguageResolver>();

        builder.Services.AddControllers(options =>
            {
                options.Filters.Add<LocalizedErrorResultFilter>();
            })
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.Converters.Add(new ScheduledReminderWhenInputConverter());
                options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            });

        builder.Services.AddExceptionHandler<ValidationExceptionHandler>();
        builder.Services.AddExceptionHandler<ConcurrencyExceptionHandler>();
        builder.Services.AddExceptionHandler<UnhandledExceptionHandler>();
        builder.Services.AddProblemDetails(options =>
        {
            options.CustomizeProblemDetails = ctx =>
            {
                ctx.ProblemDetails.Extensions.Remove("exception");
                ctx.ProblemDetails.Detail = null;
            };
        });

        builder.Services.AddApiVersioning(options =>
            {
                options.ApiVersionReader = new HeaderApiVersionReader("api-version");
                options.AssumeDefaultVersionWhenUnspecified = true;
                options.DefaultApiVersion = new ApiVersion(1, 0);
                options.ReportApiVersions = true;
                options.UnsupportedApiVersionStatusCode = StatusCodes.Status400BadRequest;
            })
            .AddMvc()
            .AddApiExplorer(options => options.GroupNameFormat = "'v'VVV");

        foreach (var artifact in OpenApiArtifact.All)
            builder.Services.AddOpenApi(artifact.DocumentName, options => ConfigureOrbitOpenApi(options, artifact));
    }

    private static void ConfigureOrbitOpenApi(Microsoft.AspNetCore.OpenApi.OpenApiOptions options, OpenApiArtifact artifact)
    {
        options.CreateSchemaReferenceId = PublishedSchemaNames.ReferenceId;
        options.AddDocumentTransformer<BearerSecuritySchemeTransformer>();
        options.AddDocumentTransformer<QuestionBlockDocumentTransformer>();
        var group = "v" + artifact.HttpVersion.Split('.')[0];
        options.ShouldInclude = description => description.GroupName is null || description.GroupName == group;
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Version = artifact.HttpVersion;
            if (artifact.Revision != "r1")
                document.Info.Description = $"Documentation revision {artifact.Id} for HTTP API {artifact.HttpVersion}. Select this artifact with a full producer commit; request version selection is unchanged.";
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.ActionDescriptor is ControllerActionDescriptor action &&
                action.MethodInfo.IsDefined(typeof(ObsoleteAttribute), false))
                operation.Deprecated = true;
            return Task.CompletedTask;
        });
        options.AddSchemaTransformer((schema, context, _) => ConfigureOrbitSchema(schema, context, artifact.Revision == "r1"));
        if (artifact.Revision != "r1")
            options.AddSchemaTransformer<HabitEnumSchemaTransformer>();
    }

    private static Task ConfigureOrbitSchema(OpenApiSchema schema,
        Microsoft.AspNetCore.OpenApi.OpenApiSchemaTransformerContext context, bool legacyRevision)
    {
        var type = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;
        if (type == typeof(Orbit.Application.Chat.ReadBlockCard))
            schema.Discriminator = null;
        if (type == typeof(AiQuestion) && schema.Properties?["type"] is OpenApiSchema questionType)
            questionType.Enum = new[] { "singleChoice", "multipleChoice", "scale", "slider", "yesNo" }
                .Select(value => (JsonNode)JsonValue.Create(value)).ToList();
        if (context.JsonPropertyInfo?.AttributeProvider is PropertyInfo pendingProperty
            && pendingProperty.DeclaringType == typeof(PendingOperationItem)
            && pendingProperty.Name == nameof(PendingOperationItem.FieldOptions))
            schema.Description = "Only present for a required unresolved parent choice. Options contain exactly the matching parent habits and No parent; resolved or root items omit this field.";
        if (type == typeof(HabitSchedule))
        {
            schema.Type = JsonSchemaType.String;
            schema.Enum = Enum.GetNames(type).Select(name => (JsonNode)JsonValue.Create(name)).ToList();
        }
        if (type == typeof(ScheduledReminderWhen) && legacyRevision)
            schema.Description = "MVC responses emit SameDay or DayBefore. MVC inputs also accept same_day and day_before, case-insensitive enum names and numeric enum forms. Reminder validation still applies. This component's enum retains the domain snake_case annotation and does not describe MVC response casing.";
        if (context.JsonPropertyInfo?.AttributeProvider is PropertyInfo property
            && property.DeclaringType == typeof(ToolResultMessageParams) && property.PropertyType == typeof(int?))
        {
            schema.Type = JsonSchemaType.Integer | JsonSchemaType.Null;
            schema.Pattern = null;
        }
        if (type.IsDefined(typeof(ObsoleteAttribute), false)
            || context.JsonPropertyInfo?.AttributeProvider?.IsDefined(typeof(ObsoleteAttribute), false) == true)
            schema.Deprecated = true;
        return Task.CompletedTask;
    }

    private static void AddResponseCompression(WebApplicationBuilder builder)
    {
        builder.Services.AddResponseCompression(options =>
        {
            // EnableForHttps is required because Render terminates TLS upstream (X-Forwarded-Proto=https), so compression would otherwise never apply; BREACH is not a concern here as responses are parameterized JSON with no attacker-reflected secrets: https://learn.microsoft.com/aspnet/core/performance/response-compression
            options.EnableForHttps = true;
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
            options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
                ["application/json", "application/problem+json"]);
        });

        builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
        builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
    }

    private static void InitializeFirebase(ConfigurationManager configuration)
    {
        var delivery = configuration.GetSection(PushDeliverySettings.SectionName).Get<PushDeliverySettings>() ?? new();
        var firebaseCredJson = configuration["Firebase:CredentialsJson"];
        if (!string.IsNullOrEmpty(firebaseCredJson))
        {
            FirebaseAdmin.FirebaseApp.Create(new FirebaseAdmin.AppOptions
            {
                Credential = Google.Apis.Auth.OAuth2.CredentialFactory
                    .FromJson<Google.Apis.Auth.OAuth2.ServiceAccountCredential>(firebaseCredJson)
                    .ToGoogleCredential(),
                HttpClientFactory = new FcmDeliveryHttpClientFactory(delivery)
            });
            return;
        }

        var firebaseCredPath = configuration["Firebase:CredentialsPath"];
        if (!string.IsNullOrEmpty(firebaseCredPath) && File.Exists(firebaseCredPath))
        {
            FirebaseAdmin.FirebaseApp.Create(new FirebaseAdmin.AppOptions
            {
                Credential = Google.Apis.Auth.OAuth2.CredentialFactory
                    .FromFile<Google.Apis.Auth.OAuth2.ServiceAccountCredential>(firebaseCredPath)
                    .ToGoogleCredential(),
                HttpClientFactory = new FcmDeliveryHttpClientFactory(delivery)
            });
        }
    }
}
