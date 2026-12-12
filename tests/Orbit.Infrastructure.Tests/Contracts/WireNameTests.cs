using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using ModelContextProtocol.Server;
using Orbit.Application.Common;
using Orbit.Application.Profile.Models;
using Orbit.Application.Profile.Queries;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Migrations;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.AI;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Contracts;

/// <summary>
/// Pins every name that an installed client, a stored row or an alert reads by its exact text.
/// A rename of an internal identifier must leave each of these values as it is.
/// </summary>
public class WireNameTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static string[] JsonNames<T>() where T : class
    {
        using var document = JsonSerializer.SerializeToDocument((T)RuntimeHelpers.GetUninitializedObject(typeof(T)), Web);
        return document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();
    }

    [Fact]
    public void ProfileResponse_KeepsTheTwoLegacyJsonNames()
    {
        JsonNames<ProfileResponse>().Should().Contain("hasTriedAstra").And.Contain("proactiveAstraEnabled");
    }

    [Fact]
    public void ExportedSettings_KeepsEveryJsonName()
    {
        JsonNames<ExportedSettings>().Should().BeEquivalentTo(
            "timeZone", "language", "weekStartDay", "themePreference", "colorScheme", "aiSummaryEnabled",
            "proactiveAstraEnabled", "uses24HourClock", "storedProactiveAstraEnabled", "mascotMotionEnabled");
    }

    [Fact]
    public void EfModel_KeepsTheTableAndColumnNames()
    {
        using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);

        var blocks = db.Model.GetEntityTypes().Single(entity => entity.ClrType.Name == "IssuedAiBlock");
        blocks.GetTableName().Should().Be("IssuedAiBlocks");
        var users = db.Model.FindEntityType(typeof(User))!;
        var table = StoreObjectIdentifier.Table("Users", users.GetSchema());
        var columns = users.GetProperties().Select(property => property.GetColumnName(table)).ToArray();
        columns.Should().Contain(["ProactiveAstraEnabled", "HasTriedAstra", "ProactiveAiEnabled", "HasTriedAi"]);
        var blockTable = StoreObjectIdentifier.Table("IssuedAiBlocks", blocks.GetSchema());
        blocks.GetProperties().Select(property => property.GetColumnName(blockTable)).Should().BeEquivalentTo(
            "Id", "UserId", "Form", "DefinitionJson", "CreatedAtUtc", "ExpiresAtUtc", "AnsweredAtUtc",
            "InvalidatedAtUtc", "AnswerJson", "ResponseJson", "CommittedResponseJson", "ReservedAllowanceDate");
    }

    [Fact]
    public void Routes_KeepTheProactivePathsAndTheProfilePath()
    {
        var controllers = typeof(Orbit.Api.Controllers.ChatController).Assembly.GetTypes();
        var proactive = controllers.Single(type => type.Name == "ProactiveAiController");
        proactive.GetCustomAttribute<Microsoft.AspNetCore.Mvc.RouteAttribute>()!.Template.Should().Be("api/ai/proactive");
        proactive.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(method => method.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>())
            .Select(attribute => attribute.HttpMethods.Single() + " " + attribute.Template)
            .Should().BeEquivalentTo("GET current", "GET {id:guid}", "POST {id:guid}/opened", "POST {id:guid}/acted");
        typeof(Orbit.Api.Controllers.ProfileController).GetMethods()
            .SelectMany(method => method.GetCustomAttributes<Microsoft.AspNetCore.Mvc.HttpPutAttribute>())
            .Select(attribute => attribute.Template).Should().Contain("proactive-astra");
    }

    [Fact]
    public void ErrorCodes_KeepTheSixteenBlockStrings()
    {
        ConstantValues(typeof(ErrorCodes), "ASTRA_BLOCK_").Should().BeEquivalentTo(
            "ASTRA_BLOCK_ID_REQUIRED", "ASTRA_BLOCK_SELECTION_REQUIRED", "ASTRA_BLOCK_INVALID_SELECTION",
            "ASTRA_BLOCK_FREE_TEXT_TOO_LONG", "ASTRA_BLOCK_UNKNOWN_SELECTION", "ASTRA_BLOCK_SINGLE_SELECTION",
            "ASTRA_BLOCK_EMPTY_SELECTION", "ASTRA_BLOCK_FREE_TEXT_DISABLED", "ASTRA_BLOCK_EMPTY_ANSWER",
            "ASTRA_BLOCK_PREVIEW_UNAVAILABLE", "ASTRA_BLOCK_INVALID_JSON", "ASTRA_BLOCK_INVALID_DEFINITION",
            "ASTRA_BLOCK_NOT_FOUND", "ASTRA_BLOCK_INVALIDATED", "ASTRA_BLOCK_EXPIRED", "ASTRA_BLOCK_ANSWERED");
    }

    [Fact]
    public void FeatureFlagKeys_KeepTheLegacyFlagValues()
    {
        ConstantValues(typeof(FeatureFlagKeys), "astra_").Should().BeEquivalentTo(
            "astra_eval_trace", "astra_eval_unmetered", "astra_block_first", "astra_conversation_recording",
            "astra_ask_blocks_disabled", "astra_proactive_engine_disabled", "astra_crisis_resources_disabled",
            "astra_change_preview_disabled", "astra_tool_steps_disabled", "astra_parts_disabled",
            "astra_follow_ups_disabled", "astra_period_blocks_disabled", "astra_goal_projections_disabled",
            "astra_status_blocks_disabled", "astra_record_lists_disabled", "astra_account_rows_disabled");
        ConstantValues(typeof(FeatureFlagKeys), "orbit_").Should().Equal("orbit_guided_flows");
        ConstantValues(typeof(FeatureFlagKeys), "ai_").Should().Equal("ai_change_plan");
        ConstantValues(typeof(FeatureFlagKeys), "phrase_").Should().Equal("phrase_reader_ai_disabled");
    }

    [Fact]
    public void ToolNames_EqualTheSnapshotAndHoldTheProactiveTool()
    {
        using var snapshot = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "Contracts", "tool-names.json")));
        var expectedChat = snapshot.RootElement.GetProperty("chat").EnumerateArray().Select(name => name.GetString()!).ToArray();
        var expectedMcp = snapshot.RootElement.GetProperty("mcp").EnumerateArray().Select(name => name.GetString()!).ToArray();

        var chat = AiInputBudgetTests.RegisteredTools().Select(tool => tool.Name).ToArray();
        var mcp = typeof(Orbit.Api.Controllers.ChatController).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>().ToArray();

        chat.Should().BeEquivalentTo(expectedChat).And.HaveCount(71).And.Contain("set_proactive_astra");
        mcp.Should().BeEquivalentTo(expectedMcp).And.HaveCount(94).And.Contain("set_proactive_astra");
    }

    /// <summary>
    /// A component schema name and a tag name are wire names: each <c>$ref</c> and each generated client reads them.
    /// The fixture lists every published name; a pull request that publishes a new one adds it there.
    /// </summary>
    [Theory]
    [InlineData("openapi.json")]
    [InlineData("openapi_v2.json")]
    [InlineData("openapi_v1-r2.json")]
    [InlineData("openapi_v2-r2.json")]
    public void OpenApiDocuments_KeepEveryPublishedSchemaAndTagName(string file)
    {
        using var snapshot = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "Contracts", "openapi-names.json")));
        var pinned = snapshot.RootElement.GetProperty(file);
        using var document = JsonDocument.Parse(File.ReadAllText(Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "../../../../..", "src/Orbit.Api", file))));

        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas")
            .EnumerateObject().Select(schema => schema.Name).ToArray();
        var tags = document.RootElement.GetProperty("tags").EnumerateArray()
            .Select(tag => tag.GetProperty("name").GetString()!).ToArray();

        schemas.Should().Contain(Strings(pinned.GetProperty("schemas")),
            "an internal rename must keep each published component schema name");
        tags.Should().Contain(Strings(pinned.GetProperty("tags")),
            "an internal rename must keep each published tag name");
    }

    private const string Flags = """
        SELECT concat_ws(',', "ProactiveAstraEnabled", "ProactiveAiEnabled", "HasTriedAstra", "HasTriedAi") AS "Value"
        FROM "Users" WHERE "Email" = {0}
        """;

    [Fact]
    public void ExpandAiNames_NeedsNoDeploymentBarrier()
    {
        foreach (var migration in new Migration[] { new ExpandAiNames(), new BackfillAiNames() })
        {
            migration.ActiveProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";
            RollingMigrationGate.Check(migration.GetType().Name, migration.UpOperations).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task AuthUserStoreAndLaterSaves_StoreEachRenamedValueInBothColumns()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var candidate = User.Create("New", "person@example.com").Value;
        candidate.SetProactiveAiEnabled(false);
        candidate.MarkAiUsed();
        var columns = database.Context.Database.SqlQueryRaw<string>("""
            SELECT "ProactiveAstraEnabled" || ',' || "ProactiveAiEnabled" || ',' || "HasTriedAstra" || ',' || "HasTriedAi" AS "Value"
            FROM "Users"
            """);

        var user = await new AuthUserStore(database.Context).UpsertAsync(candidate, CancellationToken.None);
        (await columns.ToListAsync()).Should().Equal("0,0,1,1");
        user.SetProactiveAiEnabled(true);
        user.ResetAccount();
        await database.Context.SaveChangesAsync();
        (await columns.ToListAsync()).Should().Equal("1,1,0,0");
    }

    [PostgresFact]
    public Task ExpandAiNames_CopiesStoredValuesAndDownLeavesTheOldObjects() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var user = await AddWriter(db);
        user.SetProactiveAiEnabled(false);
        user.MarkAiUsed();
        db.IssuedAiBlocks.Add(IssuedAiBlock.Create(user.Id, new("choice", "When?", [new("a", "First"), new("b", "Second")], [])));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""INSERT INTO "AppConfigs" ("Key", "Value") VALUES ('AstraGroundingEnforce', 'true')""");
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync("20261211164317_AddPendingClarificationClientContext");
        (await Scalar(db, """
            SELECT concat_ws(',', "ProactiveAstraEnabled", "HasTriedAstra",
                (SELECT COUNT(*) FROM "IssuedAstraBlocks"), to_regclass('"IssuedAiBlocks"') IS NULL,
                (SELECT string_agg(tgname, ' ') FROM pg_trigger WHERE tgrelid = '"Users"'::regclass AND NOT tgisinternal)) AS "Value"
            FROM "Users"
            """)).Should().Be("f,t,1,t,NormalizeProactiveAstraEnabledOnWrite");

        await migrator.MigrateAsync();
        (await Scalar(db, Flags, user.Email)).Should().Be("f,f,t,t");
        (await Scalar(db, """SELECT COUNT(*)::text AS "Value" FROM "IssuedAiBlocks" JOIN "IssuedAstraBlocks" USING ("Id", "DefinitionJson")"""))
            .Should().Be("1");
        (await Scalar(db, """SELECT "Value" FROM "AppConfigs" WHERE "Key" = {0}""", AppConfigKeys.AiGroundingEnforce)).Should().Be("true");
    });

    [PostgresFact]
    public Task ExpandAiNames_PreviousAndCurrentWritesReachBothNames() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var user = await AddWriter(db);
        await db.Database.ExecuteSqlRawAsync("""UPDATE "Users" SET "ProactiveAstraEnabled" = FALSE, "HasTriedAstra" = TRUE""");
        (await Scalar(db, Flags, user.Email)).Should().Be("f,f,t,t");
        await db.Database.ExecuteSqlRawAsync("""UPDATE "Users" SET "ProactiveAiEnabled" = TRUE, "HasTriedAi" = FALSE""");
        (await Scalar(db, Flags, user.Email)).Should().Be("f,t,t,f");
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "Users" SET "ProactiveAstraEnabled" = TRUE, "ProactiveAiEnabled" = FALSE, "HasTriedAstra" = FALSE, "HasTriedAi" = TRUE
            """);
        (await Scalar(db, Flags, user.Email)).Should().Be("t,f,f,t");
        await InsertCopy(db, "previous@example.com", """{"ProactiveAstraEnabled": false, "ProactiveAiEnabled": true, "HasTriedAstra": true, "HasTriedAi": false}""");
        (await Scalar(db, Flags, "previous@example.com")).Should().Be("f,f,t,t");
        await InsertCopy(db, "unset@example.com", """{"ProactiveAstraEnabled": true, "ProactiveAiEnabled": null}""");
        (await Scalar(db, Flags, "unset@example.com")).Should().StartWith("t,t,");

        foreach (var (source, target) in new[] { ("IssuedAstraBlocks", "IssuedAiBlocks"), ("IssuedAiBlocks", "IssuedAstraBlocks") })
        {
            var id = Guid.NewGuid();
            var insert = "INSERT INTO \"" + source + "\" (\"Id\", \"UserId\", \"Form\", \"DefinitionJson\", \"CreatedAtUtc\", \"ExpiresAtUtc\") "
                + "VALUES ({0}, {1}, 'choice', '[]', now(), now())";
            var copy = "SELECT \"Form\" AS \"Value\" FROM \"" + target + "\" WHERE \"Id\" = {0}";
            await db.Database.ExecuteSqlRawAsync(insert, id, user.Id);
            (await Scalar(db, copy, id)).Should().Be("choice");
            var update = "UPDATE \"" + source + "\" SET \"Form\" = 'pickList' WHERE \"Id\" = {0}";
            await db.Database.ExecuteSqlRawAsync(update, id);
            (await Scalar(db, copy, id)).Should().Be("pickList");
            var delete = "DELETE FROM \"" + source + "\" WHERE \"Id\" = {0}";
            await db.Database.ExecuteSqlRawAsync(delete, id);
            (await Scalar(db, copy, id)).Should().BeNull();
        }
    });

    private static async Task<User> AddWriter(OrbitDbContext db)
    {
        var user = User.Create("Writer", "writer@example.com").Value;
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static Task<int> InsertCopy(OrbitDbContext db, string email, string overrides) => db.Database.ExecuteSqlRawAsync("""
        INSERT INTO "Users" SELECT copy.* FROM "Users" AS u, jsonb_populate_record(u,
            {1}::jsonb || jsonb_build_object('Id', gen_random_uuid(), 'Email', {0}::text)) AS copy
        WHERE u."Email" = 'writer@example.com'
        """, email, overrides);

    private static async Task<string?> Scalar(OrbitDbContext db, string sql, params object[] arguments) =>
        (await db.Database.SqlQueryRaw<string>(sql, arguments).ToListAsync()).SingleOrDefault();

    private static string[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(value => value.GetString()!).ToArray();

    private static string[] ConstantValues(Type type, string prefix) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Where(value => value.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
}
