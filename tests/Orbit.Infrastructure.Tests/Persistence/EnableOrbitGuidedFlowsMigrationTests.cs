using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Migrations;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Persistence;

public sealed class EnableOrbitGuidedFlowsMigrationTests
{
    private const string MigrationId = "20261129234430_EnableOrbitGuidedFlowsFlag";

    [Fact]
    public void Model_SeedsOrbitGuidedFlowsEnabledAndMatchesSnapshot()
    {
        using var context = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);
        var model = context.GetService<IDesignTimeModel>().Model;

        var seed = model.FindEntityType(typeof(AppFeatureFlag))!.GetSeedData()
            .Single(flag => Equals(flag[nameof(AppFeatureFlag.Key)], "orbit_guided_flows"));
        seed[nameof(AppFeatureFlag.Enabled)].Should().Be(true);
        seed[nameof(AppFeatureFlag.PlanRequirement)].Should().BeNull();
        seed[nameof(AppFeatureFlag.UpdatedAtUtc)].Should().Be(new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc));
        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public void UpAndDown_PassRollingAndLockGatesAndEmitExpectedPostgresSql()
    {
        var migration = new EnableOrbitGuidedFlowsFlag { ActiveProvider = "Npgsql.EntityFrameworkCore.PostgreSQL" };
        var policy = new MigrationLockPolicy("20261101210800_PersistServerConversations", "applied in production before this gate", []);

        RollingMigrationGate.Check(MigrationId, migration.UpOperations).Should().BeEmpty();
        MigrationLockGate.Check(MigrationId, migration.UpOperations, policy).Should().BeEmpty();
        MigrationLockGate.Check(MigrationId, migration.DownOperations, policy).Should().BeEmpty();

        using var context = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);
        var model = context.GetService<IDesignTimeModel>().Model;
        var generator = context.GetService<IMigrationsSqlGenerator>();

        var upSql = string.Join("\n", generator.Generate(migration.UpOperations, model).Select(command => command.CommandText));
        upSql.Should().Contain("SET LOCAL lock_timeout = '5s';");
        upSql.Should().Contain("UPDATE \"AppFeatureFlags\" SET \"Enabled\" = TRUE, \"UpdatedAtUtc\" = TIMESTAMPTZ '2026-11-29T00:00:00Z'");
        upSql.Should().Contain("WHERE \"Key\" = 'orbit_guided_flows';");

        var downSql = string.Join("\n", generator.Generate(migration.DownOperations, model).Select(command => command.CommandText));
        downSql.Should().Contain("SET LOCAL lock_timeout = '5s';");
        downSql.Should().Contain("UPDATE \"AppFeatureFlags\" SET \"Enabled\" = FALSE, \"UpdatedAtUtc\" = TIMESTAMPTZ '2026-11-12T00:00:00Z'");
        downSql.Should().Contain("WHERE \"Key\" = 'orbit_guided_flows';");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeededModel_GetConfig_ReturnsOrbitGuidedFlowsEnabledForEveryAccount(bool pro)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var account = User.Create("Account", $"guided-flows-{pro}@example.com").Value;
        account.StartTrial(DateTime.UtcNow.AddDays(-1));
        if (pro)
            account.GrantLifetimePro();
        context.Users.Add(account);
        await context.SaveChangesAsync();

        var flag = await ReadFlagFromGetConfigAsync(context, account.Id, "orbit_guided_flows");
        flag.GetProperty("enabled").GetBoolean().Should().BeTrue();
        flag.GetProperty("planRequirement").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Migration_EnablesDisabledAndAlreadyEnabledRowsAndDownRestoresDisabledState()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var freeAccount = User.Create("Free", "free-migration@example.com").Value;
        freeAccount.StartTrial(DateTime.UtcNow.AddDays(-1));
        var proAccount = User.Create("Pro", "pro-migration@example.com").Value;
        proAccount.GrantLifetimePro();
        context.Users.AddRange(freeAccount, proAccount);
        await context.SaveChangesAsync();

        await context.Database.ExecuteSqlRawAsync(
            """UPDATE "AppFeatureFlags" SET "Enabled" = 0, "UpdatedAtUtc" = '2026-11-12 00:00:00' WHERE "Key" = 'orbit_guided_flows';""");
        context.ChangeTracker.Clear();
        (await ReadFlagFromGetConfigAsync(context, freeAccount.Id, "orbit_guided_flows"))
            .GetProperty("enabled").GetBoolean().Should().BeFalse();

        var migration = new EnableOrbitGuidedFlowsFlag { ActiveProvider = "Microsoft.EntityFrameworkCore.Sqlite" };
        var model = context.GetService<IDesignTimeModel>().Model;
        var generator = context.GetService<IMigrationsSqlGenerator>();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            foreach (var command in generator.Generate(migration.UpOperations.OfType<UpdateDataOperation>().ToList(), model))
                await context.Database.ExecuteSqlRawAsync(command.CommandText);

            context.ChangeTracker.Clear();
            foreach (var account in new[] { freeAccount, proAccount })
            {
                var guided = await ReadFlagFromGetConfigAsync(context, account.Id, "orbit_guided_flows");
                guided.GetProperty("enabled").GetBoolean().Should().BeTrue();
                guided.GetProperty("planRequirement").ValueKind.Should().Be(JsonValueKind.Null);
            }

            (await ReadFlagFromGetConfigAsync(context, freeAccount.Id, "phrase_reader_ai_disabled"))
                .GetProperty("enabled").GetBoolean().Should().BeFalse();
        }

        foreach (var command in generator.Generate(migration.DownOperations.OfType<UpdateDataOperation>().ToList(), model))
            await context.Database.ExecuteSqlRawAsync(command.CommandText);

        context.ChangeTracker.Clear();
        var restored = await context.AppFeatureFlags.AsNoTracking().SingleAsync(flag => flag.Key == "orbit_guided_flows");
        restored.Enabled.Should().BeFalse();
        restored.PlanRequirement.Should().BeNull();
        restored.UpdatedAtUtc.Should().Be(new DateTime(2026, 11, 12, 0, 0, 0, DateTimeKind.Utc));
        (await ReadFlagFromGetConfigAsync(context, freeAccount.Id, "orbit_guided_flows"))
            .GetProperty("enabled").GetBoolean().Should().BeFalse();
    }

    [PostgresFact]
    public Task PostgresMigrate_UpAndDown_TogglesOnlyOrbitGuidedFlows() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var account = User.Create("Staging Smoke", "staging-smoke@example.com").Value;
        account.StartTrial(DateTime.UtcNow.AddDays(-1));
        db.Users.Add(account);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await ReadFlagFromGetConfigAsync(db, account.Id, "orbit_guided_flows"))
            .GetProperty("enabled").GetBoolean().Should().BeFalse();

        await db.GetService<IMigrator>().MigrateAsync();
        db.ChangeTracker.Clear();

        (await ReadFlagFromGetConfigAsync(db, account.Id, "orbit_guided_flows"))
            .GetProperty("enabled").GetBoolean().Should().BeTrue();
        (await ReadFlagFromGetConfigAsync(db, account.Id, "phrase_reader_ai_disabled"))
            .GetProperty("enabled").GetBoolean().Should().BeFalse();

        await db.GetService<IMigrator>().MigrateAsync("20261112193505_AddPhraseReaderAndMascotMotion");
        db.ChangeTracker.Clear();

        (await ReadFlagFromGetConfigAsync(db, account.Id, "orbit_guided_flows"))
            .GetProperty("enabled").GetBoolean().Should().BeFalse();
    }, "20261112193505_AddPhraseReaderAndMascotMotion");

    private static async Task<JsonElement> ReadFlagFromGetConfigAsync(OrbitDbContext context, Guid userId, string key)
    {
        var configService = Substitute.For<IAppConfigService>();
        configService.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<string, string>());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var featureFlags = new FeatureFlagService(
            context,
            cache,
            Substitute.For<IHostEnvironment>(),
            new ConfigurationBuilder().Build());
        var controller = new ConfigController(configService, featureFlags, Substitute.For<ILogger<ConfigController>>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"))
                }
            }
        };

        var result = (OkObjectResult)await controller.GetConfig(CancellationToken.None);
        var payload = JsonSerializer.SerializeToElement(result.Value, JsonSerializerOptions.Web);
        return payload.GetProperty("features").GetProperty(key).Clone();
    }
}
