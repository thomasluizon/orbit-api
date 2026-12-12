using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services.Prompts;
using Orbit.Infrastructure.Services.Prompts.Sections.Dynamic;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public class ActiveHabitsSectionTests
{
    private static readonly Guid ValidUserId = Guid.NewGuid();
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private readonly ActiveHabitsSection _sut = new();

    private static Habit CreateHabit(
        string title,
        bool isCompleted = false,
        Guid? parentId = null,
        bool isBadHabit = false,
        bool isGeneral = false,
        DateOnly? dueDate = null,
        string? emoji = null)
    {
        var effectiveDueDate = dueDate ?? Today;

        if (isGeneral)
        {
            return Habit.Create(new HabitCreateParams(HabitSchedule.General,
                ValidUserId, title, null, null,
                DueDate: effectiveDueDate,
                ParentHabitId: parentId,
                Emoji: emoji)).Value;
        }

        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            ValidUserId, title, FrequencyUnit.Day, 1,
            IsBadHabit: isBadHabit,
            DueDate: effectiveDueDate,
            ParentHabitId: parentId,
            Emoji: emoji)).Value;

        if (isCompleted)
            habit.Log(effectiveDueDate);

        return habit;
    }

    private static PromptContext CreateContext(
        IReadOnlyList<Habit>? habits = null,
        DateOnly? userToday = null,
        bool useDefaultToday = true,
        bool isHabitIndexPartial = false)
    {
        return new PromptContext(
            ActiveHabits: habits ?? [],
            HasImage: false,
            RoutinePatterns: null,
            UserTags: null,
            UserToday: useDefaultToday ? (userToday ?? Today) : userToday,
            HabitMetrics: null,
            IsHabitIndexPartial: isHabitIndexPartial);
    }

    [Theory]
    [InlineData(HabitSchedule.OneTime, false)]
    [InlineData(HabitSchedule.OneTime, true)]
    [InlineData(HabitSchedule.Recurring, false)]
    [InlineData(HabitSchedule.Recurring, true)]
    [InlineData(HabitSchedule.Flexible, false)]
    [InlineData(HabitSchedule.Flexible, true)]
    [InlineData(HabitSchedule.General, false)]
    [InlineData(HabitSchedule.General, true)]
    public void Prompt_KeepsFourScheduleLabelsAfterLogging(HabitSchedule schedule, bool divergentFlags)
    {
        var habit = Habit.Create(new HabitCreateParams(schedule, ValidUserId, "Habit",
            schedule is HabitSchedule.Recurring or HabitSchedule.Flexible ? FrequencyUnit.Day : null,
            schedule == HabitSchedule.Flexible ? 2 : schedule == HabitSchedule.Recurring ? 1 : null,
            Today)).Value;
        if (divergentFlags)
        {
        }
        var before = _sut.Build(CreateContext([habit]));
        before.Contains("1 general").Should().Be(schedule == HabitSchedule.General);
        before.Contains("[GENERAL]").Should().Be(schedule == HabitSchedule.General);
        before.Contains("DueDate:").Should().Be(schedule != HabitSchedule.General);
        habit.Log(Today).IsSuccess.Should().BeTrue();

        var after = _sut.Build(CreateContext([habit]));

        after.Should().Contain("DONE TODAY");
        after.Contains("1 due today").Should().Be(schedule != HabitSchedule.General);
        after.Contains("DueDate:").Should().Be(schedule != HabitSchedule.General);
    }

    [Fact]
    public void ShouldInclude_AlwaysReturnsTrue()
    {
        var context = CreateContext();
        _sut.ShouldInclude(context).Should().BeTrue();
    }

    [Fact]
    public void Order_Returns300()
    {
        _sut.Order.Should().Be(300);
    }

    [Fact]
    public void Build_EmptyHabits_ShowsNoHabitsMessage()
    {
        var context = CreateContext(habits: []);

        var result = _sut.Build(context);

        result.Should().Contain("0 total");
    }

    [Fact]
    public void Build_WithHabits_IncludesHabitTitles()
    {
        var habits = new List<Habit>
        {
            CreateHabit("Morning Routine"),
            CreateHabit("Exercise")
        };
        var context = CreateContext(habits: habits);

        var result = _sut.Build(context);

        result.Should().Contain("Morning Routine");
        result.Should().Contain("Exercise");
    }

    [Fact]
    public void Build_WithEmoji_IncludesEmojiLabel()
    {
        var habit = CreateHabit("Gym", emoji: "💪");
        var context = CreateContext(habits: [habit]);

        var result = _sut.Build(context);

        result.Should().Contain("Emoji: 💪");
    }

    [Fact]
    public void Build_WithParentAndChildren_ShowsHierarchy()
    {
        var parent = CreateHabit("Fitness");
        var child = CreateHabit("Push-ups", parentId: parent.Id);
        var habits = new List<Habit> { parent, child };
        var context = CreateContext(habits: habits);

        var result = _sut.Build(context);

        result.Should().Contain("Fitness");
        result.Should().Contain("Push-ups");
    }

    [Fact]
    public void Build_RepeatedChildren_NumberEachPlaceInTheAppListOrder()
    {
        var parent = CreateHabit("Water");
        var unplaced = CreateHabit("Water - 710ml", parentId: parent.Id);
        var placed = CreateHabit("Water - 710ml", parentId: parent.Id);
        placed.SetPosition(0);
        var context = CreateContext(habits: [parent, unplaced, placed]);

        var lines = _sut.Build(context).Split('\n');

        lines.Should().Contain(line => line.Contains(placed.Id.ToString()) && line.Contains("(1 of 2)"));
        lines.Should().Contain(line => line.Contains(unplaced.Id.ToString()) && line.Contains("(2 of 2)"));
        lines.Should().Contain(line => line.Contains("the last two are N-1 of N and N of N"));
    }

    [Fact]
    public async Task QueryHabits_RepeatedChildren_GetTheSamePlaceAsTheIndex()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var user = User.Create("Reader", "same-place@example.test").Value;
        Habit Water(string title, Guid? parentId) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            user.Id, title, FrequencyUnit.Day, 1, DueDate: Today, ParentHabitId: parentId)).Value;
        var parent = Water("Water", null);
        var unplaced = Water("Water - 710ml", parent.Id);
        var placed = Water("Water - 710ml", parent.Id);
        placed.SetPosition(0);
        factory.Context.Users.Add(user);
        factory.Context.Habits.AddRange(parent, unplaced, placed);
        await factory.Context.SaveChangesAsync();
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        var tool = new QueryHabitsTool(new GenericRepository<Habit>(factory.Context), new GenericRepository<User>(factory.Context),
            dates, new HabitScheduleLogReader(factory.Context));

        var read = (await tool.ExecuteAsync(JsonDocument.Parse("{}").RootElement, user.Id, default)).EntityName!.Split('\n');
        var index = _sut.Build(CreateContext(habits: [parent, unplaced, placed])).Split('\n');

        foreach (var (habit, place) in new[] { (placed, "(1 of 2)"), (unplaced, "(2 of 2)") })
        {
            index.Should().Contain(line => line.Contains(habit.Id.ToString()) && line.Contains(place));
            read.Should().Contain(line => line.Contains(habit.Id.ToString()) && line.Contains(place));
        }
    }

    [Fact]
    public async Task QueryHabits_SearchPage_NumbersRepeatedChildrenInTheAppListOrder()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var user = User.Create("Reader", "search-place@example.test").Value;
        Habit Water(string title, Guid? parentId) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            user.Id, title, FrequencyUnit.Day, 1, DueDate: Today, ParentHabitId: parentId)).Value;
        var first = Water("Water first", null);
        var second = Water("Water second", null);
        first.SetPosition(0);
        second.SetPosition(1);
        var underSecond = Water("Water - 710ml", second.Id);
        var underFirst = Water("Water - 710ml", first.Id);
        factory.Context.Users.Add(user);
        factory.Context.Habits.AddRange(first, second, underSecond, underFirst);
        await factory.Context.SaveChangesAsync();
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        var tool = new QueryHabitsTool(new GenericRepository<Habit>(factory.Context), new GenericRepository<User>(factory.Context),
            dates, new HabitScheduleLogReader(factory.Context));

        var read = (await tool.ExecuteAsync(JsonDocument.Parse("{\"search\":\"Water\"}").RootElement, user.Id, default)).EntityName!.Split('\n');

        read.Should().Contain(line => line.Contains(underFirst.Id.ToString()) && line.Contains("(1 of 2)"));
        read.Should().Contain(line => line.Contains(underSecond.Id.ToString()) && line.Contains("(2 of 2)"));
    }

    [Theory]
    [InlineData("{\"search\":\"710ml\"}", false)]
    [InlineData("{\"is_bad_habit\":true}", true)]
    public async Task QueryHabits_FilterThatDropsTheParents_KeepsTheAppListPlaces(string arguments, bool checksRowOrder)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var user = User.Create("Reader", "dropped-parents@example.test").Value;
        Habit Make(string title, Guid? parentId, int position)
        {
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
                user.Id, title, FrequencyUnit.Day, 1, DueDate: Today, ParentHabitId: parentId, IsBadHabit: title.StartsWith("Water", StringComparison.Ordinal))).Value;
            habit.SetPosition(position);
            return habit;
        }
        var morning = Make("Morning", null, 0);
        var evening = Make("Evening", null, 1);
        var stretch = Make("Stretch", morning.Id, 0);
        var morningWater = Make("Water - 710ml", morning.Id, 1);
        var eveningWater = Make("Water - 710ml", evening.Id, 0);
        factory.Context.Users.Add(user);
        factory.Context.Habits.AddRange(morning, evening, stretch, morningWater, eveningWater);
        await factory.Context.SaveChangesAsync();
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        var tool = new QueryHabitsTool(new GenericRepository<Habit>(factory.Context), new GenericRepository<User>(factory.Context),
            dates, new HabitScheduleLogReader(factory.Context));

        var read = (await tool.ExecuteAsync(JsonDocument.Parse(arguments).RootElement, user.Id, default)).EntityName!.Split('\n');

        var morningLine = Array.FindIndex(read, line => line.Contains(morningWater.Id.ToString()));
        var eveningLine = Array.FindIndex(read, line => line.Contains(eveningWater.Id.ToString()));
        read[morningLine].Should().Contain("(1 of 2)");
        read[eveningLine].Should().Contain("(2 of 2)");
        if (checksRowOrder)
            morningLine.Should().BeLessThan(eveningLine);
    }

    [Fact]
    public void Build_CompletedHabit_IsExcludedFromIndex()
    {
        var oneTimeHabit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            ValidUserId, "Done Task", null, null,
            DueDate: Today.AddDays(-1))).Value;
        oneTimeHabit.Log(Today.AddDays(-1));

        var context = CreateContext(habits: [oneTimeHabit]);

        var result = _sut.Build(context);

        result.Should().NotContain("Done Task");
        result.Should().Contain("0 total");
    }

    [Fact]
    public void Build_OneTimeTaskCompletedToday_ShowsTodayAndDoneFacts()
    {
        var task = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            ValidUserId, "Filed taxes", null, null, DueDate: Today.AddDays(-1))).Value;
        task.Log(Today).IsSuccess.Should().BeTrue();
        var context = new PromptContext(
            ActiveHabits: [task], HasImage: false, RoutinePatterns: null,
            UserTags: null, UserToday: Today, HabitMetrics: null,
            TodayHabitIds: new HashSet<Guid> { task.Id },
            DoneTodayHabitIds: new HashSet<Guid> { task.Id });

        var result = _sut.Build(context);

        result.Should().Contain("1 due today");
        result.Should().Contain("Filed taxes");
        result.Should().Contain("TODAY, DONE TODAY, COMPLETED");
    }

    [Fact]
    public void Build_CompletedParentWithActiveChild_KeepsHierarchyInIndex()
    {
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            ValidUserId, "Fitness", null, null,
            DueDate: Today)).Value;
        parent.Log(Today);
        var child = CreateHabit("Push-ups", parentId: parent.Id);
        var earlierParent = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            ValidUserId, "Errands", null, null, DueDate: Today.AddDays(-2))).Value;
        earlierParent.Log(Today.AddDays(-2)).IsSuccess.Should().BeTrue();
        var completedToday = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            ValidUserId, "Pick up parcel", null, null, DueDate: Today.AddDays(-1),
            ParentHabitId: earlierParent.Id)).Value;
        completedToday.Log(Today).IsSuccess.Should().BeTrue();
        var completedEarlier = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            ValidUserId, "Buy stamps", null, null, DueDate: Today.AddDays(-2),
            ParentHabitId: earlierParent.Id)).Value;
        completedEarlier.Log(Today.AddDays(-2)).IsSuccess.Should().BeTrue();
        var context = CreateContext(habits: [parent, child, earlierParent, completedToday, completedEarlier]);

        var result = _sut.Build(context);

        result.Should().Contain("Fitness");
        result.Should().Contain("Push-ups");
        result.Should().Contain("Errands");
        result.Should().Contain("Pick up parcel");
        result.Should().NotContain("Buy stamps");
        result.Should().Contain("COMPLETED");
        result.Should().Contain("1 total");
    }

    [Fact]
    public void Build_BadHabit_ShowsBadLabel()
    {
        var habit = CreateHabit("Smoking", isBadHabit: true);
        var context = CreateContext(habits: [habit]);

        var result = _sut.Build(context);

        result.Should().Contain("BAD");
    }

    [Fact]
    public void Build_GeneralHabit_ShowsGeneralLabel()
    {
        var habit = CreateHabit("Read Books", isGeneral: true);
        var context = CreateContext(habits: [habit]);

        var result = _sut.Build(context);

        result.Should().Contain("GENERAL");
    }

    [Fact]
    public void Build_OverdueHabit_ShowsOverdueLabel()
    {
        var habit = CreateHabit("Overdue", dueDate: Today.AddDays(-3));
        var context = CreateContext(habits: [habit], userToday: Today);

        var result = _sut.Build(context);

        result.Should().Contain("OVERDUE");
    }

    [Fact]
    public void Build_HabitDueToday_ShowsTodayLabel()
    {
        var habit = CreateHabit("Due Today", dueDate: Today);
        var context = CreateContext(habits: [habit], userToday: Today);

        var result = _sut.Build(context);

        result.Should().Contain("TODAY");
    }

    [Fact]
    public void Build_LoggedDailyHabit_StatesDoneToday()
    {
        var habit = CreateHabit("Water");
        habit.Log(Today).IsSuccess.Should().BeTrue();
        var context = CreateContext(habits: [habit], userToday: Today);

        var result = _sut.Build(context);

        result.Should().Contain("DONE TODAY");
        result.Should().Contain("1 due today");
    }

    [Fact]
    public void Build_BadHabitSlipToday_OmitsDoneTodayLabel()
    {
        var habit = CreateHabit("Smoking", isBadHabit: true);
        habit.Log(Today).Value.IsSlip.Should().BeTrue();
        var context = CreateContext(habits: [habit], userToday: Today);

        var result = _sut.Build(context);

        result.Split('\n').Single(line => line.Contains("Smoking"))
            .Should().NotContain("DONE TODAY");
    }

    [Fact]
    public void Build_NullUserToday_OmitsTodayAndOverdueLabels()
    {
        var habit = CreateHabit("Some Habit", dueDate: Today.AddDays(-3));
        var context = CreateContext(habits: [habit], userToday: null, useDefaultToday: false);

        var result = _sut.Build(context);

        result.Should().NotContain("TODAY");
        result.Should().NotContain("OVERDUE");
    }

    [Fact]
    public void Build_WithUserToday_RequiresToolResultsBeforeScheduleClaims()
    {
        var context = CreateContext(habits: [CreateHabit("Test")], userToday: Today);

        var result = _sut.Build(context);

        result.Should().Contain("Fetch current-turn tool results before answering schedule questions");
        result.Should().Contain("preserve the returned entries and counts");
        result.Should().Contain("Today's full schedule includes DONE TODAY entries");
        result.Should().Contain("query_habits(date: 'today') without is_completed");
        result.Should().Contain("Only for remaining work, use is_completed: false");
        result.Should().NotContain("Verify your list matches those counts");
    }

    [Fact]
    public void Build_NullUserToday_OmitsTodayScheduleInstruction()
    {
        var context = CreateContext(habits: [CreateHabit("Test")], userToday: null, useDefaultToday: false);

        var result = _sut.Build(context);

        result.Should().NotContain("TODAY and OVERDUE labels help resolve tool arguments");
    }

    [Fact]
    public void Build_LongTitle_TruncatesTo100Chars()
    {
        var longTitle = new string('A', 150);
        var habit = CreateHabit(longTitle);
        var context = CreateContext(habits: [habit]);

        var result = _sut.Build(context);

        result.Should().Contain(new string('A', 97) + "...");
        result.Should().NotContain(new string('A', 101));
    }

    [Fact]
    public void Build_IncludesQueryInstructions()
    {
        var context = CreateContext(habits: [CreateHabit("Test")]);

        var result = _sut.Build(context);

        result.Should().Contain("query_habits");
        result.Should().Contain("create_habit");
    }

    [Fact]
    public void Build_PartialIndex_DirectsModelToQueryNarrowly()
    {
        var context = CreateContext(
            habits: [CreateHabit("Visible habit")],
            isHabitIndexPartial: true);

        var result = _sut.Build(context);

        result.Should().Contain("habit index is partial");
        result.Should().Contain("query_habits with a narrow filter");
        result.Should().Contain("Never claim this partial index is complete");
        result.Should().NotContain("This index is the source of truth");
    }

    [Fact]
    public void Build_CountsSummary_IncludesGeneralDueTodayOverdue()
    {
        var generalHabit = CreateHabit("Read", isGeneral: true);
        var todayHabit = CreateHabit("Exercise", dueDate: Today);
        var overdueHabit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            ValidUserId, "Meditate", null, null, DueDate: Today.AddDays(-2))).Value;
        var habits = new List<Habit> { generalHabit, todayHabit, overdueHabit };
        var context = CreateContext(habits: habits, userToday: Today);

        var result = _sut.Build(context);

        result.Should().Contain("3 total");
        result.Should().Contain("1 general");
        result.Should().Contain("1 due today");
        result.Should().Contain("1 overdue");
    }

    [Fact]
    public void Build_CountsSummary_PreservesPromptHeaderUnderForeignCulture()
    {
        var context = CreateContext(habits: [CreateHabit("Read", isGeneral: true)]);
        var previousCulture = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var result = _sut.Build(context);

            result.Should().Contain("## User's Habits (1 total, 1 general, 0 due today, 0 overdue)");
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void Build_LinkedGoal_PreservesGoalLabelUnderForeignCulture()
    {
        var habit = CreateHabit("Morning run");
        var goal = Goal.Create(ValidUserId, "Run a marathon", 42, "km").Value;
        habit.AddGoal(goal);
        var context = CreateContext(habits: [habit]);
        var previousCulture = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var result = _sut.Build(context);

            result.Should().Contain("Goals: \"Run a marathon\"");
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void Build_IdenticalChildHabits_AreNumberedNotCollapsed()
    {
        var parent = CreateHabit("Water");
        var first = CreateHabit("Water - 710ml", parentId: parent.Id);
        var second = CreateHabit("Water - 710ml", parentId: parent.Id);
        var third = CreateHabit("Water - 710ml", parentId: parent.Id);
        var context = CreateContext(habits: [parent, first, second, third]);

        var result = _sut.Build(context);

        result.Should().Contain("(1 of 3)");
        result.Should().Contain("(2 of 3)");
        result.Should().Contain("(3 of 3)");
    }

    [Fact]
    public void Build_IncludesDuplicateMarkerInstruction()
    {
        var context = CreateContext(habits: [CreateHabit("Test")]);

        var result = _sut.Build(context);

        result.Should().Contain("Repeated identical habits are marked");
    }
}
