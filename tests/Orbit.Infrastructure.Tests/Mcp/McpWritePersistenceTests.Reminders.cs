using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Api.Mcp;
using Orbit.Api.Mcp.Tools;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Mcp;

public partial class McpWritePersistenceTests
{
    private const string TenMinutesBefore = """[{"minutes_before":10}]""";
    private const string SameDayAtNine = """[{"when":"same_day","time":"09:00"}]""";

    [Theory]
    [InlineData(null, true)]
    [InlineData(false, false)]
    public async Task CreateTools_ReminderList_SetsTheSwitchInOneCall(bool? reminderEnabled, bool enabled)
    {
        await using var run = await ReminderRun.StartAsync();

        (await run.Tools.CreateHabit(run.Principal, "Created", "2026-04-03", frequencyUnit: "Day", dueTime: "09:00",
            reminderEnabled: reminderEnabled, reminderTimes: [30], relativeReminders: TenMinutesBefore, endDate: "2026-05-01",
            checklistItems: """[{"text":"Water"}]""")).IsError.Should().NotBeTrue();
        (await run.Tools.CreateSubHabit(run.Principal, run.HabitId.ToString(), "Child", frequencyUnit: "Day",
            frequencyQuantity: 1, dueTime: "09:00", reminderEnabled: reminderEnabled, relativeReminders: TenMinutesBefore))
            .IsError.Should().NotBeTrue();

        var created = await run.HabitAsync("Created");
        created.ReminderTimes.Should().Equal(30);
        created.RelativeReminders.Should().ContainSingle();
        created.EndDate.Should().Be(new DateOnly(2026, 5, 1));
        created.ChecklistItems.Should().ContainSingle();
        foreach (var habit in new[] { created, await run.HabitAsync("Child") })
            (await run.Tools.GetHabit(run.Principal, habit.Id.ToString())).AsText().Contains("Reminders: enabled").Should().Be(enabled);
    }

    [Theory]
    [InlineData(null, TenMinutesBefore, true)]
    [InlineData(false, TenMinutesBefore, false)]
    [InlineData(null, "[]", false)]
    public async Task UpdateHabit_ReminderList_SetsTheSwitchAndKeepsUnnamedMinutes(bool? reminderEnabled, string reminders, bool expected)
    {
        await using var run = await ReminderRun.StartAsync();

        var result = await run.Tools.UpdateHabit(run.Principal, run.HabitId.ToString(),
            reminderEnabled: reminderEnabled, relativeReminders: reminders);

        result.IsError.Should().NotBeTrue(result.AsText());
        var habit = await run.HabitAsync("Parent");
        habit.ReminderEnabled.Should().Be(expected);
        habit.ReminderTimes.Should().Equal(45);
        habit.RelativeReminders.Should().HaveCount(reminders == "[]" ? 0 : 1);
    }

