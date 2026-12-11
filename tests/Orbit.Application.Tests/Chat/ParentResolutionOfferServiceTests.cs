using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed class ParentResolutionOfferServiceTests
{
    private static readonly Guid UserId = Guid.NewGuid(), ConversationId = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 11, 30), PriorDay = new(2026, 11, 29);
    private static readonly AgentClientContext Client = new(SupportsParts: true, SupportsPendingOperationChanges: true,
        SupportsProactiveOffers: true, ConversationId: ConversationId);
    private static readonly AgentExecuteOperationResponse Succeeded = new(new AgentOperationResult("log_habit", "log_habit",
        AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.Succeeded));

    private readonly List<Habit> _habits = [];
    private readonly List<HabitScheduleLogDay> _logs = [];
    private readonly IConversationOfferStore _offers = Substitute.For<IConversationOfferStore>();
    private readonly IGenericRepository<Habit> _habitRepository = Substitute.For<IGenericRepository<Habit>>();
    private readonly ParentResolutionOfferService _service;
    private AiOfferFact? _issued;

    public ParentResolutionOfferServiceTests()
    {
        _habitRepository.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(_habits);
        var user = User.Create("Ana", "ana@example.com").Value;
        user.SetLanguage("pt-BR");
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(user);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        var reader = Substitute.For<IHabitScheduleLogReader>();
        reader.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(_logs);
        _offers.DismissedAsync(UserId, ConversationId, Arg.Any<CancellationToken>()).Returns(new HashSet<string>());
        _offers.When(store => store.IssueAsync(UserId, ConversationId, Arg.Any<AiOfferFact>(), Arg.Any<CancellationToken>()))
            .Do(call => _issued = JsonSerializer.Deserialize<AiOfferFact>(JsonSerializer.Serialize(call.Arg<AiOfferFact>())));
        _service = new(_habitRepository, users, dates, reader, _offers, NullLogger<ParentResolutionOfferService>.Instance);
    }

    private Habit Add(string title, Habit? parent = null, bool bad = false, DateOnly? start = null)
    {
        var habit = Habit.Create(new(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, start ?? Today,
            IsBadHabit: bad, ParentHabitId: parent?.Id)).Value;
        _habits.Add(habit);
        return habit;
    }

    private void Logged(Habit habit) => _logs.Add(new HabitScheduleLogDay(habit.Id, Today, 1, 0, true));

    private static PendingAgentOperationExecution Execution(string operationId, object arguments,
        AgentExecutionSurface surface = AgentExecutionSurface.Chat) =>
        new(Guid.NewGuid(), AgentCapabilityIds.HabitsWrite, operationId, JsonSerializer.SerializeToElement(arguments),
            surface, AgentConfirmationRequirement.FreshConfirmation);

    private static PendingAgentOperationExecution Log(Habit habit, AgentExecutionSurface surface = AgentExecutionSurface.Chat) =>
        Execution("log_habit", new { habit_id = habit.Id }, surface);

    private Task<AgentExecuteOperationResponse> Attach(PendingAgentOperationExecution execution, AgentClientContext? client = null) =>
        _service.AttachAsync(UserId, execution, Succeeded, client ?? Client, CancellationToken.None);

    private Habit LoggedChildOfBadParent()
    {
        var child = Add("Cheat diet", Add("Bad Habits", bad: true), bad: true);
        Logged(child);
        return child;
    }

    [Fact]
    public async Task AttachAsync_OffersOnlyTheFirstReadyParentOfABulkLogInPortuguese()
    {
        var flat = Add("Read");
        var openParent = Add("Evening");
        var openParentChild = Add("Tea", openParent);
        Add("Stretch", openParent);
        var readyChild = LoggedChildOfBadParent();
        var laterChild = Add("Water", Add("Morning"));
        Habit[] logged = [flat, openParentChild, readyChild, laterChild];
        foreach (var habit in logged.Where(habit => habit != readyChild)) Logged(habit);

        var response = await Attach(Execution("bulk_log_habits", new { habit_ids = logged.Select(habit => habit.Id) }));

        var parentId = readyChild.ParentHabitId!.Value;
        response.NextAction.Should().Be(new AiNextAction($"parent:{parentId}:2026-11-30", "preparePreview",
            "Registrar deslize em Bad Habits também", Prompt: "Registre um deslize em Bad Habits em 30/11/2026.",
            EntityId: parentId, Date: Today));
        await _offers.Received(1).IssueAsync(UserId, ConversationId, Arg.Any<AiOfferFact>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CombinedPastSkip_OffersTheParentAndStaysCurrentUntilTheParentIsResolved()
    {
        var parent = Add("Morning", start: PriorDay);
        var child = Add("Water", parent, start: PriorDay);
        child.AdvanceDueDate(PriorDay);
        var execution = Execution(AccountChangeSet.OperationName, new
        {
            operations = new[]
            {
                new AccountChangeSet.Member(Guid.NewGuid(), "update_habit", JsonSerializer.SerializeToElement(new { habit_id = parent.Id }), "fp"),
                new AccountChangeSet.Member(Guid.NewGuid(), "skip_habit", JsonSerializer.SerializeToElement(new { habit_id = child.Id, date = "2026-11-29" }), "fp")
            }
        });

        var response = await Attach(execution, Client with { Locale = "en" });

        response.NextAction!.Label.Should().Be("Skip Morning too");
        response.NextAction.EntityId.Should().Be(parent.Id);
        (await _service.IsCurrentAsync(UserId, _issued!, CancellationToken.None)).Should().BeTrue();
        _logs.Add(new HabitScheduleLogDay(parent.Id, PriorDay, 1, 0, true));
        (await _service.IsCurrentAsync(UserId, _issued!, CancellationToken.None)).Should().BeFalse();
        (await _service.IsCurrentAsync(UserId, _issued! with { SourceKind = "pendingOperation" }, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task AttachAsync_SkipsADismissedKey()
    {
        var child = LoggedChildOfBadParent();
        _offers.DismissedAsync(UserId, ConversationId, Arg.Any<CancellationToken>())
            .Returns(new HashSet<string> { ParentResolutionOffer.Key(child.ParentHabitId!.Value, Today) });

        (await Attach(Log(child))).Should().BeSameAs(Succeeded);
        _issued.Should().BeNull();
    }

    [Fact]
    public async Task AttachAsync_ReadsNothingOffTheChatSurfaceOrWithoutOfferSupport()
    {
        var child = LoggedChildOfBadParent();

        (await Attach(Log(child, AgentExecutionSurface.Mcp))).Should().BeSameAs(Succeeded);
        (await Attach(Log(child), Client with { SupportsProactiveOffers = false })).Should().BeSameAs(Succeeded);
        (await Attach(Execution("update_habit", new { habit_id = child.Id }))).Should().BeSameAs(Succeeded);

        _habitRepository.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task AttachAsync_ReturnsTheExecuteResponseWhenTheOfferStoreThrows()
    {
        var child = LoggedChildOfBadParent();
        _offers.IssueAsync(UserId, ConversationId, Arg.Any<AiOfferFact>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("store down"));

        (await Attach(Log(child))).Should().BeSameAs(Succeeded);
    }
}
