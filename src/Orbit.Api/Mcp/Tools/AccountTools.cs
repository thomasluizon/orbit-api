using System.ComponentModel;
using System.Security.Claims;
using ModelContextProtocol.Server;
using ModelContextProtocol.Protocol;
using System.Text.Json;

namespace Orbit.Api.Mcp.Tools;

[McpServerToolType]
public class AccountTools(McpExecutorBridge executorBridge)
{
    [McpServerTool(Name = "manage_account", Destructive = true), Description("Manage the user's account: reset the account, request an account-deletion code, or confirm account deletion with a code." + McpConfirmation.RequiredFlow)]
    public async Task<CallToolResult> ManageAccount(
        ClaimsPrincipal user,
        [Description("Action to perform: reset_account, request_deletion, or confirm_deletion")] string action,
        [Description("For confirm_deletion: the deletion code emailed to the user")] string? code = null,
        [Description("Confirmation token from confirm_agent_operation_v2 through the Claude connector, after step_up_agent_operation_v2 and verify_step_up_agent_operation_v2; manual API keys must use the Claude connector or make this change in the Orbit app. (required: account changes are high-risk and need step-up)")] string? confirmationToken = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await executorBridge.ExecuteAsync(user, "manage_account", new { action, code }, confirmationToken, cancellationToken);
            return result.Succeeded ? McpToolHelpers.Text($"Account: {result.TargetName}") : McpToolHelpers.Error(result.Message);
        }
        catch (ArgumentException ex)
        {
            return McpToolHelpers.Error(ex.Message);
        }
        catch (JsonException ex)
        {
            return McpToolHelpers.Error("Invalid JSON input: " + ex.Message);
        }
    }
}