    [Fact]
    public async Task UpdateHabit_NewFields_OmitKeepsAndEmptyOrNullClears()
    {
        await using var run = await ReminderRun.StartAsync();
        var id = run.HabitId.ToString();

        (await run.Tools.UpdateHabit(run.Principal, id, reminderTimes: [20], endDate: "2026-05-01",
            checklistItems: """[{"text":"Water"}]""")).IsError.Should().NotBeTrue();
        (await run.Tools.UpdateHabit(run.Principal, id, title: "Parent")).IsError.Should().NotBeTrue();
        var kept = await run.HabitAsync("Parent");
        kept.ReminderEnabled.Should().BeTrue();
        kept.ReminderTimes.Should().Equal(20);
        kept.EndDate.Should().Be(new DateOnly(2026, 5, 1));
        kept.ChecklistItems.Should().ContainSingle();

        (await run.Tools.UpdateHabit(run.Principal, id, reminderTimes: [], endDate: null, checklistItems: "[]"))
            .IsError.Should().NotBeTrue();
        var cleared = await run.HabitAsync("Parent");
        cleared.ReminderEnabled.Should().BeTrue();
        cleared.ReminderTimes.Should().BeEmpty();
        cleared.EndDate.Should().BeNull();
        cleared.ChecklistItems.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"reminderEnabled\":true,")]
    public async Task BulkCreate_ScheduledReminders_StoreOnTheItemAndTheSubHabit(string reminderSwitch)
    {
        await using var run = await ReminderRun.StartAsync();
        var reminder = reminderSwitch + "\"scheduledReminders\":" + SameDayAtNine;

        var result = await run.Tools.BulkCreateHabits(run.Principal,
            $$"""[{"title":"Created","frequencyUnit":"Day",{{reminder}},"subHabits":[{"title":"Child",{{reminder}}}]}]""");

        result.IsError.Should().NotBeTrue(result.AsText());
        foreach (var habit in new[] { await run.HabitAsync("Created"), await run.HabitAsync("Child") })
        {
            habit.ReminderEnabled.Should().BeTrue();
            habit.ScheduledReminders.Should().ContainSingle();
        }
    }

    [Theory]
    [InlineData("""[{"title":"Created","reminderEnable":true}]""")]
    [InlineData("""[{"title":"Created","subHabits":[{"title":"Child","reminderEnable":true}]}]""")]
    public async Task BulkCreate_UnknownKey_FailsAndNamesTheKey(string habitsJson)
    {
        await using var run = await ReminderRun.StartAsync();

        var result = await run.Tools.BulkCreateHabits(run.Principal, habitsJson);

        result.IsError.Should().BeTrue();
        result.AsText().Should().Contain("'reminderEnable'");
        (await run.Db.Habits.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("create_habit", """{"title":"Parent2","due_date":"2026-04-03","frequency_unit":"Day","due_time":"09:00","reminder_times":[5]}""", "Parent2")]
    [InlineData("update_habit", """{"habit_id":"ID","relative_reminders":[{"minutes_before":10}]}""", "Parent")]
    [InlineData("bulk_update_habits", """{"filter":{"habit_ids":["ID"]},"updates":{"reminder_times":[5]}}""", "Parent")]
    public async Task AgentOperation_ReminderListWithoutSwitch_TurnsRemindersOn(string operation, string arguments, string title)
    {
        await using var run = await ReminderRun.StartAsync();

        var response = await run.Executor.ExecuteAsync(new AgentExecuteOperationRequest(run.UserId, operation,
            JsonSerializer.Deserialize<JsonElement>(arguments.Replace("ID", run.HabitId.ToString())),
            AgentExecutionSurface.Mcp, AgentAuthMethod.Jwt), CancellationToken.None);

        response.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, response.Operation.PolicyReason);
        (await run.HabitAsync(title)).ReminderEnabled.Should().BeTrue();
    }

    private static AgentOperationExecutor Executor(OrbitDbContext db, ServiceProvider services)
    {
        var tools = BackingTools.Select(type => (IAiTool)services.GetRequiredService(type)).ToArray();
        var catalog = new AgentCatalogService(tools);
        var policy = Substitute.For<IAgentPolicyEvaluator>();
        policy.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>()).Returns(call => new AgentPolicyDecision(
            AgentPolicyDecisionStatus.Allowed, catalog.GetCapability(call.Arg<AgentPolicyEvaluationContext>().CapabilityId)!));
        return new AgentOperationExecutor(catalog, policy, Substitute.For<IAgentAuditService>(),
            new AgentTargetOwnershipService(db), Substitute.For<IAgentStepUpAuthorizationBridge>(), new AiToolRegistry(tools),
            Substitute.For<IPendingOperationChangePreviewer>(), Substitute.For<IPendingAgentOperationStore>(),
            services.GetRequiredService<IUnitOfWork>(), NullLogger<AgentOperationExecutor>.Instance);
    }

    private sealed class ReminderRun(SqliteOrbitDbContextFactory database, ServiceProvider services, User user, Habit habit) : IAsyncDisposable
    {
        public OrbitDbContext Db => database.Context;
        public Guid UserId => user.Id;
        public Guid HabitId => habit.Id;
        public AgentOperationExecutor Executor { get; } = McpWritePersistenceTests.Executor(database.Context, services);
        public HabitTools Tools => new(services.GetRequiredService<IMediator>(),
            services.GetRequiredService<IUserDateService>(), new McpExecutorBridge(Executor));
        public ClaimsPrincipal Principal => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "test"));

        public static async Task<ReminderRun> StartAsync()
        {
            var database = new SqliteOrbitDbContextFactory();
            var user = User.Create("MCP", "mcp@example.com").Value;
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Parent", FrequencyUnit.Day, 1,
                Today, DueTime: new TimeOnly(9, 0), ReminderTimes: [45])).Value;
            database.Context.AddRange(user, habit);
            await database.Context.SaveChangesAsync();
            return new ReminderRun(database, Services(database.Context), user, habit);
        }

        public Task<Habit> HabitAsync(string title) => Db.Habits.AsNoTracking().SingleAsync(item => item.Title == title);

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            database.Dispose();
        }
    }
}
