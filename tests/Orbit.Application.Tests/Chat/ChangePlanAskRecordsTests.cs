using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.References;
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
}
