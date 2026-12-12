using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Api.Mcp;
using Orbit.Api.Mcp.Tools;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Mcp;

public partial class McpWritePersistenceTests
{
    private static readonly DateOnly OneTimeDue = new(2026, 4, 20);

    [Theory]
    [InlineData(30)]
    [InlineData(-3)]
    public async Task UpdateHabit_StartDateOnOneTimeTask_MovesTheDueDate(int days)
    {
        using var fixture = await StartDateFixture.CreateAsync(null);
        var target = Today.AddDays(days);

        var result = await fixture.Tools.UpdateHabit(fixture.Principal, fixture.Habit.Id.ToString(), startDate: target.ToString("yyyy-MM-dd"));

        result.AsText().Should().Contain("Updated habit");
        (await fixture.ReloadAsync()).NextDueDate.Should().Be(target);
        var read = await fixture.Tools.GetHabit(fixture.Principal, fixture.Habit.Id.ToString());
        read.AsText().Should().Contain(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Due Date: {target}\n"));
    }

    [Fact]
    public async Task UpdateHabit_StartDateOnRecurringHabit_MovesTheRecurrenceAnchor()
    {
        using var fixture = await StartDateFixture.CreateAsync(FrequencyUnit.Day);
        var target = Today.AddDays(9);

        var result = await fixture.Tools.UpdateHabit(fixture.Principal, fixture.Habit.Id.ToString(), startDate: target.ToString("yyyy-MM-dd"));

        result.IsError.Should().NotBeTrue(result.AsText());
        var stored = await fixture.ReloadAsync();
        stored.ScheduledStartDate.Should().Be(target);
    }

    [Fact]
    public async Task UpdateHabit_StartDateWithDifferentDueDateOnOneTimeTask_NamesBothFields()
    {
        using var fixture = await StartDateFixture.CreateAsync(null);

        var result = await fixture.Tools.UpdateHabit(fixture.Principal, fixture.Habit.Id.ToString(),
            dueDate: "2026-05-01", startDate: "2026-05-02");

        result.IsError.Should().BeTrue();
        result.AsText().Should().Contain("startDate").And.Contain("dueDate");
        (await fixture.ReloadAsync()).NextDueDate.Should().Be(OneTimeDue);
    }

    [Fact]
    public async Task UpdateHabit_StartDateOnGeneralHabit_SaysAGeneralHabitHasNoDate()
    {
        using var fixture = await StartDateFixture.CreateAsync(null, isGeneral: true);

        var result = await fixture.Tools.UpdateHabit(fixture.Principal, fixture.Habit.Id.ToString(), startDate: "2026-05-02");

        result.IsError.Should().BeTrue();
        result.AsText().Should().Contain("general habit").And.NotContain("valid calendar date");
    }

    [Fact]
    public async Task CreateSubHabit_StartDateUnderOneTimeParent_SetsTheChildDueDate()
    {
        using var fixture = await StartDateFixture.CreateAsync(null);

        var result = await fixture.Tools.CreateSubHabit(fixture.Principal, fixture.Habit.Id.ToString(), "Pack", startDate: "2026-04-19");

        result.IsError.Should().NotBeTrue(result.AsText());
        var child = await fixture.Db.Set<Habit>().AsNoTracking().SingleAsync(h => h.Title == "Pack");
        child.Schedule.Should().Be(HabitSchedule.OneTime);
        child.NextDueDate.Should().Be(new DateOnly(2026, 4, 19));
    }

    [Fact]
    public async Task CreateSubHabit_StartDateUnderRecurringParent_KeepsTheRecurrenceAnchor()
    {
        using var fixture = await StartDateFixture.CreateAsync(FrequencyUnit.Day);

        var result = await fixture.Tools.CreateSubHabit(fixture.Principal, fixture.Habit.Id.ToString(), "Stretch",
            frequencyUnit: "Day", startDate: "2026-04-25");

        result.IsError.Should().NotBeTrue(result.AsText());
        (await fixture.Db.Set<Habit>().AsNoTracking().SingleAsync(h => h.Title == "Stretch")).ScheduledStartDate
            .Should().Be(new DateOnly(2026, 4, 25));
    }

    [Fact]
    public async Task BulkCreateHabits_NestedStartDateUnderOneTimeParent_SetsTheChildDueDate()
    {
        using var fixture = await StartDateFixture.CreateAsync(null);

        var result = await fixture.Tools.BulkCreateHabits(fixture.Principal,
            """[{"title":"Trip","dueDate":"2026-07-10","subHabits":[{"title":"Pack","startDate":"2026-07-09"}]}]""");

        result.IsError.Should().NotBeTrue(result.AsText());
        var child = await fixture.Db.Set<Habit>().AsNoTracking().SingleAsync(h => h.Title == "Pack");
        child.Schedule.Should().Be(HabitSchedule.OneTime);
        child.NextDueDate.Should().Be(new DateOnly(2026, 7, 9));
    }

    [Fact]
    public async Task BulkCreateHabits_NestedStartDateUnderRecurringParent_KeepsTheRecurrenceAnchor()
    {
        using var fixture = await StartDateFixture.CreateAsync(null);

        var result = await fixture.Tools.BulkCreateHabits(fixture.Principal,
            """[{"title":"Gym","frequencyUnit":"Week","frequencyQuantity":1,"days":["Monday"],"startDate":"2026-07-06","subHabits":[{"title":"Warm up","frequencyUnit":"Week","frequencyQuantity":1,"days":["Monday"],"startDate":"2026-07-13"}]}]""");

        result.IsError.Should().NotBeTrue(result.AsText());
        (await fixture.Db.Set<Habit>().AsNoTracking().SingleAsync(h => h.Title == "Warm up")).ScheduledStartDate
            .Should().Be(new DateOnly(2026, 7, 13));
    }

    [Fact]
    public async Task BulkUpdateHabits_StartDateOnOneTimeTask_MovesTheDueDate()
    {
        using var fixture = await StartDateFixture.CreateAsync(null);

        var result = await fixture.Tools.BulkUpdateHabits(fixture.Principal,
            System.Text.Json.JsonSerializer.Serialize(new { habit_ids = new[] { fixture.Habit.Id } }), """{"start_date":"2026-08-05"}""");

        result.IsError.Should().NotBeTrue(result.AsText());
        (await fixture.ReloadAsync()).NextDueDate.Should().Be(new DateOnly(2026, 8, 5));
    }

    [Fact]
    public async Task CreateHabit_StartDateWithoutFrequency_SetsTheDueDate()
    {
        using var fixture = await StartDateFixture.CreateAsync(null);

        var result = await fixture.Tools.CreateHabit(fixture.Principal, "Trip", "2026-12-17", startDate: "2026-12-17");

        result.IsError.Should().NotBeTrue(result.AsText());
        var stored = await fixture.Db.Set<Habit>().AsNoTracking().SingleAsync(h => h.Title == "Trip");
        stored.Schedule.Should().Be(HabitSchedule.OneTime);
        stored.NextDueDate.Should().Be(new DateOnly(2026, 12, 17));
    }

    [Fact]
    public async Task CreateHabit_StartDateWithDifferentDueDateOnOneTimeTask_NamesBothFields()
    {
        using var fixture = await StartDateFixture.CreateAsync(null);

        var result = await fixture.Tools.CreateHabit(fixture.Principal, "Trip", "2026-12-18", startDate: "2026-12-17");

        result.IsError.Should().BeTrue();
        result.AsText().Should().Contain("startDate").And.Contain("dueDate");
        (await fixture.Db.Set<Habit>().AsNoTracking().AnyAsync(h => h.Title == "Trip")).Should().BeFalse();
    }

    [Fact]
    public async Task BulkCreateHabits_TopLevelStartDateOnOneTimeTask_SetsTheDueDate()
    {
        using var fixture = await StartDateFixture.CreateAsync(null);

        var result = await fixture.Tools.BulkCreateHabits(fixture.Principal, """[{"title":"Trip","startDate":"2026-12-17"}]""");

        result.IsError.Should().NotBeTrue(result.AsText());
        var stored = await fixture.Db.Set<Habit>().AsNoTracking().SingleAsync(h => h.Title == "Trip");
        stored.Schedule.Should().Be(HabitSchedule.OneTime);
        stored.NextDueDate.Should().Be(new DateOnly(2026, 12, 17));
    }

    [Fact]
    public async Task CreateHabit_StartDateOnRecurringHabit_KeepsTheRecurrenceAnchor()
    {
        using var fixture = await StartDateFixture.CreateAsync(null);

        var result = await fixture.Tools.CreateHabit(fixture.Principal, "Read", "2026-12-17",
            frequencyUnit: "Day", startDate: "2026-12-17");

        result.IsError.Should().NotBeTrue(result.AsText());
        (await fixture.Db.Set<Habit>().AsNoTracking().SingleAsync(h => h.Title == "Read")).ScheduledStartDate
            .Should().Be(new DateOnly(2026, 12, 17));
    }

    [Theory]
    [InlineData("one-time", null, "Use dueDate.")]
    [InlineData("one-time", "2028-03-01", "startDate and dueDate must match")]
    [InlineData("general", null, "general habit has no date")]
    [InlineData("minimum", null, "valid calendar date")]
    public async Task StartDateRefusal_NamesTheFieldToUse(string scenario, string? due, string expected)
    {
        var start = scenario == "minimum" ? DateOnly.MinValue : new DateOnly(2028, 2, 29);
        var unit = scenario == "minimum" ? FrequencyUnit.Day : (FrequencyUnit?)null;
        var dueDate = due is null ? (DateOnly?)null : DateOnly.Parse(due, System.Globalization.CultureInfo.InvariantCulture);
        var user = Guid.NewGuid();
        var create = new Orbit.Application.Habits.Commands.CreateHabitCommand(user, "Read", null, unit, unit.HasValue ? 1 : null,
            DueDate: dueDate, IsGeneral: scenario == "general", StartDate: start);
        var update = new Orbit.Application.Habits.Commands.UpdateHabitCommand(user, Guid.NewGuid(), "Read", null, unit,
            unit.HasValue ? 1 : null, DueDate: dueDate, IsGeneral: scenario == "general", StartDate: start);

        var created = new Orbit.Application.Habits.Validators.CreateHabitCommandValidator().Validate(create);
        var updated = await new Orbit.Application.Habits.Validators.UpdateHabitCommandValidator(
            NSubstitute.Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<Habit>>()).ValidateAsync(update);

        created.Errors.Select(e => e.ErrorMessage).Should().ContainSingle(m => m.Contains(expected));
        updated.Errors.Select(e => e.ErrorMessage).Should().ContainSingle(m => m.Contains(expected));
    }

    private sealed class StartDateFixture : IDisposable
    {
        private readonly SqliteOrbitDbContextFactory database;
        private readonly ServiceProvider services;

        private StartDateFixture(SqliteOrbitDbContextFactory database, ServiceProvider services, Habit habit)
        {
            this.database = database;
            this.services = services;
            Habit = habit;
            Principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, habit.UserId.ToString())], "test"));
            Tools = new HabitTools(services.GetRequiredService<IMediator>(),
                services.GetRequiredService<Orbit.Domain.Interfaces.IUserDateService>(),
                new McpExecutorBridge(Executor(database.Context, services)));
        }

        public Habit Habit { get; }
        public ClaimsPrincipal Principal { get; }
        public HabitTools Tools { get; }
        public Orbit.Infrastructure.Persistence.OrbitDbContext Db => database.Context;

        public static async Task<StartDateFixture> CreateAsync(FrequencyUnit? unit, bool isGeneral = false)
        {
            var database = new SqliteOrbitDbContextFactory();
            var user = User.Create("MCP", "mcp@example.com").Value;
            var schedule = isGeneral ? HabitSchedule.General : unit is null ? HabitSchedule.OneTime : HabitSchedule.Recurring;
            var habit = Habit.Create(new HabitCreateParams(schedule, user.Id, "Task", unit, unit is null ? null : 1, OneTimeDue)).Value;
            database.Context.AddRange(user, habit);
            await database.Context.SaveChangesAsync();
            return new StartDateFixture(database, Services(database.Context, validate: true), habit);
        }

        public async Task<Habit> ReloadAsync()
        {
            Db.ChangeTracker.Clear();
            return await Db.Set<Habit>().AsNoTracking().SingleAsync(h => h.Id == Habit.Id);
        }

        public void Dispose()
        {
            services.Dispose();
            database.Dispose();
        }
    }
}
