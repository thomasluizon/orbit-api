using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>The provider request and the message routes of each path of a turn (thomasluizon/orbit-tickets#2159).</summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private void EnableChangePlan(params string[] others) => _featureFlagService
        .GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
        .Returns([FeatureFlagKeys.AiChangePlan, .. others]);

    /// <summary>Two habits share a title, so the old path appends the habit target instruction.</summary>
    private async Task<AiToolRequest> CaptureTurnRequestAsync(bool changePlan = false, string message = "Show my habits")
    {
        SetupResolutionAccount();
        if (changePlan)
            EnableChangePlan();
        Habit[] twins = [CreateHabit("Water"), CreateHabit("Water")];
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>()).Returns(twins);
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(twins);
        SetupAiResponse(new AiResponse { TextMessage = "Here they are." });
        var query = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var handler = CreateHandler(query, RealAskTool());

        var result = await handler.Handle(new(UserId, message,
            ClientContext: new(SupportsParts: true, PartKinds: ["choice", "question", "pickList"])), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        return _aiIntentService.ReceivedCalls().SelectMany(call => call.GetArguments().OfType<AiToolRequest>()).Single();
    }

    private static JsonElement Declaration(AiToolRequest request, string name) => request.ToolDeclarations
        .Select(declaration => JsonSerializer.SerializeToElement(declaration))
        .Single(declaration => declaration.GetProperty("name").GetString() == name);

    [Fact]
    public async Task OldPathRequest_KeepsTodaysPromptPathAndDeclarations()
    {
        var request = await CaptureTurnRequestAsync();

        request.ChangePlan.Should().BeFalse();
        request.SystemPrompt.Should().StartWith("static prompt");
        _promptBuilder.DidNotReceive().BuildStatic(Arg.Is<PromptBuildRequest>(prompt => prompt.ChangePlan));
        var query = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var declaration = Declaration(request, "query_habits");
        declaration.GetProperty("description").GetString().Should().Be(query.Description);
        declaration.GetProperty("parameters").GetProperty("properties").GetProperty("for_selection").GetProperty("description")
            .GetString().Should().Be(JsonSerializer.SerializeToElement(query.GetParameterSchema())
                .GetProperty("properties").GetProperty("for_selection").GetProperty("description").GetString());
        var ask = Declaration(request, "ask");
        ask.GetProperty("description").GetString().Should().Be(RealAskTool().Description);
        JsonSerializer.Serialize(ask).Should().NotContain("\"about\"").And.Contain("target_ids");
        request.SystemPrompt.Should().Contain(AskTool.AccountReadInstruction);
        request.AccountContext.Should().Contain(HabitTargetContext.Instruction);
        request.SystemPrompt.Should().Contain(PlanToolDeclaration.Instruction).And.Contain(TerminalWriteDirective.Instruction);
        JsonSerializer.Serialize(request.ToolDeclarations).Should().Contain($"\"name\":\"{PlanToolDeclaration.Name}\"");
    }

    [Fact]
    public async Task ChangePlanRequest_CarriesThePathAndTheShortPrompt()
    {
        _promptBuilder.BuildStatic(Arg.Is<PromptBuildRequest>(prompt => prompt.ChangePlan)).Returns("short prompt");

        var request = await CaptureTurnRequestAsync(changePlan: true);

        request.ChangePlan.Should().BeTrue();
        request.Purpose.Should().Be("chat");
        request.SystemPrompt.Should().StartWith("short prompt")
            .And.Contain("Supported ask forms: choice, pickList, question")
            .And.NotContain(AskTool.AccountReadInstruction).And.NotContain("A request to choose records needs ask");
        _promptBuilder.DidNotReceive().BuildStatic(Arg.Is<PromptBuildRequest>(prompt => !prompt.ChangePlan));
        request.AccountContext.Should().NotContain(HabitTargetContext.Instruction);
        var query = Declaration(request, "query_habits");
        query.GetProperty("description").GetString().Should().Be(ChangePlanToolDescriptions.QueryHabits)
            .And.NotContain("for_selection").And.NotContain("then ask");
        var queryProperties = query.GetProperty("parameters").GetProperty("properties");
        queryProperties.GetProperty("for_selection").GetProperty("description").GetString()
            .Should().Be(ChangePlanToolDescriptions.ForSelection);
        queryProperties.GetProperty("limit").GetProperty("maximum").GetInt32().Should().Be(200);
        var ask = Declaration(request, "ask");
        ask.GetProperty("description").GetString().Should().Be(AskTool.ChangePlanDescription);
        var forms = ask.GetProperty("parameters").GetProperty("properties").GetProperty("input").GetProperty("anyOf").EnumerateArray().ToArray();
        static bool Has(JsonElement form, string field) => form.GetProperty("properties").TryGetProperty(field, out _);
        forms.Count(form => Has(form, "about")).Should().Be(1);
        forms.Where(form => !Has(form, "about")).Select(form => Has(form, "draft_call_id")).Should().AllBeEquivalentTo(true);
        JsonSerializer.Serialize(forms).Should().NotContain("target_ids").And.NotContain("Record and bulk selection require query_habits");
        request.SystemPrompt.Should().Contain(ChangeDeclarations.Instruction).And.NotContain(PlanToolDeclaration.Instruction).And.NotContain(TerminalWriteDirective.Instruction);
        JsonSerializer.Serialize(request.ToolDeclarations).Should().NotContain($"\"name\":\"{PlanToolDeclaration.Name}\"");
    }

    [Fact]
    public void ChangePlanToolDescriptions_AddARouteToAToolAndKeepAnyOtherDescription()
    {
        var metrics = Substitute.For<Orbit.Application.Chat.Tools.IAiTool>();
        metrics.Name.Returns("get_habit_metrics");
        var other = Substitute.For<Orbit.Application.Chat.Tools.IAiTool>();
        other.Name.Returns("get_profile");

        ChangePlanToolDescriptions.For(metrics, "Metrics of a habit.")
            .Should().StartWith("Metrics of a habit. ").And.Contain("Never call it with an empty or invented habit_id.");
        ChangePlanToolDescriptions.For(other, "The profile.").Should().Be("The profile.");
        ChangePlanToolDescriptions.QueryHabits.Should().NotContain("then ask").And.NotContain("for_selection");
        ChangePlanToolDescriptions.ForSelection.Should().NotContain("then ask").And.NotContain("requires ask");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FaqMessage_ReachesTheModelOnlyOnTheFlag(bool changePlan)
    {
        SetupUserAndPayGate();
        if (changePlan)
            EnableChangePlan();
        ChatFaqCache.StoreAnswer("bad_habits", "pt", "Resposta em cache");
        SetupAiResponse(new AiResponse { TextMessage = "Um mau hábito é algo que você quer reduzir." });

        var result = await CreateHandler().Handle(new ProcessUserChatCommand(UserId, "O que e um mau habito?"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.AiMessage.Should().Be(changePlan ? "Um mau hábito é algo que você quer reduzir." : "Resposta em cache");
        await _aiIntentService.Received(changePlan ? 1 : 0).SendWithToolsAsync(Arg.Any<AiToolRequest>(),
            Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
    }
}
