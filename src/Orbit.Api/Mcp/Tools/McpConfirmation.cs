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

    private const string StepUpSteps =
        "call step_up_agent_operation_v2 with the pending operation id. Ask the user for the emailed code. Then call verify_step_up_agent_operation_v2 with that code, the challenge id and the pending operation id. Then call confirm_agent_operation_v2 with the pending operation id. Then call this tool again with the returned confirmationToken. A manual API key gets the typed refusal.";

    public const string StepUpFlow =
        " Needs step-up verification. Call without a token and read the pending operation id. Then " + StepUpSteps;

    public const string ConditionalStepUpFlow =
        " If the reply is a pending operation id, " + StepUpSteps;

    public const string AnyOperationFlow =
        " If the reply is a pending operation id, read policyReason. For confirmation_required, call confirm_agent_operation_v2 with that id. Then call this tool again with the returned confirmationToken in the same turn. For step_up_required, " + StepUpSteps;
}
