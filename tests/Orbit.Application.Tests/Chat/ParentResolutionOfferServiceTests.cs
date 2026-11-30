using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed class ParentResolutionOfferServiceTests
{
    private static readonly Guid UserId = Guid.NewGuid(), ConversationId = Guid.NewGuid();
    private static readonly DateOnly Day = new(2026, 11, 30);
    private readonly IGenericRepository<Habit> _habits = Substitute.For<IGenericRepository<Habit>>();
    private readonly IHabitScheduleLogReader _logs = Substitute.For<IHabitScheduleLogReader>();
    private readonly IUserDateService _dates = Substitute.For<IUserDateService>();
    private readonly IConversationOfferStore _offers = Substitute.For<IConversationOfferStore>();
    private readonly List<Habit> _all = [];
    private readonly List<HabitScheduleLogDay> _days = [];

    public ParentResolutionOfferServiceTests()
    {
        _habits.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>()).Returns(_ => _all);
        _logs.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(_ => _days);
        _dates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Day);
        _dates.GetUserWeekStartDayAsync(UserId, Arg.Any<CancellationToken>()).Returns(1);
        _offers.DismissedAsync(UserId, ConversationId, Arg.Any<CancellationToken>()).Returns(new HashSet<string>());
    }

    private Habit Add(string title, Guid? parentId = null, bool bad = false)
    {
        var habit = Habit.Create(new(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, Day, IsBadHabit: bad, ParentHabitId: parentId)).Value;
        _all.Add(habit);
        return habit;
    }

    private Task<AgentExecuteOperationResponse> Run(string operation, string args, string locale = "en", AgentExecutionSurface surface = AgentExecutionSurface.Chat, IReadOnlyList<string>? dismissed = null) =>
        new ParentResolutionOfferService(_habits, Substitute.For<IGenericRepository<User>>(), _logs, _dates, _offers).AttachAsync(UserId,
            new PendingAgentOperationExecution(Guid.NewGuid(), AgentCapabilityIds.HabitsWrite, operation, JsonDocument.Parse(args).RootElement, surface, AgentConfirmationRequirement.FreshConfirmation),
            new AgentClientContext(Locale: locale, SupportsParts: true, SupportsPendingOperationChanges: true, SupportsProactiveOffers: true, ConversationId: ConversationId, DismissedOfferKeys: dismissed),
            new AgentExecuteOperationResponse(new(operation, operation, AgentRiskClass.Destructive, AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.Succeeded)),
            CancellationToken.None);

    [Fact]
    public async Task BulkLog_OffersOnlyTheFirstReadyParentInItemOrder()
    {
        var (first, second) = (Add("Morning routine"), Add("Evening routine"));
        var (a, b) = (Add("Drink water", first.Id), Add("Read", second.Id));
        _days.AddRange([new(a.Id, Day, 1, 0, true), new(b.Id, Day, 1, 0, true)]);

        var response = await Run("bulk_log_habits", $"{{\"habit_ids\":[\"{a.Id}\",\"{b.Id}\"]}}");

        response.NextAction!.EntityId.Should().Be(first.Id);
        response.NextAction.Label.Should().Be("Log Morning routine too");
        await _offers.Received(1).IssueAsync(UserId, ConversationId, Arg.Any<AiOfferFact>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DismissedKey_IsNotOfferedAgain()
    {
        var parent = Add("Morning routine");
        var child = Add("Drink water", parent.Id);
        _days.Add(new(child.Id, Day, 1, 0, true));
        _offers.DismissedAsync(UserId, ConversationId, Arg.Any<CancellationToken>()).Returns(new HashSet<string> { ParentResolutionOffer.Key(parent.Id, Day) });

        (await Run("log_habit", $"{{\"habit_id\":\"{child.Id}\"}}")).NextAction.Should().BeNull();
        await _offers.DidNotReceive().IssueAsync(UserId, ConversationId, Arg.Any<AiOfferFact>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("log_habit", "pt-BR", "Registrar deslize em Bad Habits também", "Registre um deslize em Bad Habits em 30/11/2026.")]
    [InlineData("log_habit", "en", "Log a slip on Bad Habits too", "Log a slip on Bad Habits for 11/30/2026.")]
    [InlineData("skip_habit", "pt-BR", "Pular Bad Habits também", "Pule Bad Habits em 30/11/2026.")]
    public async Task BadParent_OffersTheSlipOrTheSkipInTheAccountLanguage(string operation, string locale, string label, string prompt)
    {
        var parent = Add("Bad Habits", bad: true);
        var child = Add("Cheat diet", parent.Id, bad: true);
        _days.Add(operation == "log_habit" ? new(child.Id, Day, 1, 0, true) : new(child.Id, Day, 0, 1, true));

        var response = await Run(operation, $"{{\"habit_id\":\"{child.Id}\"}}", locale);

        response.NextAction.Should().Be(new AiNextAction($"parent:{parent.Id}:2026-11-30", "preparePreview", label, Prompt: prompt, EntityId: parent.Id, Date: Day));
    }

    [Fact]
    public async Task OpenSiblingOrNonChatSurface_OffersNothing()
    {
        var parent = Add("Morning routine");
        var (done, open) = (Add("Drink water", parent.Id), Add("Read", parent.Id));
        _days.Add(new(done.Id, Day, 1, 0, true));
        (await Run("log_habit", $"{{\"habit_id\":\"{done.Id}\"}}")).NextAction.Should().BeNull();

        _days.Add(new(open.Id, Day, 1, 0, true));
        (await Run("log_habit", $"{{\"habit_id\":\"{open.Id}\"}}", surface: AgentExecutionSurface.Mcp)).NextAction.Should().BeNull();
        (await Run("log_habit", $"{{\"habit_id\":\"{open.Id}\"}}")).NextAction!.EntityId.Should().Be(parent.Id);
    }

    [Fact]
    public async Task IsCurrent_AcceptsTheTapUntilTheParentIsResolved()
    {
        var parent = Add("Morning routine");
        var child = Add("Drink water", parent.Id);
        _days.Add(new(child.Id, Day, 1, 0, true));
        var fact = ParentResolutionOffer.Offer(new(parent.Id, parent.Title, false, false), Day, Day, "en");
        (await ParentResolutionOfferService.IsCurrentAsync(UserId, fact, _habits, _logs, _dates, CancellationToken.None)).Should().BeTrue();

        _days.Add(new(parent.Id, Day, 1, 0, true));
        (await ParentResolutionOfferService.IsCurrentAsync(UserId, fact, _habits, _logs, _dates, CancellationToken.None)).Should().BeFalse();
    }

    private static string J(string json) => json.Replace('\'', '"');

    [Fact]
    public async Task CombinedChanges_OfferTheParentOfASkipMember()
    {
        var parent = Add("Morning routine");
        var (logged, skipped) = (Add("Drink water", parent.Id), Add("Read", parent.Id));
        _days.AddRange([new(logged.Id, Day, 1, 0, true), new(skipped.Id, Day, 0, 1, true)]);
        string Member(string op, Guid id) => $"{{'PendingOperationId':'{Guid.NewGuid()}','OperationId':'{op}','Arguments':{{'habit_id':'{id}'}},'PreviewFingerprint':'f'}}";

        var response = await Run(AccountChangeSet.OperationName, J($"{{'operations':[{Member("update_habit", logged.Id)},{Member("skip_habit", skipped.Id)}]}}"));

        (response.NextAction?.Label).Should().Be("Log Morning routine too");
    }

    [Fact]
    public async Task BulkArguments_ResolveEveryShapeTheToolsAccept()
    {
        var parent = Add("Morning routine");
        var child = Add("Drink water", parent.Id);
        _days.Add(new(child.Id, Day, 1, 0, true));
        _habits.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(_ => _all);
        var ids = $"'habit_ids':['{child.Id}']";
        foreach (var args in new[] { $"{{{ids},'dates':['2026-11-30']}}", $"{{'revised_items':[{{'habit_id':'{child.Id}','date':'2026-11-30'}}]}}", "{'filter':{'all':true}}" })
            (await Run("bulk_log_habits", J(args))).NextAction!.EntityId.Should().Be(parent.Id);
        foreach (var args in new[] { $"{{{ids},'dates':['bad']}}", $"{{{ids},'dates':[]}}", "{'filter':{'tag':'none'}}", "{'filter':{'all':true,'habit_ids':['x']}}", "{'habit_ids':'x'}", "[]" })
            (await Run("bulk_log_habits", J(args))).NextAction.Should().BeNull();
    }

    [Fact]
    public async Task ClientDismissedKeys_AreStoredAndAFailingStoreKeepsTheResponse()
    {
        var parent = Add("Morning routine");
        var child = Add("Drink water", parent.Id);
        _days.Add(new(child.Id, Day, 1, 0, true));
        _offers.IssueAsync(UserId, ConversationId, Arg.Any<AiOfferFact>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("store down")));

        (await Run("log_habit", J($"{{'habit_id':'{child.Id}'}}"), dismissed: ["other"])).NextAction.Should().BeNull();
        await _offers.Received(1).DismissAsync(UserId, ConversationId, Arg.Is<IReadOnlyList<string>>(keys => keys.Single() == "other"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NonRecurringChildren_CountThroughTheirOwnSchedule()
    {
        var parent = Add("Morning routine");
        var skipped = Habit.Create(new(HabitSchedule.Recurring, UserId, "Call mom", FrequencyUnit.Day, 1, Day, ParentHabitId: parent.Id)).Value;
        var general = Habit.Create(new(HabitSchedule.General, UserId, "Stretch", null, null, Day, ParentHabitId: parent.Id)).Value;
        var flexible = Habit.Create(new(HabitSchedule.Flexible, UserId, "Run", FrequencyUnit.Week, 3, Day, ParentHabitId: parent.Id)).Value;
        _all.AddRange([skipped, general, flexible]);
        _days.AddRange([new(skipped.Id, Day, 0, 1, true), new(general.Id, Day, 1, 0, true), new(flexible.Id, Day, 1, 0, true)]);

        (await Run("skip_habit", J($"{{'habit_id':'{skipped.Id}'}}"))).NextAction!.Label.Should().Be("Log Morning routine too");
    }
}
