using System.Text.Json;
using FluentAssertions;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class ExecuteOperationResponseContractTests
{
    private static AgentOperationResult SucceededLogOperation() =>
        new("log_habit", "log_habit", AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation,
            AgentOperationStatus.Succeeded);

    [Fact]
    public void Serialize_WithoutNextAction_OmitsNextActionKey()
    {
        var response = new AgentExecuteOperationResponse(SucceededLogOperation());

        var json = JsonSerializer.SerializeToElement(response, JsonSerializerOptions.Web);

        json.TryGetProperty("nextAction", out _).Should().BeFalse();
        response.NextAction.Should().BeNull();
    }

    [Fact]
    public void Serialize_WithNextAction_WritesKindLabelPromptEntityIdAndDate()
    {
        var parentId = Guid.NewGuid();
        var date = new DateOnly(2026, 11, 30);
        var nextAction = new AiNextAction(
            $"parent:{parentId}:2026-11-30",
            "preparePreview",
            "Log Morning routine too",
            Prompt: "Log Morning routine for 11/30/2026.",
            EntityId: parentId,
            Date: date);
        var response = new AgentExecuteOperationResponse(SucceededLogOperation(), NextAction: nextAction);

        var json = JsonSerializer.SerializeToElement(response, JsonSerializerOptions.Web);

        var serializedAction = json.GetProperty("nextAction");
        serializedAction.GetProperty("offerKey").GetString().Should().Be($"parent:{parentId}:2026-11-30");
        serializedAction.GetProperty("kind").GetString().Should().Be("preparePreview");
        serializedAction.GetProperty("label").GetString().Should().Be("Log Morning routine too");
        serializedAction.GetProperty("prompt").GetString().Should().Be("Log Morning routine for 11/30/2026.");
        serializedAction.GetProperty("entityId").GetGuid().Should().Be(parentId);
        serializedAction.GetProperty("date").GetString().Should().Be("2026-11-30");
        JsonSerializer.Deserialize<AgentExecuteOperationResponse>(json, JsonSerializerOptions.Web)
            .Should().BeEquivalentTo(response);
    }

    [Theory]
    [InlineData("openapi.json")]
    [InlineData("openapi_v2.json")]
    [InlineData("openapi_v1-r2.json")]
    [InlineData("openapi_v2-r2.json")]
    public void GeneratedOpenApi_AppendsOptionalNextActionToExecuteOperationResponse(string artifact)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../..", "src/Orbit.Api", artifact));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var schema = document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("AgentExecuteOperationResponse");

        schema.GetProperty("required").EnumerateArray().Select(field => field.GetString())
            .Should().Equal("operation");
        var properties = schema.GetProperty("properties");
        properties.EnumerateObject().Select(property => property.Name)
            .Should().Equal("operation", "pendingOperation", "policyDenial", "plan", "nextAction");
        properties.GetProperty("nextAction").GetProperty("oneOf").EnumerateArray()
            .Any(value => value.TryGetProperty("$ref", out var reference)
                && reference.GetString() == "#/components/schemas/AstraNextAction")
            .Should().BeTrue();
    }
}
