using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using ModelContextProtocol.Server;
using Orbit.Api.Mcp.Tools;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Mcp;

public sealed class McpConfirmationFlowTextTests
{
    private const string ConfirmTool = "confirm_agent_operation_v2";
    private const string StepUpTool = "step_up_agent_operation_v2";
    private const string VerifyTool = "verify_step_up_agent_operation_v2";
    private const string AnyOperationTool = "execute_agent_operation_v2";

    private static HashSet<string> StepUpToolNames() =>
        new AgentCatalogService().GetCapabilities()
            .Where(capability => capability.ConfirmationRequirement is AgentConfirmationRequirement.StepUp
                || capability.Id == AgentCapabilityIds.ApiKeysRead)
            .SelectMany(capability => capability.McpToolNames ?? [])
            .ToHashSet(StringComparer.Ordinal);

    private static List<McpServerTool> ToolsWithConfirmationToken() =>
        typeof(McpConfirmation).Assembly.GetTypes()
            .Where(type => type.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(method => method.GetCustomAttribute<McpServerToolAttribute>() is not null)
                .Where(method => method.GetParameters().Any(parameter => parameter.Name == "confirmationToken"))
                .Select(method => McpServerTool.Create(method, RuntimeHelpers.GetUninitializedObject(type))))
            .ToList();

    [Fact]
    public void TheScan_FindsTheTokenToolsOfEverySetInThePart()
    {
        var names = ToolsWithConfirmationToken().Select(tool => tool.ProtocolTool.Name).ToList();

        names.Should().Contain([
            "delete_habit", "bulk_delete_habits", "delete_goal", "set_selected_calendars",
            "manage_calendar_sync", "manage_account", "get_api_keys", "manage_api_keys"]);
    }

    [Fact]
    public void EveryToolWithAConfirmationToken_TellsTheModelToConfirmAndRetryInTheSameTurn()
    {
        var stepUp = StepUpToolNames();
        var offenders = ToolsWithConfirmationToken()
            .Where(tool => !stepUp.Contains(tool.ProtocolTool.Name))
            .Where(tool => tool.ProtocolTool.Description is not { } text
                || !text.Contains(ConfirmTool, StringComparison.Ordinal)
                || !text.Contains("same turn", StringComparison.Ordinal)
                || !text.Contains("typed refusal", StringComparison.Ordinal))
            .Select(tool => tool.ProtocolTool.Name)
            .ToList();

        offenders.Should().BeEmpty("a model that reads the tool text must know how to finish a gated call");
    }

    [Fact]
    public void EveryStepUpTool_TellsTheModelToVerifyTheEmailedCodeBeforeItConfirms()
    {
        var stepUp = StepUpToolNames();
        var tools = ToolsWithConfirmationToken().Where(tool => stepUp.Contains(tool.ProtocolTool.Name)).ToList();

        tools.Select(tool => tool.ProtocolTool.Name).Should().BeEquivalentTo(
            "manage_account", "manage_api_keys", "manage_subscription", "get_api_keys", "get_api_key_page");
        foreach (var tool in tools)
        {
            ShouldNameTheStepUpFlowInOrder(tool);
            tool.ProtocolTool.Description.Should().NotContain("same turn", "the user must first read the emailed code");
            tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("confirmationToken")
                .GetProperty("description").GetString()
                .Should().Contain($"Confirmation token from {ConfirmTool}", "only that tool returns a token");
        }
    }

    [Fact]
    public void TheToolThatRunsAnyOperation_AlsoTellsTheStepUpFlow()
    {
        var tool = ToolsWithConfirmationToken().Single(item => item.ProtocolTool.Name == AnyOperationTool);

        tool.ProtocolTool.Description.Should().Contain("confirmation_required").And.Contain("step_up_required");
        ShouldNameTheStepUpFlowInOrder(tool, after: "step_up_required");
    }

    private static void ShouldNameTheStepUpFlowInOrder(McpServerTool tool, string? after = null)
    {
        var text = tool.ProtocolTool.Description!;
        var flow = after is null ? text : text[text.IndexOf(after, StringComparison.Ordinal)..];

        flow.Should().ContainAll(StepUpTool, "emailed code", VerifyTool, ConfirmTool, "typed refusal");
        var positions = new[] { $"call {StepUpTool}", "emailed code", $"call {VerifyTool}", $"call {ConfirmTool}", "call this tool again" }
            .Select(step => flow.IndexOf(step, StringComparison.Ordinal))
            .ToList();
        positions.Should().NotContain(-1, tool.ProtocolTool.Name).And.BeInAscendingOrder(tool.ProtocolTool.Name);
    }

    [Fact]
    public void EveryRequiredConfirmationTool_NamesThePendingOperationIdStep()
    {
        var required = ToolsWithConfirmationToken()
            .Where(tool => tool.ProtocolTool.Name is "delete_habit" or "bulk_delete_habits" or "delete_goal");

        foreach (var tool in required)
            tool.ProtocolTool.Description.Should().Contain("Call without a token, read the pending operation id");
    }

    [Fact]
    public void EveryDestructiveMutationTool_CarriesTheDestructiveHint()
    {
        var destructiveNames = new AgentCatalogService().GetCapabilities()
            .Where(capability => capability is { IsMutation: true, RiskClass: AgentRiskClass.Destructive }
                && capability.ConfirmationRequirement is not AgentConfirmationRequirement.None)
            .SelectMany(capability => capability.McpToolNames ?? [])
            .ToHashSet(StringComparer.Ordinal);
        var tools = ToolsWithConfirmationToken().Where(tool => destructiveNames.Contains(tool.ProtocolTool.Name)).ToList();

        tools.Should().NotBeEmpty();
        tools.Where(tool => tool.ProtocolTool.Annotations?.DestructiveHint is not true)
            .Select(tool => tool.ProtocolTool.Name)
            .Should().BeEmpty();
    }
}
