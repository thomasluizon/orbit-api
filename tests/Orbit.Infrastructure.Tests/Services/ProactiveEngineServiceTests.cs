using System.Text.Json;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Calendar.Queries;
using Orbit.Application.Calendar.Services;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;
using Orbit.Application.Proactive.Queries;
using Orbit.Application.Proactive.Services;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public sealed class ProactiveEngineServiceTests
{
    private static readonly DateOnly Today = new(2030, 10, 14);

    [Fact]
    public async Task MessageVocabulary_IncludesInactiveTitlesOnlyFromTheAccount()
    {
        using var h = new Harness(19);
        var open = HabitFor(h.User.Id);
        var completed = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, h.User.Id, "Finished", null, null, Today)).Value;
        completed.Log(Today).IsSuccess.Should().BeTrue();
        completed.IsCompleted.Should().BeTrue();
        var deleted = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, h.User.Id, "Archived habit",
            FrequencyUnit.Day, 1, Today.AddDays(-20))).Value;
        deleted.SoftDelete();
        var general = Habit.Create(new HabitCreateParams(HabitSchedule.General, h.User.Id, "Ideas", null, null, Today)).Value;
        h.Db.Habits.AddRange(open, completed, deleted, general);
        var active = h.SeedGoal();
        var completedGoal = Goal.Create(new Goal.CreateGoalParams(h.User.Id, "Completed goal", 1, "step", Deadline: Today.AddDays(-1))).Value;
        completedGoal.MarkCompleted().IsSuccess.Should().BeTrue();
        var abandonedGoal = Goal.Create(new Goal.CreateGoalParams(h.User.Id, "Abandoned goal", 1, "step", Deadline: Today.AddDays(-1))).Value;
        abandonedGoal.MarkAbandoned().IsSuccess.Should().BeTrue();
        var deletedGoal = Goal.Create(new Goal.CreateGoalParams(h.User.Id, "Archived goal", 1, "step", Deadline: Today.AddDays(-1))).Value;
        deletedGoal.SoftDelete();
        h.Db.Goals.AddRange(completedGoal, abandonedGoal, deletedGoal);
        var other = User.Create("Other", "other@example.com").Value;
        other.GrantLifetimePro();
        other.SetTimeZone("UTC");
        h.Db.Users.Add(other);
        h.Db.Habits.Add(HabitFor(other.Id));
        h.Db.Goals.Add(Goal.Create(new Goal.CreateGoalParams(other.Id, "Other goal", 1, "step")).Value);

        await h.Run();

        string[] expected = ["Read", "Finished", "Archived habit", "Ideas", "Learn", "Completed goal", "Abandoned goal", "Archived goal"];
        await h.Messages.Received().GenerateAsync(Arg.Any<ProactiveFacts>(), "en",
            Arg.Is<IReadOnlyCollection<string>>(titles => titles.Count == expected.Length && expected.All(titles.Contains)),
            Arg.Any<CancellationToken>());
        var facts = JsonSerializer.Deserialize<ProactiveFacts>((await h.Db.ProactiveItems.SingleAsync(i =>
            i.UserId == h.User.Id && i.Trigger == ProactiveTrigger.EveningCheckin)).FactsJson)!;
        facts.HabitTitles.Should().Equal(open.Title);
        h.Db.ProactiveItems.Where(i => i.UserId == h.User.Id && i.Trigger == ProactiveTrigger.GoalBehind)
            .Select(i => i.GoalId).Should().Equal(active.Id);
    }

    [Theory]
    [InlineData(19, ProactiveTrigger.EveningCheckin, 3)]
    [InlineData(8, ProactiveTrigger.MorningPlan, 5)]
    public async Task NestedRoutines_CountScheduledLeavesIncludingChecklist(int hour, ProactiveTrigger trigger, int expected)
    {
        using var h = new Harness(hour);
        var leaves = h.SeedNestedRoutine();
        await h.Run();

        var item = await h.Db.ProactiveItems.SingleAsync(i => i.Trigger == trigger);
        var facts = JsonSerializer.Deserialize<ProactiveFacts>(item.FactsJson)!;
        facts.HabitCount.Should().Be(expected);
        facts.HabitTitles.Should().BeEquivalentTo(hour == 19 ? leaves.Select(x => x.Title)
            : leaves.Select(x => x.Title).Concat(["Breakfast", "Wash"]));
        var expectedText = AiProactiveCheckinMessageService.Template(facts, "en").Text;
        item.Text.Should().Be(expectedText);
        await h.Push.Received(hour == 19 ? 1 : 0).SendToUserAsync(h.User.Id, "Orbit", expectedText, "/chat", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("en", false)]
    [InlineData("pt-BR", false)]
    [InlineData("en", true)]
    [InlineData("pt-BR", true)]
    public async Task Current_RefreshesLeafCountAfterEachLogWithoutAnotherPush(string language, bool nested)
    {
        var logger = new CapturingLogger();
        using var h = new Harness(19, logger: logger);
        h.User.SetLanguage(language);
        var leaves = nested ? h.SeedNestedRoutine() : Enumerable.Range(1, 3).Select(i =>
            Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, h.User.Id, $"Habit {i}",
                FrequencyUnit.Day, 1, Today)).Value).ToList();
        if (!nested) h.Db.Habits.AddRange(leaves);
        await h.Run();
        var handler = new GetCurrentProactiveQueryHandler(h.Engine, Substitute.For<IAgentOperationExecutor>(), h.Flags);
        var initial = (await handler.Handle(new(h.User.Id), default)).Value!;
        initial.Facts!.HabitCount.Should().Be(3);
        await h.Engine.RecordOutcomeAsync(h.User.Id, initial.Id, false, default);
        var opened = (await h.Db.ProactiveItems.SingleAsync()).OpenedAtUtc;

        for (var i = 0; i < leaves.Count; i++)
        {
            var habit = await h.Db.Habits.SingleAsync(x => x.Id == leaves[i].Id);
            var log = habit.Log(Today);
            log.IsSuccess.Should().BeTrue();
            h.Db.HabitLogs.Add(log.Value);
            await h.Db.SaveChangesAsync();
            h.Db.ChangeTracker.Clear();
            var current = (await handler.Handle(new(h.User.Id), default)).Value;
            if (i == leaves.Count - 1) current.Should().BeNull();
            else
            {
                current.Should().NotBeNull();
                current!.Id.Should().Be(initial.Id);
                current.Facts!.HabitCount.Should().Be(2 - i);
                current.Text.Should().Be(AiProactiveCheckinMessageService.Template(current.Facts, language).Text);
                current.Facts.HabitTitles.Should().BeEquivalentTo(leaves.Skip(i + 1).Select(x => x.Title));
                current.ShownAtUtc.Should().Be(initial.ShownAtUtc);
                current.PushedAtUtc.Should().Be(initial.PushedAtUtc);
                var stored = await h.Db.ProactiveItems.AsNoTracking().SingleAsync();
                stored.FactsJson.Should().Be(JsonSerializer.Serialize(initial.Facts));
                h.Db.ChangeTracker.HasChanges().Should().BeFalse();
                logger.Entries.Should().Contain((LogLevel.Debug, "Proactive item EveningCheckin no longer matches its facts; showing the grounded template"));
            }
            await h.Run();
        }
        var ended = await h.Db.ProactiveItems.SingleAsync();
        ended.EndReason.Should().Be(ProactiveEndReason.ConditionResolved);
        ended.ActedAtUtc.Should().NotBeNull();
        ended.OpenedAtUtc.Should().Be(opened);
        h.Db.Notifications.Should().ContainSingle();
        await h.Push.Received(1).SendToUserAsync(h.User.Id, "Orbit", Arg.Any<string>(), "/chat", Arg.Any<CancellationToken>());
        h.Analytics.Received(1).CaptureUserEvent(h.User.Id, "astra_proactive_item_ended", Arg.Any<string>(),
            Arg.Is<IReadOnlyDictionary<string, object>?>(p => p != null && (string)p["outcome"] == "acted"));
    }

    [Fact]
    public async Task WeeklyReview_CountsHistoricalLeavesInsteadOfRoutineRollups()
    {
        using var h = new Harness(8);
        h.User.SetWeekStartDay(1);
        h.SeedNestedRoutine();
        foreach (var habit in h.Db.ChangeTracker.Entries<Habit>().Select(x => x.Entity).ToList())
        {
            if (habit.Schedule != HabitSchedule.Recurring) continue;
            habit.Log(Today.AddDays(-1), advanceDueDate: false).IsSuccess.Should().BeTrue();
        }
        await h.Run();

        var item = await h.Db.ProactiveItems.SingleAsync(i => i.Trigger == ProactiveTrigger.WeeklyReview);
        var facts = JsonSerializer.Deserialize<ProactiveFacts>(item.FactsJson)!;
        facts.TotalScheduled.Should().Be(35);
        facts.TotalCompletions.Should().Be(5);
        facts.BadHabitSlips.Should().Be(1);
    }

    [Fact]
    public async Task WeeklyReview_NamesTheStrongestAndTheMostSlippedHabitGroupWithTheWeekBefore()
    {
        using var h = new Harness(8);
        h.User.SetWeekStartDay(1);
        Habit Add(string title, Guid? parent = null)
        {
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, h.User.Id, title, FrequencyUnit.Day, 1,
                Today.AddDays(-30), ParentHabitId: parent, CreatedAtUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Value;
            h.Db.Habits.Add(habit);
            return habit;
        }
        var water = Add("Water");
        var glassA = Add("Glass A", water.Id);
        var glassB = Add("Glass B", water.Id);
        var read = Add("Read");
        foreach (var day in Enumerable.Range(1, 14))
        {
            var date = Today.AddDays(-day);
            if (day > 7 || day <= 4) glassA.Log(date, advanceDueDate: false);
            if (day > 7 || day <= 3) glassB.Log(date, advanceDueDate: false);
            if (day <= 9) read.Log(date, advanceDueDate: false);
        }
        await h.Run();

        var item = await h.Db.ProactiveItems.SingleAsync(i => i.Trigger == ProactiveTrigger.WeeklyReview);
        var facts = JsonSerializer.Deserialize<ProactiveFacts>(item.FactsJson)!;
        facts.HabitTitles.Should().Equal("Read", "Water");
        facts.WeekHabits.Should().Equal(new HabitWeek(7, 7, 2), new HabitWeek(3, 7, 7));
        facts.TotalScheduled.Should().Be(21);
        facts.TotalCompletions.Should().Be(4 + 3 + 7);
        facts.PreviousCompletions.Should().Be(7 + 7 + 2);
        var morning = await h.Db.ProactiveItems.SingleAsync(i => i.Trigger == ProactiveTrigger.MorningPlan);
        morning.FactsJson.Should().NotContain("PreviousCompletions").And.NotContain("WeekHabits");
    }

    [Fact]
    public async Task WeeklyReview_CountsAFlexibleHabitByItsTargetAndEachHabitDayOnce()
    {
        using var h = new Harness(8);
        h.User.SetWeekStartDay(1);
        var gym = Flexible(h, "Gym", FrequencyUnit.Week, 5);
        var pills = Flexible(h, "Pills", FrequencyUnit.Day, 3);
        foreach (var day in new[] { 1, 2, 3, 4, 5, 8, 10 }) gym.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        LowerWeeklyTargetToThree(gym);
        foreach (var day in Enumerable.Range(1, 14))
            for (var time = 0; time < 3; time++) pills.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        await h.Run();

        var item = await h.Db.ProactiveItems.SingleAsync(i => i.Trigger == ProactiveTrigger.WeeklyReview);
        var facts = JsonSerializer.Deserialize<ProactiveFacts>(item.FactsJson)!;
        facts.TotalScheduled.Should().Be(3 + 7);
        facts.TotalCompletions.Should().Be(3 + 7);
        facts.PreviousCompletions.Should().Be(2 + 7);
        facts.HabitTitles.Should().Equal("Pills", "Gym");
        facts.WeekHabits.Should().Equal(new HabitWeek(7, 7, 7), new HabitWeek(3, 3, 2));
    }

    [Fact]
    public async Task WeeklyReview_NamesTheStrongestThenTheMostSlippedThenTheMostGainedHabit()
    {
        using var h = new Harness(8);
        h.User.SetWeekStartDay(1);
        var read = Flexible(h, "Read", FrequencyUnit.Day, 1);
        var run = Flexible(h, "Run", FrequencyUnit.Week, 5);
        var walk = Flexible(h, "Walk", FrequencyUnit.Day, 1);
        foreach (var day in Enumerable.Range(1, 14)) read.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        foreach (var day in new[] { 1, 8, 9, 10, 11, 12 }) run.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        foreach (var day in new[] { 1, 2, 3, 4, 8 }) walk.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        LowerWeeklyTargetToThree(run);
        await h.Run();

        var item = await h.Db.ProactiveItems.SingleAsync(i => i.Trigger == ProactiveTrigger.WeeklyReview);
        var facts = JsonSerializer.Deserialize<ProactiveFacts>(item.FactsJson)!;
        facts.HabitTitles.Should().Equal("Read", "Run", "Walk");
        facts.WeekHabits.Should().Equal(new HabitWeek(7, 7, 7), new HabitWeek(1, 3, 3), new HabitWeek(4, 7, 1));
        facts.PreviousCompletions.Should().Be(7 + 3 + 1);
    }

    private static void LowerWeeklyTargetToThree(Habit habit) =>
        habit.Update(new HabitUpdateParams(HabitSchedule.Flexible, habit.Title, null, FrequencyUnit.Week, 3, null, false, null, UserToday: Today))
            .IsSuccess.Should().BeTrue();

    [Fact]
    public async Task WeeklyReview_GivesAMonthlyOrYearlyTargetNoWeeklyExpectation()
    {
        using var h = new Harness(8);
        h.User.SetWeekStartDay(1);
        var yearly = Flexible(h, "Dentist", FrequencyUnit.Year, 12);
        var monthly = Flexible(h, "Budget", FrequencyUnit.Month, 1);
        var daily = Flexible(h, "Read", FrequencyUnit.Day, 1);
        foreach (var habit in new[] { yearly, monthly })
            habit.Log(new DateOnly(2030, 10, 4), advanceDueDate: false).IsSuccess.Should().BeTrue();
        daily.Log(Today.AddDays(-1), advanceDueDate: false).IsSuccess.Should().BeTrue();
        await h.Run();

        var item = await h.Db.ProactiveItems.SingleAsync(i => i.Trigger == ProactiveTrigger.WeeklyReview);
        var facts = JsonSerializer.Deserialize<ProactiveFacts>(item.FactsJson)!;
        facts.TotalScheduled.Should().Be(7);
        facts.TotalCompletions.Should().Be(1);
        facts.PreviousCompletions.Should().Be(0);
        facts.HabitTitles.Should().Equal("Read");
        facts.WeekHabits.Should().Equal(new HabitWeek(1, 7, 0));
    }

    [Fact]
    public async Task WeeklyReview_CountsButNeverNamesADeletedHabitOrAFinishedTask()
    {
        using var h = new Harness(8);
        h.User.SetWeekStartDay(1);
        var gone = Flexible(h, "Gone", FrequencyUnit.Day, 1);
        var task = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, h.User.Id, "Renew passport", null, null,
            Today.AddDays(-2), CreatedAtUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Value;
        h.Db.Habits.Add(task);
        foreach (var day in Enumerable.Range(1, 14)) gone.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        task.Log(Today.AddDays(-2)).IsSuccess.Should().BeTrue();
        gone.SoftDelete(Today.AddDays(-3).ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc));
        await h.Run();

        var item = await h.Db.ProactiveItems.SingleAsync(i => i.Trigger == ProactiveTrigger.WeeklyReview);
        var facts = JsonSerializer.Deserialize<ProactiveFacts>(item.FactsJson)!;
        facts.TotalScheduled.Should().Be(5 + 1);
        facts.HabitTitles.Should().BeEmpty();
        facts.WeekHabits.Should().BeEmpty();
    }

    private static Habit Flexible(Harness h, string title, FrequencyUnit unit, int quantity)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, h.User.Id, title, unit, quantity,
            Today.AddDays(-30), CreatedAtUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Value;
        h.Db.Habits.Add(habit);
        return habit;
    }

    [Theory]
    [InlineData("future")]
    [InlineData("deleted")]
    [InlineData("completed")]
    [InlineData("bad")]
    [InlineData("general")]
    public async Task ParentWithoutEligibleChildrenDueToday_CountsAsItself(string childKind)
    {
        using var h = new Harness(19);
        var parent = HabitFor(h.User.Id);
        var schedule = childKind switch
        {
            "completed" => HabitSchedule.OneTime,
            "general" => HabitSchedule.General,
            _ => HabitSchedule.Recurring
        };
        var child = Habit.Create(new HabitCreateParams(schedule, h.User.Id, "Child",
            schedule == HabitSchedule.Recurring ? FrequencyUnit.Day : null,
            schedule == HabitSchedule.Recurring ? 1 : null,
            childKind == "future" ? Today.AddDays(1) : Today,
            ParentHabitId: parent.Id, IsBadHabit: childKind == "bad")).Value;
        if (childKind == "deleted") child.SoftDelete(h.Clock.Now);
        if (childKind == "completed") child.Log(Today).IsSuccess.Should().BeTrue();
        h.Db.Habits.AddRange(parent, child);
        await h.Run();

        var item = await h.Engine.GetCurrentAsync(h.User.Id, default);
        var facts = JsonSerializer.Deserialize<ProactiveFacts>(item!.FactsJson)!;
        facts.HabitCount.Should().Be(1);
        facts.HabitTitles.Should().Equal(parent.Title);
    }

    [Fact]
    public async Task MorningPlan_LoggedChildrenKeepParentsOutAfterTheirDueDatesAdvance()
    {
        using var h = new Harness(8);
        var leaves = h.SeedNestedRoutine();
        await h.Run();
        foreach (var leaf in leaves)
        {
            var habit = await h.Db.Habits.SingleAsync(x => x.Id == leaf.Id);
            var logged = habit.Log(Today);
            logged.IsSuccess.Should().BeTrue();
            h.Db.HabitLogs.Add(logged.Value);
        }
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();

        var item = await h.Engine.GetCurrentAsync(h.User.Id, default);
        var facts = JsonSerializer.Deserialize<ProactiveFacts>(item!.FactsJson)!;
        facts.HabitCount.Should().Be(5);
        facts.HabitTitles.Should().BeEquivalentTo(leaves.Select(x => x.Title).Concat(["Breakfast", "Wash"]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Status_ActiveReadPreservesExposureAndEngagement(bool shown, bool opened)
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        var item = await h.Db.ProactiveItems.SingleAsync();
        if (shown) await h.Engine.GetCurrentAsync(h.User.Id, default);
        if (opened) await h.Engine.RecordOutcomeAsync(h.User.Id, item.Id, false, default);

        await AssertStatusReadOnly(h, item.Id, true);
    }

    [Fact]
    public async Task Status_ShownGoalStaysActiveWhenEveningCheckinTakesPriority()
    {
        using var h = new Harness(17);
        h.SeedTrigger(ProactiveTrigger.GoalBehind);
        await h.Run();
        var goalItem = await h.Engine.GetCurrentAsync(h.User.Id, default);
        goalItem!.Trigger.Should().Be(ProactiveTrigger.GoalBehind);
        h.AtHour(19);
        h.Db.Habits.Add(HabitFor(h.User.Id));
        await h.Run();
        var current = await h.Engine.GetCurrentAsync(h.User.Id, default);
        current!.Trigger.Should().Be(ProactiveTrigger.EveningCheckin);
        current.Id.Should().NotBe(goalItem.Id);

        await AssertStatusReadOnly(h, goalItem.Id, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Status_ResolvedConditionEndsShownItemWithoutCreditingAnAction(bool goalItem)
    {
        using var h = new Harness(19);
        h.SeedTrigger(goalItem ? ProactiveTrigger.GoalBehind : ProactiveTrigger.EveningCheckin);
        await h.Run();
        var item = await h.Engine.GetCurrentAsync(h.User.Id, default);
        item.Should().NotBeNull();
        if (goalItem)
        {
            var goal = await h.Db.Goals.SingleAsync();
            goal.UpdateProgress(goal.TargetValue).IsSuccess.Should().BeTrue();
        }
        else
        {
            var habit = await h.Db.Habits.SingleAsync();
            var logged = habit.Log(Today, advanceDueDate: false);
            logged.IsSuccess.Should().BeTrue();
            h.Db.HabitLogs.Add(logged.Value);
        }
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();

        await AssertStatusReadOnly(h, item!.Id, false);
    }

    [Theory]
    [InlineData(22)]
    [InlineData(43)]
    public async Task Status_WindowClosedAndDayEndedAreReadWithoutSavingAnOutcome(int hours)
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        var item = await h.Engine.GetCurrentAsync(h.User.Id, default);
        h.Clock.Now = Today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddHours(hours);

        await AssertStatusReadOnly(h, item!.Id, false);
    }

    [Fact]
    public async Task Status_ActedItemStaysEndedWhileItsConditionIsTrue()
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        var item = await h.Engine.GetCurrentAsync(h.User.Id, default);
        await h.Engine.RecordOutcomeAsync(h.User.Id, item!.Id, true, default);
        h.AtHour(20);

        await AssertStatusReadOnly(h, item.Id, false);
    }

    [Fact]
    public async Task Status_PersistedEndIsFinalEvenIfTheConditionReturns()
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        var item = await h.Db.ProactiveItems.SingleAsync();
        item.End(ProactiveEndReason.ConditionResolved, h.Clock.Now);
        await h.Db.SaveChangesAsync();

        await AssertStatusReadOnly(h, item.Id, false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Status_MissingAndForeignItemsAreUnavailable(bool foreignItem)
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        var item = await h.Db.ProactiveItems.SingleAsync();

        await AssertStatusReadOnly(h, foreignItem ? item.Id : Guid.NewGuid(), null,
            foreignItem ? Guid.NewGuid() : h.User.Id);
    }

    [Theory]
    [InlineData("2030-10-15T00:30:00Z", true)]
    [InlineData("2030-10-15T01:00:00Z", false)]
    [InlineData("2030-10-15T22:00:00Z", false)]
    public async Task Status_UsesOwnersLocalWindowAndDayAcrossUtcMidnight(string utc, bool active)
    {
        using var h = new Harness(22);
        h.User.SetTimeZone("America/Sao_Paulo");
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        var item = await h.Engine.GetCurrentAsync(h.User.Id, default);
        item.Should().NotBeNull();
        h.Clock.Now = DateTime.Parse(utc, null,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

        await AssertStatusReadOnly(h, item!.Id, active);
    }

    [Fact]
    public async Task Today_TheMorningLineStaysWhileItNamesAnOpenHabitAndTheWeeklyLineTakesOverAfterIt()
    {
        using var h = new Harness(8);
        h.SeedTrigger(ProactiveTrigger.WeeklyReview);
        await h.Run();
        (await h.Db.ProactiveItems.Select(i => i.Trigger).ToListAsync()).Should().Contain([ProactiveTrigger.WeeklyReview, ProactiveTrigger.MorningPlan]);

        (await h.Engine.GetCurrentAsync(h.User.Id, default))!.Trigger.Should().Be(ProactiveTrigger.MorningPlan);

        var habit = await h.Db.Habits.SingleAsync();
        h.Db.HabitLogs.Add(habit.Log(Today).Value);
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();
        (await h.Engine.GetCurrentAsync(h.User.Id, default))!.Trigger.Should().Be(ProactiveTrigger.WeeklyReview);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Status_IneligibleOwnerOrKillSwitchEndsActionability(bool disabled)
    {
        using var h = new Harness(19, lifetime: disabled);
        if (!disabled) h.User.StartTrial(h.Clock.Now.AddMinutes(1));
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        var item = await h.Engine.GetCurrentAsync(h.User.Id, default);
        item.Should().NotBeNull();
        if (disabled)
        {
            h.Db.AppFeatureFlags.Add(AppFeatureFlag.Create(FeatureFlagKeys.AiProactiveEngineDisabled, true));
            await h.Db.SaveChangesAsync();
            h.Flags.Invalidate();
        }
        h.Clock.Now = h.Clock.Now.AddMinutes(2);

        await AssertStatusReadOnly(h, item!.Id, false);
    }

    private static async Task AssertStatusReadOnly(Harness h, Guid itemId, bool? expected, Guid? userId = null)
    {
        var before = await h.Db.ProactiveItems.AsNoTracking().ToListAsync();
        h.Analytics.ClearReceivedCalls();
        h.Push.ClearReceivedCalls();

        (await h.Engine.IsItemActiveAsync(userId ?? h.User.Id, itemId, default)).Should().Be(expected);

        var after = await h.Db.ProactiveItems.AsNoTracking().ToListAsync();
        after.Should().BeEquivalentTo(before);
        h.Db.ChangeTracker.HasChanges().Should().BeFalse();
        h.Analytics.ReceivedCalls().Should().BeEmpty();
        h.Push.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(ProactiveTrigger.RestartAfterMiss, 8, 7, 12)]
    [InlineData(ProactiveTrigger.EveningCheckin, 19, 17, 22)]
    [InlineData(ProactiveTrigger.BusyCalendarDay, 8, 7, 11)]
    [InlineData(ProactiveTrigger.GoalBehind, 19, 8, 21)]
    [InlineData(ProactiveTrigger.WeeklyReview, 8, 7, 21)]
    [InlineData(ProactiveTrigger.MorningPlan, 6, 5, 12)]
    public async Task EachTrigger_RequiresItsConditionAndWindow(ProactiveTrigger trigger, int inside, int before, int after)
    {
        foreach (var (hour, condition, expected) in new[]
        {
            (inside, true, true), (before, true, false), (after, true, false), (inside, false, false)
        })
        {
            using var h = new Harness(hour);
            if (condition) h.SeedTrigger(trigger);
            await h.Run();
            h.Db.ProactiveItems.Any(i => i.Trigger == trigger).Should().Be(expected, $"{trigger} at {hour} with condition {condition}");
            if (expected && trigger == ProactiveTrigger.RestartAfterMiss)
            {
                var item = h.Db.ProactiveItems.Single(i => i.Trigger == trigger);
                using var facts = JsonDocument.Parse(item.FactsJson);
                facts.RootElement.GetProperty("HadScheduledHabitsYesterday").GetBoolean().Should().BeTrue();
                facts.RootElement.GetProperty("HadPositiveLogsYesterday").GetBoolean().Should().BeFalse();
                facts.RootElement.GetProperty("HadRecentActivity").GetBoolean().Should().BeTrue();
                facts.RootElement.GetProperty("HabitCount").GetInt32().Should().Be(1);
                item.Text.Should().Contain("1 habit");
            }
            if (!ProactiveRules.MayPush(trigger))
                h.Db.ProactiveItems.Any(i => i.Trigger == trigger && i.PushedAtUtc.HasValue).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Current_UsesPriorityAndCreditsLoggingFromAnotherSurface()
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        h.SeedTrigger(ProactiveTrigger.GoalBehind);
        await h.Run();
        var current = await h.Engine.GetCurrentAsync(h.User.Id, default);
        current!.Trigger.Should().Be(ProactiveTrigger.EveningCheckin);
        var shown = current.ShownAtUtc;
        (await h.Engine.GetCurrentAsync(h.User.Id, default))!.ShownAtUtc.Should().Be(shown);
        var habit = await h.Db.Habits.SingleAsync();
        var logged = habit.Log(Today, advanceDueDate: false);
        logged.IsSuccess.Should().BeTrue();
        h.Db.HabitLogs.Add(logged.Value);
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();
        (await h.Engine.GetCurrentAsync(h.User.Id, default))!.Trigger.Should().Be(ProactiveTrigger.GoalBehind);
        var evening = await h.Db.ProactiveItems.SingleAsync(i => i.Trigger == ProactiveTrigger.EveningCheckin);
        evening.ActedAtUtc.Should().NotBeNull();
        evening.EndReason.Should().Be(ProactiveEndReason.ConditionResolved);
    }

    [Fact]
    public async Task CalendarMorningAndEvening_OnlyMorningPushes_AndCalendarIsReadOnce()
    {
        using var h = new Harness(8);
        h.SeedTrigger(ProactiveTrigger.BusyCalendarDay);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        h.AtHour(9);
        await h.Run();
        h.AtHour(18);
        await h.Run();
        var items = await h.Db.ProactiveItems.ToListAsync();
        items.Single(i => i.Trigger == ProactiveTrigger.BusyCalendarDay).PushedAtUtc.Should().NotBeNull();
        items.Single(i => i.Trigger == ProactiveTrigger.EveningCheckin).PushedAtUtc.Should().BeNull();
        await h.Push.Received(1).SendToUserAsync(h.User.Id, "Orbit", Arg.Any<string>(), "/chat", Arg.Any<CancellationToken>());
        await h.Calendar.Received(1).FetchAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>?>(), null, Arg.Any<CancellationToken>());
        h.Db.Notifications.Count().Should().Be(1);
    }

    [Fact]
    public async Task BusyCalendar_DurationThresholdAndAllDayExclusion()
    {
        using var h = new Harness(8);
        h.SeedTrigger(ProactiveTrigger.BusyCalendarDay);
        h.Calendar.FetchAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>?>(), null, Arg.Any<CancellationToken>())
            .Returns([Event(8, 12)]);
        await h.Run();
        h.Db.ProactiveItems.Any(i => i.Trigger == ProactiveTrigger.BusyCalendarDay).Should().BeTrue();
        ProactiveEngineService.TimedRanges([Event(8, 12) with { StartTime = null }], Today, TimeZoneInfo.Utc).Should().BeEmpty();
    }

    [Fact]
    public void BusyCalendar_DurationCountsElapsedHoursAcrossDst()
    {
        var day = new DateOnly(2030, 11, 3);
        var item = Event(5, 9, day);
        var ranges = ProactiveEngineService.TimedRanges([item], day,
            TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
        ranges.Should().ContainSingle();
        (ranges[0].End - ranges[0].Start).TotalHours.Should().Be(4);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WeeklyReview_CountsChildHabitsButExcludesBadHabits(bool badHabit)
    {
        using var h = new Harness(8);
        h.User.SetWeekStartDay(1);
        Guid? parentId = null;
        if (!badHabit)
        {
            var parent = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, h.User.Id, "Routine", FrequencyUnit.Day, 1, Today.AddDays(1))).Value;
            h.Db.Habits.Add(parent);
            parentId = parent.Id;
        }
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, h.User.Id, "Read", FrequencyUnit.Day, 1,
            Today.AddDays(-20), IsBadHabit: badHabit, ParentHabitId: parentId,
            CreatedAtUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Value;
        h.Db.Habits.Add(habit);
        await h.Run();
        h.Db.ProactiveItems.Any(i => i.Trigger == ProactiveTrigger.WeeklyReview).Should().Be(!badHabit);
        h.Db.ProactiveItems.Any(i => i.Trigger == ProactiveTrigger.MorningPlan).Should().Be(!badHabit);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(19)]
    public async Task BadHabitOnly_WithRecentSlipAndAbstinenceYesterday_NeverPromptsStartingOrResuming(int hour)
    {
        using var h = new Harness(hour);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, h.User.Id, "Smoke", FrequencyUnit.Day, 1,
            Today.AddDays(-20), IsBadHabit: true,
            CreatedAtUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Value;
        var slip = habit.Log(Today.AddDays(-2), advanceDueDate: false);
        slip.IsSuccess.Should().BeTrue();
        slip.Value.IsSlip.Should().BeTrue();
        h.Db.Habits.Add(habit);

        await h.Run();

        h.Db.ProactiveItems.Should().BeEmpty();
        (await h.Engine.GetCurrentAsync(h.User.Id, default)).Should().BeNull();
        await h.Push.DidNotReceiveWithAnyArgs().SendToUserAsync(default, default!, default!, default!, default);
    }

    [Theory]
    [InlineData(2, false, false)]
    [InlineData(1, true, true)]
    public async Task RestartAfterMiss_OnlyCountsSuccessfulActivity(int slipDaysAgo, bool positiveActivity, bool restartExpected)
    {
        using var h = new Harness(8);
        var good = HabitFor(h.User.Id);
        if (positiveActivity) good.Log(Today.AddDays(-3), advanceDueDate: false).IsSuccess.Should().BeTrue();
        var bad = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, h.User.Id, "Smoke", FrequencyUnit.Day, 1,
            Today.AddDays(-20), IsBadHabit: true,
            CreatedAtUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Value;
        bad.Log(Today.AddDays(-slipDaysAgo), advanceDueDate: false).IsSuccess.Should().BeTrue();
        h.Db.Habits.AddRange(good, bad);

        await h.Run();

        h.Db.ProactiveItems.Any(i => i.Trigger == ProactiveTrigger.RestartAfterMiss).Should().Be(restartExpected);
        var morning = await h.Db.ProactiveItems.SingleAsync(i => i.Trigger == ProactiveTrigger.MorningPlan);
        JsonSerializer.Deserialize<ProactiveFacts>(morning.FactsJson)!.HabitTitles.Should().Equal(good.Title);
    }

    [Theory]
    [InlineData(8, 0, false)]
    [InlineData(19, 0, false)]
    [InlineData(8, 1, true)]
    [InlineData(19, 1, true)]
    public async Task FlexibleQuota_UsesTheOwnersWeekStartBeforePrompting(int hour, int weekStartDay, bool expected)
    {
        using var h = new Harness(hour);
        h.User.SetWeekStartDay(weekStartDay);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, h.User.Id, "Read", FrequencyUnit.Week, 1,
            Today.AddDays(-20),
            CreatedAtUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Value;
        habit.Log(Today.AddDays(-1), advanceDueDate: false, weekStartDay: weekStartDay).IsSuccess.Should().BeTrue();
        h.Db.Habits.Add(habit);

        await h.Run();

        var trigger = hour == 8 ? ProactiveTrigger.MorningPlan : ProactiveTrigger.EveningCheckin;
        h.Db.ProactiveItems.Any(i => i.Trigger == trigger).Should().Be(expected);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(19)]
    public async Task Current_ResolvesFlexibleItemWhenQuotaIsMetOnAnotherDay(int hour)
    {
        using var h = new Harness(hour);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, h.User.Id, "Read", FrequencyUnit.Week, 1,
            Today.AddDays(-20),
            CreatedAtUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Value;
        h.Db.Habits.Add(habit);
        await h.Run();
        var current = await h.Engine.GetCurrentAsync(h.User.Id, default);
        current.Should().NotBeNull();
        current!.Trigger.Should().Be(hour == 8 ? ProactiveTrigger.MorningPlan : ProactiveTrigger.EveningCheckin);
        habit = await h.Db.Habits.SingleAsync();
        var log = habit.Log(Today.AddDays(-1), advanceDueDate: false, weekStartDay: 0);
        log.IsSuccess.Should().BeTrue();
        h.Db.HabitLogs.Add(log.Value);
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();

        (await h.Engine.GetCurrentAsync(h.User.Id, default)).Should().BeNull();

        var ended = await h.Db.ProactiveItems.SingleAsync(i => i.Id == current.Id);
        ended.EndReason.Should().Be(ProactiveEndReason.ConditionResolved);
        ended.ActedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task CalendarFailure_IsSkippedAndNotRetriedThatMorning()
    {
        using var h = new Harness(8);
        h.SeedTrigger(ProactiveTrigger.BusyCalendarDay);
        h.Calendar.FetchAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>?>(), null, Arg.Any<CancellationToken>())
            .Returns<List<CalendarEventItem>>(_ => throw new InvalidOperationException("Unavailable"));
        await h.Run();
        h.AtHour(9);
        await h.Run();
        h.Db.ProactiveItems.Any(i => i.Trigger == ProactiveTrigger.BusyCalendarDay).Should().BeFalse();
        await h.Calendar.Received(1).FetchAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>?>(), null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(22)]
    [InlineData(23)]
    public async Task QuietHours_NeverPush(int hour)
    {
        using var h = new Harness(hour);
        h.SeedTrigger(ProactiveTrigger.MorningPlan);
        await h.Run();
        h.Db.ProactiveItems.Any(i => i.PushedAtUtc.HasValue).Should().BeFalse();
        await h.Push.DidNotReceiveWithAnyArgs().SendToUserAsync(default, default!, default!, default!, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThreeIgnoredItems_RestForSevenDays_EngagementResetsTheCount(bool engaged)
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        for (var daysAgo = 3; daysAgo >= 1; daysAgo--)
        {
            var now = Today.AddDays(-daysAgo).ToDateTime(new TimeOnly(19, 0), DateTimeKind.Utc);
            var item = Item(h.User.Id, ProactiveTrigger.EveningCheckin, DateOnly.FromDateTime(now), now);
            item.Show(now);
            if (engaged && daysAgo == 2) item.Open(now.AddMinutes(1));
            item.End(ProactiveEndReason.WindowClosed, now.AddHours(3));
            h.Db.ProactiveItems.Add(item);
        }
        await h.Run();
        h.Db.ProactiveItems.Any(i => i.LocalDate == Today).Should().Be(engaged);
        if (!engaged)
        {
            h.Clock.Now = Today.AddDays(6).ToDateTime(new TimeOnly(21, 0), DateTimeKind.Utc);
            await h.Run();
            h.Db.ProactiveItems.Any(i => i.LocalDate == Today.AddDays(6)).Should().BeFalse();
            h.Clock.Now = Today.AddDays(7).ToDateTime(new TimeOnly(19, 0), DateTimeKind.Utc);
            await h.Run();
            h.Db.ProactiveItems.Any(i => i.LocalDate == Today.AddDays(7)).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task StoredSetting_ControlsPushButNotItems(bool? choice, bool pushes)
    {
        using var h = new Harness(19);
        if (choice.HasValue) h.User.SetProactiveAiEnabled(choice.Value);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        h.Db.ProactiveItems.Count().Should().Be(1);
        h.Db.ProactiveItems.Single().PushedAtUtc.HasValue.Should().Be(pushes);
        h.Db.Users.Single().ProactiveAiEnabled.Should().Be(choice ?? true);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task BonusProEligibility_UsesIndependentExpiry(int daysUntilExpiry, bool eligible)
    {
        using var h = new Harness(19, lifetime: false);
        h.User.StartTrial(h.Clock.Now.AddDays(-1));
        var grantClock = new FixedClock(h.Clock.Now.AddDays(daysUntilExpiry - AppConstants.ReferralBonusProDays));
        var user = User.Create("Bonus", "bonus@example.com", grantClock).Value;
        user.StartTrial(h.Clock.Now.AddDays(-1));
        user.GrantBonusProDays(AppConstants.ReferralBonusProDays);
        h.Db.Users.Add(user);
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();

        var batch = await h.Engine.LoadAsync(null, h.Clock.Now, CancellationToken.None);

        batch.Users.Select(account => account.Id).Should().BeEquivalentTo(eligible ? new[] { user.Id } : []);
    }

    [Fact]
    public async Task TrialIsEligible_FreeAndExpiredTrialAreNot()
    {
        using var h = new Harness(19, lifetime: false);
        h.User.StartTrial(h.Clock.Now.AddDays(1));
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        var free = User.Create("Free", "free@example.com").Value;
        free.StartTrial(h.Clock.Now.AddDays(-1));
        h.Db.Users.Add(free);
        h.Db.Habits.Add(HabitFor(free.Id));
        await h.Run();
        h.Db.ProactiveItems.Select(i => i.UserId).Distinct().Should().Equal(h.User.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KillSwitch_DisablesItemsAndPushAndCurrent(bool globallyDisabled)
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        var other = AddEligibleAccount(h);
        h.Db.Habits.Add(HabitFor(other.Id));
        h.Db.AppFeatureFlags.Add(AppFeatureFlag.Create(FeatureFlagKeys.AiProactiveEngineDisabled, globallyDisabled));
        h.Db.AppFeatureFlagAccounts.Add(AppFeatureFlagAccount.Create(FeatureFlagKeys.AiProactiveEngineDisabled, h.User.Id));
        await h.Run();

        (await h.Flags.ResolveForUserAsync(h.User.Id)).Should().Contain(f =>
            f.Key == FeatureFlagKeys.AiProactiveEngineDisabled && f.Enabled);
        var expected = globallyDisabled ? Array.Empty<Guid>() : [other.Id];
        h.Db.ProactiveItems.Select(i => i.UserId).Should().BeEquivalentTo(expected);
        h.Db.Notifications.Select(n => n.UserId).Should().BeEquivalentTo(expected);
        await h.Push.DidNotReceive().SendToUserAsync(h.User.Id, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await h.Push.Received(globallyDisabled ? 0 : 1).SendToUserAsync(other.Id, "Orbit", Arg.Any<string>(), "/chat", Arg.Any<CancellationToken>());
        (await h.Engine.GetCurrentAsync(h.User.Id, default)).Should().BeNull();
    }

    [Fact]
    public async Task CurrentAndStatus_AccountKillSwitchHidesExistingItemsOnlyForTargetedAccount()
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        var other = AddEligibleAccount(h);
        h.Db.Habits.Add(HabitFor(other.Id));
        await h.Run();
        var targetedItem = await h.Engine.GetCurrentAsync(h.User.Id, default);
        var otherItem = await h.Engine.GetCurrentAsync(other.Id, default);
        targetedItem.Should().NotBeNull();
        otherItem.Should().NotBeNull();
        h.Db.AppFeatureFlags.Add(AppFeatureFlag.Create(FeatureFlagKeys.AiProactiveEngineDisabled, false));
        h.Db.AppFeatureFlagAccounts.Add(AppFeatureFlagAccount.Create(FeatureFlagKeys.AiProactiveEngineDisabled, h.User.Id));
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();
        h.Flags.Invalidate();

        await AssertStatusReadOnly(h, targetedItem!.Id, false);
        await AssertStatusReadOnly(h, otherItem!.Id, true, other.Id);
        (await h.Engine.GetCurrentAsync(h.User.Id, default)).Should().BeNull();
        (await h.Engine.GetCurrentAsync(other.Id, default))!.Id.Should().Be(otherItem.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Calendar_UsesGlobalOrAccountEligibility(bool globallyEnabled)
    {
        using var h = new Harness(8);
        h.SeedTrigger(ProactiveTrigger.BusyCalendarDay);
        var other = AddEligibleAccount(h);
        other.SetGoogleTokens("other-access", "other-refresh");
        (await h.Db.AppFeatureFlags.SingleAsync(f => f.Key == FeatureFlagKeys.CalendarIntegration)).SetEnabled(globallyEnabled);
        h.Db.AppFeatureFlagAccounts.Add(AppFeatureFlagAccount.Create(FeatureFlagKeys.CalendarIntegration, h.User.Id));
        await h.Run();

        var expected = globallyEnabled ? new[] { h.User.Id, other.Id } : [h.User.Id];
        h.Db.ProactiveItems.Should().OnlyContain(i => i.Trigger == ProactiveTrigger.BusyCalendarDay);
        h.Db.ProactiveItems.Select(i => i.UserId).Should().BeEquivalentTo(expected);
        h.Db.Notifications.Select(n => n.UserId).Should().BeEquivalentTo(expected);
        h.Db.ProactiveCalendarDays.Select(d => d.UserId).Should().BeEquivalentTo(expected);
        await h.Calendar.Received(expected.Length).FetchAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>?>(), null, Arg.Any<CancellationToken>());
        foreach (var id in expected)
            await h.Push.Received(1).SendToUserAsync(id, "Orbit", Arg.Any<string>(), "/chat", Arg.Any<CancellationToken>());
        foreach (var id in expected)
        {
            var current = await h.Engine.GetCurrentAsync(id, default);
            current.Should().NotBeNull();
            await AssertStatusReadOnly(h, current!.Id, true, id);
        }
        if (!globallyEnabled)
        {
            (await h.Engine.GetCurrentAsync(other.Id, default)).Should().BeNull();
            await h.Push.DidNotReceive().SendToUserAsync(other.Id, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task Calendar_AccountKillSwitchSkipsOnlyTargetedAccount()
    {
        using var h = new Harness(8);
        h.SeedTrigger(ProactiveTrigger.BusyCalendarDay);
        var other = AddEligibleAccount(h);
        other.SetGoogleTokens("other-access", "other-refresh");
        h.Db.AppFeatureFlags.Add(AppFeatureFlag.Create(FeatureFlagKeys.AiProactiveEngineDisabled, false));
        h.Db.AppFeatureFlagAccounts.Add(AppFeatureFlagAccount.Create(FeatureFlagKeys.AiProactiveEngineDisabled, h.User.Id));
        await h.Run();

        h.Db.ProactiveItems.Should().ContainSingle().Which.UserId.Should().Be(other.Id);
        h.Db.Notifications.Should().ContainSingle().Which.UserId.Should().Be(other.Id);
        h.Db.ProactiveCalendarDays.Should().ContainSingle().Which.UserId.Should().Be(other.Id);
        await h.Push.DidNotReceive().SendToUserAsync(h.User.Id, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await h.Push.Received(1).SendToUserAsync(other.Id, "Orbit", Arg.Any<string>(), "/chat", Arg.Any<CancellationToken>());
        await h.Calendar.Received(1).FetchAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>?>(), null, Arg.Any<CancellationToken>());
    }

    private static User AddEligibleAccount(Harness h)
    {
        var user = User.Create("Other", "other@example.com").Value;
        user.GrantLifetimePro();
        user.SetTimeZone("UTC");
        user.SetWeekStartDay(0);
        h.Db.Users.Add(user);
        return user;
    }

    [Fact]
    public async Task Outcomes_AreOwnerOnlyAndIdempotent()
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        var item = h.Db.ProactiveItems.Single();
        await h.Engine.GetCurrentAsync(h.User.Id, default);
        h.Clock.Now = h.Clock.Now.AddMinutes(5);
        (await h.Engine.RecordOutcomeAsync(Guid.NewGuid(), item.Id, false, default)).ErrorCode.Should().Be(ErrorCodes.ProactiveItemNotFound);
        (await h.Engine.RecordOutcomeAsync(Guid.NewGuid(), item.Id, true, default)).ErrorCode.Should().Be(ErrorCodes.ProactiveItemNotFound);
        (await h.Engine.RecordOutcomeAsync(h.User.Id, item.Id, false, default)).IsSuccess.Should().BeTrue();
        var opened = item.OpenedAtUtc;
        h.AtHour(20);
        await h.Engine.RecordOutcomeAsync(h.User.Id, item.Id, false, default);
        item.OpenedAtUtc.Should().Be(opened);
        await h.Engine.RecordOutcomeAsync(h.User.Id, item.Id, true, default);
        var acted = item.ActedAtUtc;
        h.AtHour(21);
        await h.Engine.RecordOutcomeAsync(h.User.Id, item.Id, true, default);
        item.ActedAtUtc.Should().Be(acted);
        item.EndReason.Should().Be(ProactiveEndReason.Acted);
        h.Analytics.Received(1).CaptureUserEvent(h.User.Id, "astra_proactive_item_created", Arg.Any<string>(),
            Arg.Is<IReadOnlyDictionary<string, object>?>(p => p != null && (bool)p["pushed"]));
        h.Analytics.Received(1).CaptureUserEvent(h.User.Id, "astra_proactive_item_ended", Arg.Any<string>(),
            Arg.Is<IReadOnlyDictionary<string, object>?>(p => p != null && (string)p["outcome"] == "acted"
                && (double)p["minutes_from_shown_to_opened"] == 5));
        (await h.Engine.GetCurrentAsync(h.User.Id, default)).Should().BeNull();
    }

    [Theory]
    [InlineData(22, ProactiveEndReason.WindowClosed)]
    [InlineData(43, ProactiveEndReason.DayEnded)]
    public async Task Items_EndWhenWindowOrDayCloses(int hours, ProactiveEndReason reason)
    {
        using var h = new Harness(19);
        h.SeedTrigger(ProactiveTrigger.EveningCheckin);
        await h.Run();
        h.Clock.Now = Today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddHours(hours);
        (await h.Engine.GetCurrentAsync(h.User.Id, default)).Should().BeNull();
        h.Db.ProactiveItems.Single().EndReason.Should().Be(reason);
    }

    [Fact]
    public async Task GoalCooldown_IsPerGoalAndLocalDate()
    {
        using var h = new Harness(19);
        var goal = h.SeedGoal();
        var now = h.Clock.Now.AddDays(-2);
        var old = Item(h.User.Id, ProactiveTrigger.GoalBehind, Today.AddDays(-2), now, goal.Id);
        old.Act(now);
        h.Db.ProactiveItems.Add(old);
        await h.Run();
        h.Db.ProactiveItems.Count().Should().Be(1);
        h.Clock.Now = h.Clock.Now.AddDays(1);
        await h.Run();
        h.Db.ProactiveItems.Count().Should().Be(2);
    }

    [Theory]
    [InlineData("America/New_York", "2030-11-03T12:00:00Z", false)]
    [InlineData("America/New_York", "2030-11-03T13:00:00Z", true)]
    [InlineData("America/New_York", "2030-03-10T11:00:00Z", false)]
    [InlineData("America/New_York", "2030-03-10T12:00:00Z", true)]
    [InlineData("invalid/zone", "2030-10-14T07:00:00Z", false)]
    [InlineData("invalid/zone", "2030-10-14T08:00:00Z", true)]
    public async Task WindowsAndQuietHours_UseLocalClockAcrossDstAndInvalidZones(string zone, string utc, bool pushExpected)
    {
        using var h = new Harness(8);
        h.User.SetTimeZone(zone);
        h.Clock.Now = DateTime.Parse(utc, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(h.Clock.Now, TimeZoneHelper.FindTimeZone(zone)));
        h.SeedTrigger(ProactiveTrigger.BusyCalendarDay);
        h.Calendar.FetchAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>?>(), null, Arg.Any<CancellationToken>())
            .Returns(Enumerable.Range(0, 4).Select(i => Event(14 + i, 15 + i, day)).ToList());
        await h.Run();
        h.Db.ProactiveItems.Any(i => i.PushedAtUtc.HasValue).Should().Be(pushExpected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HourlyRun_ReadCountScalesWithPagesAndNotAccounts(bool accountTargets)
    {
        var small = await CountReads(10, accountTargets);
        var fullPage = await CountReads(400, accountTargets);
        var large = await CountReads(1000, accountTargets);
        fullPage.Should().Be(small);
        large.Should().Be(small + 12);
        small.Should().BeGreaterThan(0);
    }

    private static async Task<int> CountReads(int count, bool accountTargets)
    {
        var interceptor = new CountingDbCommandInterceptor();
        using var h = new Harness(19, interceptor);
        h.Db.Users.Remove(h.User);
        if (accountTargets)
            h.Db.AppFeatureFlags.Add(AppFeatureFlag.Create(FeatureFlagKeys.AiProactiveEngineDisabled, false));
        for (var i = 0; i < count; i++)
        {
            var user = User.Create("Person", $"person{i}@example.com").Value;
            user.GrantLifetimePro();
            user.SetWeekStartDay(0);
            h.Db.Users.Add(user);
            h.Db.Habits.Add(HabitFor(user.Id));
            if (accountTargets && i % 2 == 0)
                h.Db.AppFeatureFlagAccounts.Add(AppFeatureFlagAccount.Create(FeatureFlagKeys.AiProactiveEngineDisabled, user.Id));
        }
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();
        interceptor.Reset();
        await h.Engine.EvaluateAsync(default);
        var queries = interceptor.SelectCommandCount;
        interceptor.Commands.Where(command => command.Sql.Contains("FROM \"Users\"", StringComparison.Ordinal))
            .Should().OnlyContain(command => command.Rows <= 400);
        h.Db.ProactiveItems.Count().Should().Be(accountTargets ? count / 2 : count);
        return queries;
    }

    internal static ProactiveItem Item(Guid userId, ProactiveTrigger trigger, DateOnly date, DateTime now, Guid? goalId = null) =>
        ProactiveItem.Create(userId, trigger, date, "{}", "Text.", "Action", "Prompt", now, goalId);

    private static Habit HabitFor(Guid userId) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId, "Read", FrequencyUnit.Day, 1,
        Today.AddDays(-20), CreatedAtUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Value;

    private static CalendarEventItem Event(int start, int end, DateOnly? day = null) => new(
        $"event-{start}", "Meeting", null, (day ?? Today).ToString("yyyy-MM-dd"), $"{start}:00", $"{end}:00", false, null, [],
        (day ?? Today).ToDateTime(new TimeOnly(start, 0), DateTimeKind.Utc),
        EndUtc: (day ?? Today).ToDateTime(new TimeOnly(end, 0), DateTimeKind.Utc));

    internal static IBackgroundJobClient ExecutingJobs(IPushNotificationService push)
    {
        var jobs = Substitute.For<IBackgroundJobClient>();
        jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns(call =>
        {
            var args = call.Arg<Job>().Args;
            new ProactivePushJob(push).ExecuteAsync((Guid)args[0], (string)args[1], default).GetAwaiter().GetResult();
            return Guid.NewGuid().ToString();
        });
        return jobs;
    }

    internal sealed class FixedClock(DateTime now) : TimeProvider
    {
        public DateTime Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    private sealed class CapturingLogger : ILogger<ProactiveEngineService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    internal sealed class Harness : IDisposable
    {
        private readonly SqliteOrbitDbContextFactory _factory;
        private readonly MemoryCache _flagCache = new(new MemoryCacheOptions());
        public OrbitDbContext Db => _factory.Context;
        public User User { get; } = User.Create("Alex", "alex@example.com").Value;
        public FixedClock Clock { get; }
        public ICalendarEventFetcher Calendar { get; } = Substitute.For<ICalendarEventFetcher>();
        public IPushNotificationService Push { get; } = Substitute.For<IPushNotificationService>();
        public IProductAnalytics Analytics { get; } = Substitute.For<IProductAnalytics>();
        public IProactiveCheckinMessageService Messages { get; } = Substitute.For<IProactiveCheckinMessageService>();
        public ProactiveEngineService Engine { get; }
        public FeatureFlagService Flags { get; }

        public Harness(int hour, CountingDbCommandInterceptor? interceptor = null, bool lifetime = true,
            ILogger<ProactiveEngineService>? logger = null)
        {
            _factory = interceptor is null ? new() : new(interceptor);
            Clock = new(Today.ToDateTime(new TimeOnly(hour, 0), DateTimeKind.Utc));
            if (lifetime) User.GrantLifetimePro();
            User.SetTimeZone("UTC");
            User.SetWeekStartDay(0);
            Db.Users.Add(User);
            Messages.GenerateAsync(Arg.Any<ProactiveFacts>(), Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(call => AiProactiveCheckinMessageService.Template(call.Arg<ProactiveFacts>(), call.Arg<string>()));
            var tokens = Substitute.For<IGoogleTokenService>();
            tokens.GetValidAccessTokenAsync(Arg.Any<User>(), Arg.Any<CancellationToken>()).Returns("access");
            tokens.TryRefreshAsync(Arg.Any<User>(), Arg.Any<CancellationToken>()).Returns(new GoogleTokenRefreshOutcome("access", GoogleTokenRefreshResult.Success, null));
            var dates = new UserDateService(Substitute.For<IGenericRepository<User>>(),
                new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), Clock, Substitute.For<IUnitOfWork>());
            Flags = new(Db, _flagCache, Substitute.For<Microsoft.Extensions.Hosting.IHostEnvironment>(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            Engine = new(Db, Clock, Messages, ExecutingJobs(Push), Calendar, tokens, Analytics, dates, Flags,
                logger ?? NullLogger<ProactiveEngineService>.Instance);
        }

        public void AtHour(int hour) => Clock.Now = Today.ToDateTime(new TimeOnly(hour, 0), DateTimeKind.Utc);
        public async Task Run()
        {
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            await Engine.EvaluateAsync(default);
        }

        public List<Habit> SeedNestedRoutine()
        {
            Habit Add(string title, Guid? parent = null, bool logged = false,
                HabitSchedule schedule = HabitSchedule.Recurring, bool bad = false, bool checklist = false)
            {
                var habit = Habit.Create(new HabitCreateParams(schedule, User.Id, title,
                    schedule == HabitSchedule.Recurring ? FrequencyUnit.Day : null,
                    schedule == HabitSchedule.Recurring ? 1 : null, Today.AddDays(-20),
                    ParentHabitId: parent, IsBadHabit: bad,
                    ChecklistItems: checklist ? Enumerable.Range(1, 5).Select(i => new ChecklistItem($"Pill {i}", false)).ToList() : null,
                    CreatedAtUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Value;
                if (logged) habit.Log(Today, advanceDueDate: false).IsSuccess.Should().BeTrue();
                Db.Habits.Add(habit);
                return habit;
            }
            var meals = Add("Meals");
            var dinner = Add("Dinner", meals.Id);
            Add("Breakfast", meals.Id, logged: true);
            var postLunch = Add("Post Lunch");
            var creatine = Add("Creatine", postLunch.Id);
            var beforeBed = Add("Before Bed");
            var selfCare = Add("Self care", beforeBed.Id);
            var pills = Add("Pills", selfCare.Id, checklist: true);
            Add("Wash", selfCare.Id, logged: true);
            Add("Smoke", bad: true);
            Add("Ideas", schedule: HabitSchedule.General);
            Add("Finished task", logged: true, schedule: HabitSchedule.OneTime);
            return [dinner, creatine, pills];
        }

        public Goal SeedGoal()
        {
            var goal = Goal.Create(new Goal.CreateGoalParams(User.Id, "Learn", 10, "lessons", Deadline: Today.AddDays(-1))).Value;
            Db.Goals.Add(goal);
            return goal;
        }

        public void SeedTrigger(ProactiveTrigger trigger)
        {
            switch (trigger)
            {
                case ProactiveTrigger.GoalBehind: SeedGoal(); break;
                case ProactiveTrigger.BusyCalendarDay:
                    User.SetGoogleTokens("access", "refresh");
                    Calendar.FetchAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>?>(), null, Arg.Any<CancellationToken>())
                        .Returns(Enumerable.Range(0, 4).Select(i => Event(9 + i, 10 + i)).ToList());
                    break;
                default:
                    if (trigger == ProactiveTrigger.WeeklyReview) User.SetWeekStartDay(1);
                    var habit = HabitFor(User.Id);
                    if (trigger == ProactiveTrigger.RestartAfterMiss)
                        habit.Log(Today.AddDays(-2), advanceDueDate: false);
                    Db.Habits.Add(habit);
                    break;
            }
        }

        public void Dispose()
        {
            _flagCache.Dispose();
            _factory.Dispose();
        }
    }
}
