using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Habits.Services;

public class HabitAppListOrderTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateTime Start = new(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);

    private static Habit Create(string title, int? position, int minutes, Guid? parent = null) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, title, null, null,
            DueDate: new DateOnly(2026, 11, 1), ParentHabitId: parent, Position: position,
            CreatedAtUtc: Start.AddMinutes(minutes))).Value;

    private static (Habit Older, Habit Newer) CreateCreationTiePair(
        string title, int? position, int olderMinutes, int newerMinutes, Guid? parent = null)
    {
        while (true)
        {
            var older = Create(title, position, olderMinutes, parent);
            var newer = Create(title, position, newerMinutes, parent);
            if (newer.Id.CompareTo(older.Id) < 0)
                return (older, newer);
        }
    }

    [Fact]
    public void Order_IsDepthFirstAndOrdersEachLevelByPositionThenCreation()
    {
        var evening = Create("Evening", 2, 0);
        var morning = Create("Morning", 1, 5);
        var (olderLoose, newerLoose) = CreateCreationTiePair("Loose", null, 1, 8);
        var first = Create("Water", 1, 4, morning.Id);
        var (secondOlder, secondNewer) = CreateCreationTiePair("Water", 2, 3, 6, morning.Id);
        var late = Create("Water", null, 9, morning.Id);
        var night = Create("Water", null, 2, evening.Id);

        HabitAppListOrder.Order([night, newerLoose, olderLoose, late, evening, secondNewer, first, secondOlder, morning])
            .Should().Equal(morning, first, secondOlder, secondNewer, late, evening, night, olderLoose, newerLoose);
    }

    [Fact]
    public void Order_BreaksAnEqualPositionByCreationTimeBeforeId()
    {
        var (older, newer) = CreateCreationTiePair("Walk", 1, 0, 5);

        HabitAppListOrder.Order([newer, older]).Should().Equal(older, newer);
    }

    [Fact]
    public void Order_BreaksAnEqualPositionAndCreationTimeById()
    {
        var a = Create("Walk", 1, 0);
        var b = Create("Walk", 1, 0);
        var expected = new[] { a, b }.OrderBy(habit => habit.Id).ToArray();

        HabitAppListOrder.Order([.. expected.Reverse()]).Should().Equal(expected);
    }

    [Fact]
    public void Order_StartsABranchForARecordWhoseParentIsNotInTheSet()
    {
        var parent = Create("Parent", 1, 0);
        var orphan = Create("Child", 1, 1, parent.Id);
        var grandchild = Create("Grandchild", 3, 2, orphan.Id);
        var root = Create("Root", 2, 3);

        HabitAppListOrder.Order([root, grandchild, orphan]).Should().Equal(orphan, grandchild, root);
    }

    [Fact]
    public void Order_BreaksAParentCycleByLevelAndVisitsEachRecordOnce()
    {
        var first = Create("First", 1, 0);
        var second = Create("Second", 2, 1, first.Id);
        first.SetParentHabitId(second.Id);

        HabitAppListOrder.Order([second, first]).Should().Equal(first, second);
    }

    [Fact]
    public void Order_DeduplicatesRepeatedIdsKeepingFirstSnapshot()
    {
        var kept = Create("Walk", 2, 1);
        var other = Create("Run", 1, 0);
        var duplicate = Habit.FromScheduleSnapshot(HabitScheduleSnapshot.FromHabit(kept), UserId);
        duplicate.SetPosition(0);

        var ordered = HabitAppListOrder.Order([kept, other, duplicate]);

        ordered.Should().Equal(other, kept);
        ordered[1].Should().BeSameAs(kept);
    }

    [Fact]
    public void SameTitleGroup_KeepsTheAppListOrderAndIgnoresCaseAccentsAndSpacing()
    {
        var morning = Create("Morning", 1, 0);
        var evening = Create("Evening", 2, 1);
        var eveningWater = Create("Beber ÁGUA", 1, 2, evening.Id);
        var morningWater = Create("Beber água", 2, 3, morning.Id);
        var spacedWater = Create("Beber  agua", 3, 4, morning.Id);
        var other = Create("Walk", 1, 5, morning.Id);

        HabitAppListOrder.SameTitleGroup(
                eveningWater,
                [spacedWater, eveningWater, other, morningWater, evening, morning],
                HabitNameMatcher.TitleKey)
            .Should().Equal(morningWater, spacedWater, eveningWater);
    }
}
