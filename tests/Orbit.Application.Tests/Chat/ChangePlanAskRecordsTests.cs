using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.References;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The id form of <c>about</c> on the <c>ai_change_plan</c> ask (thomasluizon/orbit-tickets#2611). The reads of the turn show
/// each habit by its short reference, so the model sends that reference in <c>about</c>. The chat boundary resolves it to the
/// full GUID that the record card reads, and the typed error names the form that arrived.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    public async Task ChangePlanAskRecords_ShortReferencesBuildTheCardOfTheirHabits(int length)
    {
        _shortReferences = true;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"],
            (children, _) => children.Select(child => ReferenceCodes.Hex(child.Id)[..length]));

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var definition = run.Issued.Should().ContainSingle().Subject.ReadDefinition();
        definition.Options.Select(option => option.Id).Should().BeEquivalentTo(run.Children.Select(child => child.Id.ToString()));
        run.ToolResults.Should().BeEmpty("a valid ask ends the reply");
    }

    [Fact]
    public async Task ChangePlanAskRecords_GuidsAndShortReferencesMixInOneCard()
    {
        _shortReferences = true;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"],
            (children, _) => [children[0], ReferenceCodes.Hex(children[1].Id)[..8], children[2]]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Issued.Should().ContainSingle().Subject.ReadDefinition().Options.Select(option => option.Id)
            .Should().BeEquivalentTo(run.Children.Select(child => child.Id.ToString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangePlanAskRecords_GuidsBuildTheCardWithShortReferencesOnOrOff(bool shortReferences)
    {
        _shortReferences = shortReferences;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"], (children, _) => children);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("reference")]
    [InlineData("guid")]
    [InlineData("text")]
    public async Task ChangePlanAskRecords_AnUnknownRecordIsTurnedDownWithTheFormThatArrived(string form)
    {
        _shortReferences = true;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"], (children, stranger) =>
        [
            children[0], children[1],
            form switch
            {
                "reference" => "0a1b2c3d",
                "guid" => stranger.Id,
                _ => "Water - 710ml"
            }
        ]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Issued.Should().BeEmpty();
        var failed = run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Subject;
        failed.Error.Should().Be("unknown_record");
        JsonSerializer.Serialize(failed.Payload).Should().Be($$"""{"error":"unknown_record","count":1,"forms":["{{form}}"]}""");
        JsonSerializer.Serialize(failed).Should().NotContain(run.Stranger.Id.ToString());
    }

    [Fact]
    public async Task ChangePlanAskRecords_TheSameRefusedChangeSentAgainRuns()
    {
        var run = await RunShortRequestAsync("Delete the Water - 710ml habit.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, resend: true);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be(ChangeListCompiler.AskNeeded);
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"], "the second send runs");
    }

    [Fact]
    public async Task ChangePlanAskRecords_AnAnswerToTheLastQuestionNeedsNoQuestionAgain()
    {
        List<ChatHistoryMessage> history = [new("user", "Delete a Water habit."), new("assistant", "Which Water - 710ml do you mean?")];
        var run = await RunShortRequestAsync("The first one.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).Should().BeEmpty();
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"]);
    }

    [Fact]
    public async Task ChangePlanAskRecords_ACountOrAWholeSetNeedsNoQuestion()
    {
        var run = await RunShortRequestAsync("Delete the first two Water - 710ml habits.", "en", children => [DeleteCall(children[..2])],
            changePlan: true);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).Should().BeEmpty();
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"]);
    }

    [Fact]
    public async Task ChangePlanAskRecords_AFailedAskOfTheTurnIsNoReasonToRefuseTheWrite()
    {
        var ask = new AiToolCall("ask", "ask", ParseArguments(
            """{"missing_input":"record_selection","form":"choice","question":"Which?","options":[{"id":"a","label":"First"},{"id":"b","label":"Second"}]}"""));
        var run = await RunShortRequestAsync("Delete the Water - 710ml habit.", "en", children => [DeleteCall(children[..1])],
            firstRound: [ask], parts: false, changePlan: true);

        run.ToolResults.SelectMany(round => round).Where(result => result.Error == ChangeListCompiler.NotPrepared)
            .Should().BeEmpty("the failed ask used the question of the turn");
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_delete_habits");
    }

    [Fact]
    public async Task ChangePlanAskRecords_AnUnrelatedQuestionInTheHistoryStillGetsAskNeeded()
    {
        List<ChatHistoryMessage> history = [new("user", "Show my habits."), new("assistant", "Here are your habits. Anything else?")];
        var run = await RunShortRequestAsync("Delete the Water - 710ml habit.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Held.Should().BeEmpty();
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be(ChangeListCompiler.AskNeeded);
    }

    [Theory]
    [InlineData("Here are your habits.", false)]
    [InlineData("Which Water - 710ml do you mean?", true)]
    public async Task ChangePlanAskRecords_ServerOwnedHistoryIsReadByItsAssistantTextOnly(string assistantText, bool answered)
    {
        var context = JsonSerializer.Serialize(new
        {
            assistant_text = assistantText,
            tool_results = new[] { new { title = "Water - 710ml?", note = "Anything else?" } }
        });
        List<ChatHistoryMessage> history = [new("user", "Hi."), new("assistant", context) { ServerOwned = true }];
        var run = await RunShortRequestAsync("Delete the Water - 710ml habit.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Held.Select(request => request.OperationId).Should().Equal(answered ? ["bulk_delete_habits"] : []);
    }

    [Theory]
    [InlineData("choice")]
    [InlineData("question")]
    public async Task ChangePlanAskRecords_ATypedAnswerToARecordedAskTurnNeedsNoQuestionAgain(string form)
    {
        var ask = await RunAboutAskAsync(3, "en", form == "choice" ? ["choice", "question"] : ["question"], (children, _) => children);
        var response = ask.Result.Value;
        response.AiMessage.Should().BeEmpty("an ask turn keeps its question in the block part only");
        var context = ConversationTurnRecorder.BuildModelContext(response.AiMessage,
            JsonSerializer.Serialize(response, ChatStreamEvent.SerializerOptions), "[]", "[]");
        List<ChatHistoryMessage> history = [new("user", "Rename my Water - 710ml habit to Water - 1L"), new("assistant", context) { ServerOwned = true }];
        var run = await RunShortRequestAsync("The first one.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"]);
    }

    [Fact]
    public async Task ChangePlanAskRecords_ARecordedContextOverItsLimitStillShowsTheQuestion()
    {
        var results = JsonSerializer.Serialize(Enumerable.Range(0, 200).Select(index => new { title = $"Habit {index}?", note = new string('x', 80) }));
        var context = ConversationTurnRecorder.BuildModelContext("Which Water - 710ml do you mean?", null, results, "[]");
        context.Should().StartWith("""{"truncated":true""");
        List<ChatHistoryMessage> history = [new("user", "Delete a Water habit."), new("assistant", context) { ServerOwned = true }];
        var run = await RunShortRequestAsync("The first one.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"]);
    }

    [Fact]
    public async Task ChangePlanAskRecords_ATurnWithNoAskToolIsNeverRefused()
    {
        var run = await RunShortRequestAsync("Delete the Water - 710ml habit.", "en", children => [DeleteCall(children[..1])],
            parts: false, changePlan: true);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(round => round).Where(result => result.Error == ChangeListCompiler.NotPrepared).Should().BeEmpty();
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"]);
    }

    [Theory]
    [InlineData("en", "Walk", "Mark the walk as done")]
    [InlineData("en", "Walk", "I did my walk today, log it")]
    [InlineData("en", "Walk", "Check off Walk for today")]
    [InlineData("pt-BR", "Caminhada", "Marca a caminhada como feita")]
    [InlineData("pt-BR", "Caminhada", "fiz a caminhada hoje, registra pra mim")]
    [InlineData("pt-BR", "Caminhada", "dá check na Caminhada de hoje")]
    public async Task ChangePlanAskRecords_ALogOfBothRecordsOfOneNamedTitleLeadsToOneAsk(string language, string title, string message)
    {
        Habit[] walks = [CreateHabit(title), CreateHabit(title)];
        var run = await ReplayTurnAsync(message, language, walks, [[LogCall(walks)], [AboutAsk(walks)]]);

        run.Held.Should().BeEmpty();
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be(ChangeListCompiler.AskNeeded);
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Mark both walks as done")]
    [InlineData("Log my walks")]
    [InlineData("Log all the walk entries")]
    public async Task ChangePlanAskRecords_WordsForSeveralRecordsNeedNoQuestion(string message)
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        var run = await ReplayTurnAsync(message, "en", walks, [[LogCall(walks)]]);

        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).Should().BeEmpty();
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
    }

    [Theory]
    [InlineData("en", "the first 4", "Do I delete the last two or the first two? Which ones do you keep?", 0, 6)]
    [InlineData("pt-BR", "sim, os 2 últimos", "Você quer excluir os 2 últimos?", 4, 6)]
    [InlineData("pt-BR", "isso, apaga os dois últimos", "Você quer excluir os 2 últimos?", 3, 5)]
    public async Task ChangePlanAskRecords_ARequestThatTheConversationAnswersReachesAPreviewWithNoQuestion(
        string language, string message, string lastQuestion, int from, int to)
    {
        Habit[] water = [.. Enumerable.Range(0, 6).Select(_ => CreateHabit("Water - 710ml"))];
        var run = await ReplayTurnAsync(message, language, water,
            [[AboutAsk(water[from..to])], [DeleteCall(water[4..]), RenameCall(water[..4])]],
            [new("user", "Delete two of my Water habits."), new("assistant", lastQuestion)]);

        run.Issued.Should().BeEmpty();
        run.ToolResults[0].Should().ContainSingle().Which.Error.Should().Be("repeated_decision");
        run.Held.Select(request => request.OperationId).Should().BeEquivalentTo("bulk_delete_habits", "bulk_update_habits");
    }

    [Theory]
    [InlineData("""{"id":"ok","type":"yesNo","prompt":"Quer que eu crie?"}""")]
    [InlineData("""{"id":"ok","type":"singleChoice","prompt":"Quer que eu crie?","options":[{"id":"y","label":"Sim"},{"id":"n","label":"Não"}]}""")]
    public async Task ChangePlanAskRecords_AYesOrNoApprovalQuestionIsRefusedOnce(string question)
    {
        var ask = new AiToolCall("ask", "ask", ParseArguments(
            $$"""{"form":"question","missing_input":"preference","questions":[{{question}}]}"""));
        var run = await ReplayTurnAsync("coloca isso no app pra mim", "pt-BR", [], [[ask], [ask]]);

        run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Which.Error.Should().Be("preview_asks_approval");
        run.Issued.Should().ContainSingle("the model can send the question again when it cannot prepare the change");
    }

    [Fact]
    public async Task ChangePlanAskRecords_ATypedAnswerToACardThatNamesTheTitleInItsOptionsNeedsNoQuestionAgain()
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        var context = JsonSerializer.Serialize(new
        {
            assistant_text = "",
            assistant_parts = new { parts = new[] { new { block = new { title = "Which one?", options = new[] { new { label = "Walk" } } } } } }
        });
        var run = await ReplayTurnAsync("The second one in the list", "en", walks, [[LogCall(walks[1..])]],
            [new("user", "Log it."), new("assistant", context) { ServerOwned = true }]);

        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
    }

    private sealed record ReplayedTurn(List<AgentExecuteOperationRequest> Held, List<IssuedAiBlock> Issued,
        List<IReadOnlyList<AiToolCallResult>> ToolResults);

    private static AiToolCall LogCall(IEnumerable<Habit> habits) => new("bulk_log_habits", "log",
        JsonSerializer.SerializeToElement(new { habit_ids = habits.Select(habit => habit.Id) }));

    private static AiToolCall AboutAsk(IEnumerable<Habit> habits) => new("ask", "ask", JsonSerializer.SerializeToElement(new
    {
        form = "choice",
        missing_input = "record_selection",
        question = "Which one?",
        about = habits.Select(habit => habit.Id.ToString())
    }));

    /// <summary>One <c>ai_change_plan</c> turn in which the model sends the recorded calls of each round, then text.</summary>
    private async Task<ReplayedTurn> ReplayTurnAsync(string message, string language, Habit[] habits, AiToolCall[][] rounds,
        List<ChatHistoryMessage>? history = null)
    {
        EnableChangePlan();
        var user = User.Create("Reader", "reader@example.test").Value;
        user.SetLanguage(language);
        SetupUserAndPayGate(user);
        SetupSelectionHabits(habits);
        var query = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var delete = new BulkDeleteHabitsTool(_mediator, _habitRepo);
        var update = new BulkUpdateHabitsTool(_mediator);
        var log = new BulkLogHabitsTool(_mediator, _habitRepo, _userDateService,
            new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(), Substitute.For<IIdempotencyStore>(), _unitOfWork));
        var handler = CreateHandler(query, delete, update, log, RealAskTool());
        var held = HoldSelectionReplayWrites(query, delete, update, log);
        var issued = new List<IssuedAiBlock>();
        _blockStore.AddAsync(Arg.Do<IssuedAiBlock>(issued.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var replies = rounds.Select(calls => new AiResponse { ConversationContext = TestConversationContext, ToolCalls = calls })
            .Append(new AiResponse { TextMessage = "Ready." }).ToArray();
        SetupAiResponse(replies[0]);
        var toolResults = new List<IReadOnlyList<AiToolCallResult>>();
        var next = 1;
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.Add([.. results])),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Result.Success(replies[Math.Min(next++, replies.Length - 1)]));

        var result = await handler.Handle(new ProcessUserChatCommand(UserId, message, History: history,
            ClientContext: new(SupportsParts: true, PartKinds: ["habitList", "choice", "question"],
                SupportsHabitListCard: true, SupportsDatedHabitListCard: true)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        return new(held, issued, toolResults);
    }
}
