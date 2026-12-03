using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The <c>ai_change_plan</c> path (thomasluizon/orbit-tickets#2159) on the recorded rounds of the owner's Water turns:
/// no server question, no guard refusal of a correct write, and tool results with data and typed errors only.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    /// <summary>The model-facing payload form: the provider request drops null fields.</summary>
    private static readonly JsonSerializerOptions ModelPayloadJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// No guard refusal, no server-written question and no instruction in a tool result. The correction path stays
    /// until step 6-api, so a turn that corrects a denied write keeps the correction text (<paramref name="correction"/>).
    /// </summary>
    private static void ShouldHoldNoServerQuestion(ChatResponse response, IEnumerable<IReadOnlyList<AiToolCallResult>> rounds,
        bool correction = false)
    {
        var results = rounds.SelectMany(round => round).ToArray();
        results.Should().NotContain(result => result.Error != null
            && (result.Error.Contains("Selection is unanswered", StringComparison.Ordinal)
                || result.Error.Contains("Several targets share a title", StringComparison.Ordinal)));
        var payloads = JsonSerializer.Serialize(results.Select(result => result.Payload), ModelPayloadJson);
        payloads.Should().NotContain("selection_required");
        if (!correction)
            payloads.Should().NotContain("\"instruction\"");
        foreach (var portuguese in new[] { false, true })
            response.AiMessage.Should().NotContain(ErrorCopy.Resolve("chat.answer.selectHabit", portuguese));
        (response.AiMessage ?? string.Empty).Should().NotContain("Which habit would you like to use")
            .And.NotContain("Qual hábito você quer usar");
    }

    [Theory]
    [InlineData("Delete the Water - 710ml habit.", "en")]
    [InlineData("Apaga o hábito Water - 710ml.", "pt-BR")]
    public async Task ChangePlan_SingularWaterWriteRunsWithNoServerQuestion(string message, string language)
    {
        var run = await RunShortRequestAsync(message, language, children => [DeleteCall(children[..1])], changePlan: true);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        ShouldHoldNoServerQuestion(run.Result.Value, run.ToolResults);
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"], "the reply was: " + run.Result.Value.AiMessage);
        run.Result.Value.PendingOperations.Should().ContainSingle().Which.Items!.Select(item => item.EntityId)
            .Should().Equal(run.Children[0].Id);
    }

    [Theory]
    [InlineData("Delete the Water - 710ml habit.", "en")]
    [InlineData("Apaga o hábito Water - 710ml.", "pt-BR")]
    public async Task OldPath_SingularWaterWriteKeepsTodaysGuard(string message, string language)
    {
        var run = await RunShortRequestAsync(message, language, children => [DeleteCall(children[..1])]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Held.Should().BeEmpty();
        run.ToolResults.SelectMany(round => round).Should().Contain(result => result.Error != null
            && result.Error.Contains("Selection is unanswered", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("delete two of them, and rename the other 4 to Water - 1.18L", "en", false)]
    [InlineData("deleta dois desses, e os outros 4 coloca Water - 1.18L", "pt-BR", false)]
    [InlineData("delete two of them, and rename the other 4 to Water - 1.18L", "en", true)]
    [InlineData("deleta dois desses, e os outros 4 coloca Water - 1.18L", "pt-BR", true)]
    public async Task ChangePlan_SplitWaterRequestReachesBothWritesAndTheReadHoldsRecordsOnly(string message, string language,
        bool forSelection)
    {
        var run = await RunShortRequestAsync(message, language,
            children => [DeleteCall(children[4..]), RenameCall(children[..4])], changePlan: true,
            lookup: forSelection ? """{"search":"Water 710ml","for_selection":true,"orbit_read_complete":false}"""
                : """{"search":"Water 710ml","orbit_read_complete":false}""");

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        ShouldHoldNoServerQuestion(run.Result.Value, run.ToolResults);
        var lookup = run.ToolResults[0].Should().ContainSingle(result => result.Id == "lookup").Subject;
        lookup.Success.Should().BeTrue();
        lookup.Payload.Should().BeOfType<HabitListCard>().Which.Selection.Should().BeNull();
        lookup.ReadDirective.Should().NotBeNull();
        run.Held.Select(request => request.OperationId).Should().BeEquivalentTo(["bulk_delete_habits", "bulk_update_habits"],
            "the reply was: " + run.Result.Value.AiMessage);
        run.Result.Value.Parts?.OfType<ChatBlockPart>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, "en")]
    [InlineData(2, "en")]
    [InlineData(3, "en")]
    [InlineData(4, "en")]
    [InlineData(5, "en")]
    [InlineData(1, "pt-BR")]
    [InlineData(2, "pt-BR")]
    [InlineData(3, "pt-BR")]
    [InlineData(4, "pt-BR")]
    [InlineData(5, "pt-BR")]
    public async Task ChangePlan_StagingCardShowsAsTheModelWroteItWithNoServerQuestion(int captureRun, string language)
    {
        EnableChangePlan();
        var run = await RunSelectionCardAsync(language, ["habitList", "choice", "question"],
            children => RecordedCard(captureRun, children, language == "pt-BR"));

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        ShouldHoldNoServerQuestion(run.Result.Value, run.ToolResults);
        var issued = run.Issued.Should().ContainSingle().Subject.ReadDefinition();
        var recorded = JsonSerializer.SerializeToElement(RecordedCard(captureRun, run.Children, language == "pt-BR"));
        var form = recorded.GetProperty("form").GetString()!;
        var card = form == AiBlockKinds.Question ? recorded.GetProperty("questions")[0] : recorded;
        var question = issued.Questions?.Single();
        issued.Form.Should().Be(form);
        (question?.Prompt ?? issued.Title).Should().Be(card.GetProperty(question is null ? "question" : "prompt").GetString());
        (question?.Options?.Select(option => option.Id) ?? issued.Options.Select(option => option.Id)).Should().Equal(
            card.GetProperty("options").EnumerateArray().Select(option => option.GetProperty("id").GetString()));
        (question?.Type == "multipleChoice" || issued.MultiSelect).Should().Be(
            recorded.TryGetProperty("multiSelect", out var multi) && multi.GetBoolean());
        run.ToolResults.SelectMany(round => round).Where(result => result.Name == "ask").Should().OnlyContain(result => result.Success);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangePlan_Run4AnswerTurnKeepsTheCorrectionAndReachesOnePreviewWithBothActions(string language)
    {
        var run = await RunDeniedAnswerTurnAsync(language, children => [Calls(CorrectedRename(children)), Text(language)],
            arrange: _ => EnableChangePlan(FeatureFlagKeys.AiBlockFirst, FeatureFlagKeys.AiConversationRecording));

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        ShouldHoldNoServerQuestion(run.Result.Value, run.ToolResults, correction: true);
        var items = run.Result.Value.PendingOperations.Should().NotBeNullOrEmpty().And.Subject
            .SelectMany(operation => operation.Items!).ToArray();
        items.Where(item => item.Fields.Any(field => field.Field == "delete")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[4..].Select(child => child.Id));
        items.Where(item => item.Fields.Any(field => field.Field == "title")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[..4].Select(child => child.Id));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangePlan_Run4FailedCorrectionLeavesNoPreviewAndSaysSo(string language)
    {
        var run = await RunDeniedAnswerTurnAsync(language, _ => [Text(language), Text(language)],
            arrange: _ => EnableChangePlan(FeatureFlagKeys.AiBlockFirst, FeatureFlagKeys.AiConversationRecording));

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty("the rename half of the request was not prepared");
        run.Result.Value.AiMessage.Should().Be(NotPreparedFor(language));
    }

    /// <summary>
    /// The run-5 capture of #2127: the model read the records for a selection, and the reply held only a list card.
    /// On the flag the read holds the records and no rule, and the next round's split reaches both writes.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangePlan_Run5SelectionReadLeadsToBothWrites(string language)
    {
        var run = await RunShortRequestAsync(language == "en" ? OwnerSplitMessageEn : OwnerSplitMessagePt, language,
            children => [DeleteCall(children[4..]), RenameCall(children[..4])], changePlan: true,
            lookup: """{"search":"Water 710ml","for_selection":true,"orbit_read_complete":false}""");

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        ShouldHoldNoServerQuestion(run.Result.Value, run.ToolResults);
        run.Held.Select(request => request.OperationId).Should().BeEquivalentTo(["bulk_delete_habits", "bulk_update_habits"]);
    }

    [Theory]
    [InlineData("pt-BR", "Deixe eu escolher quais dos meus hábitos concluir, sem agir ainda.", true)]
    [InlineData("en", "Let me pick which of my habits to complete, without acting yet.", true)]
    [InlineData("pt-BR", "Deixe eu escolher quais dos meus hábitos concluir, sem agir ainda.", false)]
    [InlineData("en", "Let me pick which of my habits to complete, without acting yet.", false)]
    public async Task ChangePlan_SelectionReadAloneIssuesNoServerPickList(string language, string message, bool changePlan)
    {
        var habits = SetupPickListTurn(language);
        if (changePlan)
            EnableChangePlan();
        var toolResults = new List<IReadOnlyList<AiToolCallResult>>();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.Add([.. results])),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ConversationContext = TestConversationContext, ToolCalls = [ModelPickList(habits, "log_habits")] }));

        var result = await PickListTurnAsync(message, language);

        result.IsSuccess.Should().BeTrue(result.Error);
        if (changePlan)
        {
            var read = toolResults.Should().ContainSingle("the model reads the records and writes its own question").Subject
                .Should().ContainSingle().Subject;
            read.Payload.Should().BeOfType<HabitListCard>().Which.Selection.Should().BeNull();
            JsonSerializer.Serialize(read.Payload, ModelPayloadJson).Should().NotContain("selection_required").And.NotContain("instruction");
        }
        else
        {
            toolResults.Should().BeEmpty("the server issues its own pick list without a second model round");
        }
        result.Value.Parts!.OfType<ChatBlockPart>().Should().ContainSingle().Which.Block.Should().BeOfType<AiPickListBlock>();
    }

    [Theory]
    [InlineData("en", "Help me remember to drink water throughout the day.")]
    [InlineData("pt-BR", "Me ajude a lembrar de beber água ao longo do dia.")]
    public async Task ChangePlan_CreateTurnWithASupportedDefaultKeepsAsk(string locale, string message)
    {
        EnableChangePlan();

        var request = await SentRequestAsync(locale, message);

        request.ToolDeclarations.Select(value => JsonSerializer.SerializeToElement(value).GetProperty("name").GetString())
            .Should().Contain("ask");
    }

    [Fact]
    public void ChangePlanReadPayload_KeepsItsDataAndLosesItsInstruction()
    {
        var templates = Enumerable.Range(0, 400).Select(index => new Orbit.Application.ChecklistTemplates.Queries.ChecklistTemplateResponse(
            Guid.NewGuid(), $"Template {index} with a long name", [.. Enumerable.Range(0, 20).Select(item => $"Item {item} of a long list")])).ToArray();
        var payload = ChecklistTemplateModelPayload.From(templates);

        var plan = ProcessUserChatCommandHandler.TurnPolicy.For([FeatureFlagKeys.AiChangePlan]);
        var day = new DateOnly(2026, 11, 18);
        object[] shortened = [payload, HabitMonthModelPayload.From(new(day, day, day, 1, new([], []))),
            new HabitRankingModelPayload("id", "token", "revision", new(day, day, "UTC", "completions", default!, 10, 0),
                [], new Dictionary<string, string>(), 0, 0, true, null, 0)];
        foreach (var read in shortened)
        {
            JsonSerializer.Serialize(plan.ForModel(read)).Should().NotContainEquivalentOf("\"instruction\"");
            JsonSerializer.Serialize(ProcessUserChatCommandHandler.TurnPolicy.Legacy.ForModel(read))
                .Should().ContainEquivalentOf("\"instruction\"");
        }

        var stripped = JsonSerializer.SerializeToElement(plan.ForModel(payload));

        stripped.TryGetProperty("instruction", out _).Should().BeFalse();
        stripped.GetProperty("totalCount").GetInt32().Should().Be(400);
        stripped.GetProperty("templates").GetArrayLength().Should().Be(payload.Templates.Count);
        plan.ForModel("plain data").Should().Be("plain data");
    }
}
