using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData("en", "Log Morning for 04/03/2026.")]
    [InlineData("pt-BR", "Registre Morning em 03/04/2026.")]
    public async Task ParentOfferTap_RunsTheOfferPromptWithoutAWriteAndGoesStaleOnceTheParentIsLogged(string locale, string prompt)
    {
        SetupUserAndPayGate();
        EnableComposition();
        SetupAiResponse(new AiResponse { TextMessage = "Ready." });
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Morning", FrequencyUnit.Day, 1, Today)).Value;
        var child = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Water", FrequencyUnit.Day, 1, Today,
            ParentHabitId: parent.Id)).Value;
        SetupOfferHabits(parent, child);
        var logs = new List<HabitScheduleLogDay> { new(child.Id, Today, 1, 0, true) };
        _scheduleLogReader.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(),
            Arg.Any<CancellationToken>()).Returns(_ => logs.ToArray());
        var client = OfferClient(locale);
        var fact = ParentResolutionOffer.Offer(new ParentResolution(parent.Id, parent.Title, IsBad: false, IsSkip: false),
            Today, Today, locale);
        _offers.FindIssuedAsync(UserId, client.ConversationId!.Value, fact.Action.OfferKey, Arg.Any<CancellationToken>()).Returns(fact);
        _offers.DismissedAsync(UserId, client.ConversationId.Value, Arg.Any<CancellationToken>()).Returns(new HashSet<string>());
        var tap = new ProcessUserChatCommand(UserId, "Select this action.", ClientContext: client with { SelectedOfferKey = fact.Action.OfferKey });

        var selected = await CreateHandler().Handle(tap, default);

        selected.IsSuccess.Should().BeTrue(selected.Error);
        var request = _aiIntentService.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "SendWithToolsAsync")
            .Select(call => (AiToolRequest)call.GetArguments()[0]!).First();
        request.UserMessage.Should().Be(prompt);
        request.DynamicContext.Should().Contain("Prepare a log preview for the typed habit on its supplied local date.")
            .And.Contain("\"EntityId\":\"" + parent.Id + "\"");
        selected.Value.PendingOperations.Should().BeNullOrEmpty();
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
        await _habitRepo.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());

        logs.Add(new(parent.Id, Today, 1, 0, true));
        _aiIntentService.ClearReceivedCalls();

        var stale = await CreateHandler().Handle(tap, default);

        stale.IsFailure.Should().BeTrue();
        stale.Error.Should().Be("stale_offer");
        await _aiIntentService.DidNotReceiveWithAnyArgs().SendWithToolsAsync(default!, default, default);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }
}
