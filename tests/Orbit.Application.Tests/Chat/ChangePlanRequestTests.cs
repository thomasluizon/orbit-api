using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>The provider request of a turn with the <c>ai_change_plan</c> flag off (thomasluizon/orbit-tickets#2159).</summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private async Task<AiToolRequest> CaptureTurnRequestAsync(string message = "Show my habits")
    {
        SetupUserAndPayGate();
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
        Declaration(request, "query_habits").GetProperty("description").GetString().Should().Be(query.Description);
        var ask = Declaration(request, "ask");
        ask.GetProperty("description").GetString().Should().Be(RealAskTool().Description);
        JsonSerializer.Serialize(ask).Should().NotContain("\"about\"").And.Contain("target_ids");
        request.SystemPrompt.Should().Contain(AskTool.AccountReadInstruction);
    }
}
