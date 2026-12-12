using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The <c>ai_change_plan</c> ask refuses a second question about records that the person just chose between
/// (thomasluizon/orbit-tickets#2225). The typed error tells the model to prepare the preview from the answer.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public async Task ChangePlanAsk_AfterTheChoiceIsAnsweredTheSameRecordsAreNotAskedAgain(int count)
    {
        EnableChangePlan();
        SetupUserAndPayGate();
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var habits = Enumerable.Range(0, count).Select(_ => CreateHabit("Walk")).ToArray();
        SetupSelectionHabits(habits);
        var block = IssuedAiBlock.Create(UserId, count <= 4
            ? new("choice", "Which walk?",
                habits.Select((habit, index) => new AiBlockOption(habit.Id.ToString(), habit.Title, $"{index + 1} of {count}")).ToArray(), [])
            : new("question", string.Empty, [], [], Questions: [new AiQuestion("records", "singleChoice", "Which walk?",
                [.. habits.Select(habit => new AiQuestionOption(habit.Id.ToString(), habit.Title))])]));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(call => { block.MarkAnswered(call.ArgAt<DateTime>(2)); return true; });
        _blockStore.CheckpointAnswerAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var issued = new List<IssuedAiBlock>();
        _blockStore.AddAsync(Arg.Do<IssuedAiBlock>(issued.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var handler = CreateHandler(RealAskTool());
        var input = new
        {
            form = "choice",
            missing_input = "record_selection",
            question = "Which walk?",
            about = habits.Select(habit => habit.Id.ToString()),
            several = false,
            allowFreeText = false
        };
        SetupAiResponse(new AiResponse
        {
            ConversationContext = TestConversationContext,
            ToolCalls = [new("ask", "ask", JsonSerializer.SerializeToElement(new { input }))]
        });
        var toolResults = new List<IReadOnlyList<AiToolCallResult>>();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.Add([.. results])),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Ready." }));

        var result = await handler.Handle(new(UserId, "Answer", BlockAnswer: count <= 4
                ? new(block.Id, [habits[1].Id.ToString()])
                : new(block.Id, [], Answers: [new("records", [habits[1].Id.ToString()])]),
            ClientContext: new(SupportsParts: true, PartKinds: ["choice", "question"])), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        issued.Should().BeEmpty("the answer settled these records");
        var failed = toolResults.Should().ContainSingle().Which.Should().ContainSingle().Subject;
        failed.Success.Should().BeFalse();
        failed.Error.Should().Be("repeated_decision");
        JsonSerializer.Serialize(failed.Payload).Should().Contain("Do not ask it again");
    }
}
