using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Persistence;

public sealed class CreateHabitToolStartDateTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);

    [Fact]
    public async Task OneTimeChildStartDate_BecomesTheChildDueDate()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var (tool, user) = await CreateToolAsync(factory.Context);
        var args = JsonSerializer.Deserialize<JsonElement>(
            """{"title":"Trip","frequency_unit":"OneTime","due_date":"2026-07-10","sub_habits":[{"title":"Pack","start_date":"2026-07-09"}]}""");

        var prepared = await ((IPreparedIntentTool)tool).PrepareIntentAsync(args, user.Id, default);

        prepared.Should().NotBeNull();
        var executed = await tool.ExecuteAsync(prepared!.ExecutionArguments, user.Id, default);
        executed.Success.Should().BeTrue(executed.Error);
        factory.Context.ChangeTracker.Clear();
        var pack = await factory.Context.Habits.AsNoTracking().SingleAsync(h => h.Title == "Pack");
        pack.Schedule.Should().Be(HabitSchedule.OneTime);
        pack.NextDueDate.Should().Be(new DateOnly(2026, 7, 9));
    }

    [Fact]
    public async Task OneTimeChildWithoutDates_KeepsTheParentDueDate()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var (tool, user) = await CreateToolAsync(factory.Context);
        var args = JsonSerializer.Deserialize<JsonElement>(
            """{"title":"Trip","frequency_unit":"OneTime","due_date":"2026-07-10","sub_habits":[{"title":"Pack","frequency_unit":"OneTime"}]}""");

        (await tool.ExecuteAsync(args, user.Id, default)).Success.Should().BeTrue();
        factory.Context.ChangeTracker.Clear();
        (await factory.Context.Habits.AsNoTracking().SingleAsync(h => h.Title == "Pack")).NextDueDate
            .Should().Be(new DateOnly(2026, 7, 10));
    }

    private static async Task<(CreateHabitTool Tool, User User)> CreateToolAsync(OrbitDbContext db)
    {
        var user = User.Create("Alex", "start-date@example.test").Value;
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var work = new UnitOfWork(db, new DatabaseConnectionSettings());
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        dates.GetUserWeekStartDayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(1);
        var config = Substitute.For<IAppConfigService>();
        config.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(1));
        var quota = new Orbit.Application.Common.PayGateService(new GenericRepository<Habit>(db), new GenericRepository<User>(db),
            config, dates, Substitute.For<IFeatureFlagService>());
        var mediator = Orbit.Tests.Shared.HabitToolCommandMediator.Create(
            new GenericRepository<Habit>(db), new GenericRepository<Tag>(db), new GenericRepository<Goal>(db),
            dates, quota, work, configureTransactions: false);
        return (new CreateHabitTool(dates, mediator), user);
    }
}
