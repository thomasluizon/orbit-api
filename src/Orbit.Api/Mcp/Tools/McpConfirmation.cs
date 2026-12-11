namespace Orbit.Api.Mcp.Tools;

/// <summary>
/// Tool-description sentences that tell a model how to finish a confirmation-gated call.
/// </summary>
internal static class McpConfirmation
{
    public const string RequiredFlow =
        " Needs confirmation. Call without a token, read the pending operation id, call confirm_agent_operation_v2 with it, then call this tool again with the returned confirmationToken in the same turn. A manual API key gets the typed refusal.";

    public const string ConditionalFlow =
        " If the reply is a pending operation id, call confirm_agent_operation_v2 with it, then call this tool again with the returned confirmationToken in the same turn. A manual API key gets the typed refusal.";
}
