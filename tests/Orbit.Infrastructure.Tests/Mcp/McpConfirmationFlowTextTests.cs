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
        var offenders = ToolsWithConfirmationToken()
            .Where(tool => tool.ProtocolTool.Description is not { } text
                || !text.Contains(ConfirmTool, StringComparison.Ordinal)
                || !text.Contains("same turn", StringComparison.Ordinal)
                || !text.Contains("typed refusal", StringComparison.Ordinal))
            .Select(tool => tool.ProtocolTool.Name)
            .ToList();

        offenders.Should().BeEmpty("a model that reads the tool text must know how to finish a gated call");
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
