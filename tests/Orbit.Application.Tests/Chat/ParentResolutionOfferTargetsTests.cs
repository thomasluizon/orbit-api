using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed class ParentResolutionOfferTargetsTests
{
    private static readonly Guid UserId = Guid.NewGuid(), UnownedId = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 11, 30), PriorDay = new(2026, 11, 28);
    private static readonly Habit FirstHabit = CreateHabit("Drink water", "Morning"), SecondHabit = CreateHabit("Stretch");
    private static readonly Guid FirstId = FirstHabit.Id, SecondId = SecondHabit.Id;

    private static string J(string json) => json.Replace('\'', '"');

    private static PendingAgentOperationExecution Op(string operationId, string json) =>
        new(Guid.NewGuid(), AgentCapabilityIds.HabitsWrite, operationId,
            JsonDocument.Parse(J(json)).RootElement, AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation);

    private static string Member(string operationId, string argsJson) =>
        $"{{'PendingOperationId':'{Guid.NewGuid()}','OperationId':'{operationId}','Arguments':{argsJson},'PreviewFingerprint':'fp'}}";

    private static Habit CreateHabit(string title, string? tag = null)
    {
        var habit = Habit.Create(new(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, Today)).Value;
        if (tag is not null) habit.AddTag(Tag.Create(UserId, tag, "#7c3aed").Value);
        return habit;
    }

    public static TheoryData<string, string, (Guid HabitId, DateOnly Date, bool IsSkip)[]> ValidTargetCases => new()
    {
        { "log_habit", $"{{'habit_id':'{FirstId}'}}", [(FirstId, Today, false)] },
        { "skip_habit", $"{{'habit_id':'{FirstId}','date':'2026-11-28'}}", [(FirstId, PriorDay, true)] },
        { "bulk_log_habits", $"{{'habit_ids':['{SecondId}','{UnownedId}','{FirstId}','{SecondId}']}}", [(SecondId, Today, false), (FirstId, Today, false)] },
        { "bulk_log_habits", $"{{'habit_ids':['{FirstId}'],'dates':['2026-11-30','2026-11-28']}}", [(FirstId, PriorDay, false), (FirstId, Today, false)] },
        { "bulk_log_habits", $"{{'revised_items':[{{'habit_id':'{SecondId}','date':'2026-11-28'}},{{'habit_id':'{FirstId}','date':'2026-11-30'}}]}}", [(SecondId, PriorDay, false), (FirstId, Today, false)] },
        { "bulk_skip_habits", $"{{'revised_items':[{{'habit_id':'{FirstId}','date':'2026-11-28'}}]}}", [(FirstId, PriorDay, true)] },
        { "bulk_log_habits", "{'filter':{'all':true}}", [(FirstId, Today, false), (SecondId, Today, false)] },
        { "bulk_skip_habits", "{'filter':{'tag':'morning'},'date':'2026-11-28'}", [(FirstId, PriorDay, true)] }
    };

    public static TheoryData<string, string> InvalidTargetCases => new()
    {
        { "update_habit", $"{{'habit_id':'{FirstId}'}}" }, { "log_habit", "[]" }, { "log_habit", "{}" }, { "log_habit", "{'habit_id':123}" },
        { "log_habit", "{'habit_id':'bad'}" }, { "log_habit", $"{{'habit_id':'{Guid.Empty}'}}" }, { "log_habit", $"{{'habit_id':'{FirstId}','date':'bad'}}" },
        { "skip_habit", $"{{'habit_id':'{FirstId}','date':123}}" }, { "bulk_log_habits", "[]" }, { "bulk_log_habits", "{}" }, { "bulk_log_habits", "{'habit_ids':'x'}" },
        { "bulk_log_habits", "{'habit_ids':[]}" }, { "bulk_log_habits", $"{{'habit_ids':['{FirstId}','bad']}}" }, { "bulk_log_habits", $"{{'habit_ids':['{FirstId}'],'dates':[]}}" },
        { "bulk_log_habits", $"{{'habit_ids':['{FirstId}'],'dates':['bad']}}" }, { "bulk_log_habits", $"{{'habit_ids':['{FirstId}'],'dates':'2026-11-30'}}" },
        { "bulk_log_habits", $"{{'habit_ids':['{FirstId}'],'dates':['2026-11-30'],'date':'2026-11-30'}}" }, { "bulk_log_habits", "{'revised_items':[]}" },
        { "bulk_log_habits", $"{{'revised_items':[{{'habit_id':'{FirstId}','date':'bad'}}]}}" }, { "bulk_log_habits", "{'filter':{'tag':'none'}}" },
        { "bulk_log_habits", "{'filter':{'all':true,'habit_ids':['x']}}" }, { "bulk_log_habits", $"{{'filter':{{'all':true}},'habit_ids':['{FirstId}']}}" },
        { AccountChangeSet.OperationName, "{}" }, { AccountChangeSet.OperationName, $"{{'operations':[{Member("update_habit", $"{{'habit_id':'{FirstId}'}}")}]}}" }
    };

    [Theory, MemberData(nameof(ValidTargetCases))]
    public void Read_ResolvesLogAndSkipShapesInItemOrder(
        string operationId, string json, (Guid HabitId, DateOnly Date, bool IsSkip)[] expected)
    {
        var execution = Op(operationId, json);

        ParentResolutionOfferTargets.Read(execution, [FirstHabit, SecondHabit], Today).Should().Equal(expected);
        ParentResolutionOfferTargets.NeedsTags(execution).Should().Be(json.Contains("'tag':", StringComparison.Ordinal));
    }

    [Theory, MemberData(nameof(InvalidTargetCases))]
    public void Read_ReturnsEmptyOnUnsupportedOrMalformedInput(string operationId, string json) =>
        ParentResolutionOfferTargets.Read(Op(operationId, json), [FirstHabit], Today).Should().BeEmpty();

    [Fact]
    public void Read_HandlesAccountChangeSetWithCombinedUpdateAndMultipleSkipsInMemberOrder()
    {
        var habits = new[] { FirstHabit, SecondHabit };
        var skipPlusUpdate = Op(AccountChangeSet.OperationName,
            $"{{'operations':[{Member("update_habit", $"{{'habit_id':'{FirstId}'}}")},{Member("skip_habit", $"{{'habit_id':'{SecondId}','date':'2026-11-28'}}")}]}}");
        var twoSkips = Op(AccountChangeSet.OperationName,
            $"{{'operations':[{Member("skip_habit", $"{{'habit_id':'{SecondId}','date':'2026-11-28'}}")},{Member("skip_habit", $"{{'habit_id':'{FirstId}'}}")}]}}");
        var skipThenLog = Op(AccountChangeSet.OperationName,
            $"{{'operations':[{Member("skip_habit", $"{{'habit_id':'{FirstId}'}}")},{Member("log_habit", $"{{'habit_id':'{SecondId}','date':'2026-11-28'}}")}]}}");

        ParentResolutionOfferTargets.Read(skipPlusUpdate, habits, Today).Should().Equal((SecondId, PriorDay, true));
        ParentResolutionOfferTargets.Read(twoSkips, habits, Today).Should().Equal((SecondId, PriorDay, true), (FirstId, Today, true));
        ParentResolutionOfferTargets.Read(skipThenLog, habits, Today).Should().Equal((FirstId, Today, true), (SecondId, PriorDay, false));
    }

    [Fact]
    public async Task BuildSnapshotAsync_ProjectsGeneralFlexibleOneTimeAndSkippedChildrenForDecision()
    {
        var reader = Substitute.For<IHabitScheduleLogReader>();
        (await ParentResolutionOfferTargets.BuildSnapshotAsync([], Today, Today, 1, reader)).Should().BeEmpty();

        var parent = Habit.Create(new(HabitSchedule.Recurring, UserId, "Morning routine", FrequencyUnit.Day, 1, Today)).Value;
        var general = Habit.Create(new(HabitSchedule.General, UserId, "Journal", null, null, Today, ParentHabitId: parent.Id)).Value;
        var flexible = Habit.Create(new(HabitSchedule.Flexible, UserId, "Run", FrequencyUnit.Week, 2, Today.AddDays(-2), ParentHabitId: parent.Id)).Value;
        var flexibleSkipped = Habit.Create(new(HabitSchedule.Flexible, UserId, "Swim", FrequencyUnit.Week, 1, Today, ParentHabitId: parent.Id)).Value;
        var skippedToday = Habit.Create(new(HabitSchedule.Recurring, UserId, "Meditate", FrequencyUnit.Day, 1, Today, ParentHabitId: parent.Id)).Value;
        skippedToday.AdvanceDueDate(Today);
        var overdueSkipped = Habit.Create(new(HabitSchedule.Recurring, UserId, "Floss", FrequencyUnit.Day, 2, Today.AddDays(-1), ParentHabitId: parent.Id)).Value;
        overdueSkipped.AdvanceDueDate(Today);
        var oneTimeSkipped = Habit.Create(new(HabitSchedule.OneTime, UserId, "Pay bill", null, null, Today, ParentHabitId: parent.Id)).Value;
        oneTimeSkipped.PostponeTo(Today.AddDays(1));
        var oldAnchor = Today.AddDays(-AppConstants.MaxReadRangeDays - 4);
        var olderRecurring = Habit.Create(new(HabitSchedule.Recurring, UserId, "Backup", FrequencyUnit.Day, 1, oldAnchor, ParentHabitId: parent.Id)).Value;
        var habits = new[] { parent, general, flexible, flexibleSkipped, skippedToday, overdueSkipped, oneTimeSkipped, olderRecurring };

        reader.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Today, Arg.Any<CancellationToken>())
            .Returns([new HabitScheduleLogDay(general.Id, Today, 1, 0, true), new HabitScheduleLogDay(flexible.Id, Today.AddDays(-1), 1, 0, true), new HabitScheduleLogDay(flexibleSkipped.Id, Today, 0, 1, true), new HabitScheduleLogDay(olderRecurring.Id, Today, 1, 0, true)]);
        reader.ReadResolvedDueDateIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>(), Arg.Any<DateOnly?>())
            .Returns(new HashSet<Guid> { olderRecurring.Id });

        var skippedIds = new HashSet<Guid> { skippedToday.Id, overdueSkipped.Id, oneTimeSkipped.Id };
        var openFlexSnapshot = await ParentResolutionOfferTargets.BuildSnapshotAsync(habits, Today, Today, 0, reader, skippedIds);
        ParentResolutionOffer.Decide(openFlexSnapshot, parent.Id).Should().BeNull();

        reader.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Today, Arg.Any<CancellationToken>())
            .Returns([new HabitScheduleLogDay(general.Id, Today, 1, 0, true), new HabitScheduleLogDay(flexible.Id, Today, 1, 0, true), new HabitScheduleLogDay(flexibleSkipped.Id, Today, 0, 1, true), new HabitScheduleLogDay(olderRecurring.Id, Today, 1, 0, true)]);
        var readySnapshot = await ParentResolutionOfferTargets.BuildSnapshotAsync(habits, Today, Today, 0, reader, skippedIds);

        ParentResolutionOffer.Decide(readySnapshot, parent.Id).Should().Be(new ParentResolution(parent.Id, "Morning routine", false, false));
    }
}
