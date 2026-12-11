using Asp.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orbit.Api.Extensions;
using Orbit.Api.RateLimiting;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Api.Controllers;

/// <summary>Groups the pending-agent-state stores the AI controller touches to keep its constructor small.</summary>
public record AgentPendingStores(
    IPendingAgentOperationStore OperationStore,
    IPendingClarificationStore ClarificationStore);

[Authorize]
[ApiController]
[ApiVersion(1.0)]
[ApiVersion(2.0)]
[Route("api/ai")]
public class AiController(
    IAgentCatalogService catalogService,
    IAgentPolicyEvaluator policyEvaluator,
    AgentPendingStores pendingStores,
    IAgentStepUpService stepUpService,
    IAgentAuditService auditService,
    IAgentOperationExecutor operationExecutor,
    PendingOperationRevisionService revisionService,
    IValidator<ResolveClarificationRequest> resolveClarificationValidator,
    SameTitleDetailWriter sameTitleDetail,
    ILogger<AiController>? logger = null, IConversationPlanStore? plans = null,
    ParentResolutionOfferService? parentOffers = null) : ControllerBase
{
    [HttpGet("capabilities")]
    [ProducesResponseType(typeof(IReadOnlyList<AgentCapability>), StatusCodes.Status200OK)]
    public Task<IActionResult> GetCapabilitiesMetadata(CancellationToken cancellationToken) =>
        ReadCatalogAsync(
            AgentCapabilityIds.CatalogCapabilitiesRead,
            nameof(GetCapabilitiesMetadata),
            "Read AI capability catalog",
            catalogService.GetCapabilities,
            cancellationToken);

    [HttpGet("operations")]
    [ProducesResponseType(typeof(IReadOnlyList<AgentOperation>), StatusCodes.Status200OK)]
    public Task<IActionResult> GetOperationsMetadata(CancellationToken cancellationToken) =>
        ReadCatalogAsync(
            AgentCapabilityIds.CatalogCapabilitiesRead,
            nameof(GetOperationsMetadata),
            "Read AI operation catalog",
            catalogService.GetOperations,
            cancellationToken);

    [HttpGet("data-catalog")]
    [ProducesResponseType(typeof(IReadOnlyList<UserDataCatalogEntry>), StatusCodes.Status200OK)]
    public Task<IActionResult> GetUserDataCatalog(CancellationToken cancellationToken) =>
        ReadCatalogAsync(
            AgentCapabilityIds.CatalogDataRead,
            nameof(GetUserDataCatalog),
            "Read AI user-data catalog",
            catalogService.GetUserDataCatalog,
            cancellationToken);

    [HttpGet("surfaces")]
    [ProducesResponseType(typeof(IReadOnlyList<AppSurface>), StatusCodes.Status200OK)]
    public Task<IActionResult> GetAppSurfaces(CancellationToken cancellationToken) =>
        ReadCatalogAsync(
            AgentCapabilityIds.CatalogSurfacesRead,
            nameof(GetAppSurfaces),
            "Read AI app surface catalog",
            catalogService.GetSurfaces,
            cancellationToken);

    private async Task<IActionResult> ReadCatalogAsync<TResult>(
        string capabilityId,
        string operationName,
        string description,
        Func<TResult> readCatalog,
        CancellationToken cancellationToken)
    {
        var userId = HttpContext.GetUserId();
        var authMethod = HttpContext.User.GetAgentAuthMethod();
        var decision = await policyEvaluator.EvaluateAsync(new AgentPolicyEvaluationContext(
            capabilityId,
            userId,
            AgentExecutionSurface.Metadata,
            authMethod,
            HttpContext.User.GetGrantedAgentScopes(),
            operationName,
            description));

        if (decision.Status != AgentPolicyDecisionStatus.Allowed)
            return Forbid();

        await auditService.RecordAsync(new AgentAuditEntry(
            userId,
            capabilityId,
            operationName,
            AgentExecutionSurface.Metadata,
            authMethod,
            AgentRiskClass.Low,
            AgentPolicyDecisionStatus.Allowed,
            AgentOperationStatus.Succeeded,
            HttpContext.TraceIdentifier,
            description), cancellationToken);

        return Ok(readCatalog());
    }

    public record ConfirmPendingOperationResponse(Guid PendingOperationId, string ConfirmationToken, DateTime ExpiresAtUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiPlan? Plan = null);
    public record StepUpChallengeRequest(string Language = "en");
    public record VerifyStepUpRequest([property: JsonRequired] Guid ChallengeId, string Code);
    public record ExecutePendingOperationRequest(string ConfirmationToken, AgentClientContext? ClientContext = null);

    [HttpPost("pending-operations/{id:guid}/preview/refresh")]
    [DistributedRateLimit("ai-operations")]
    [ProducesResponseType(typeof(PendingOperationRevisionResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PendingOperationRevisionResult), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PendingOperationRevisionResult), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RefreshPendingOperationPreview(Guid id, CancellationToken cancellationToken,
        [FromQuery] string? clientContext = null)
    {
        if (HttpContext.User.GetAgentAuthMethod() is AgentAuthMethod.ApiKey or AgentAuthMethod.OAuth)
            return Forbid();

        var userId = HttpContext.GetUserId();
        if (!ClientContextQuery.TryParse(clientContext, out var parsedClientContext))
            return BadRequest(ErrorMessages.InvalidClientContext.ToErrorBody());
        var result = await revisionService.RefreshAsync(userId, id, cancellationToken, parsedClientContext);
        await auditService.RecordAsync(new AgentAuditEntry(
            userId, AgentCapabilityIds.ChatInteract, nameof(RefreshPendingOperationPreview),
            AgentExecutionSurface.Metadata, HttpContext.User.GetAgentAuthMethod(),
            AgentRiskClass.Destructive,
            result.IsSuccess ? AgentPolicyDecisionStatus.Allowed : AgentPolicyDecisionStatus.Denied,
            result.IsSuccess ? AgentOperationStatus.Succeeded : AgentOperationStatus.Failed,
            HttpContext.TraceIdentifier, "Refresh pending agent operation preview",
            TargetId: id.ToString(), Error: result.Error), cancellationToken);

        if (result.IsSuccess)
            return Ok(await sameTitleDetail.WriteAsync(userId, result, parsedClientContext, cancellationToken));
        if (result.Error == "pending_operation_not_found")
            return NotFound(result);
        return Conflict(result);
    }

    [HttpPost("pending-operations/{id:guid}/revise")]
    [DistributedRateLimit("ai-operations")]
    [ProducesResponseType(typeof(PendingOperationRevisionResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PendingOperationRevisionResult), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(PendingOperationRevisionResult), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PendingOperationRevisionResult), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RevisePendingOperation(
        Guid id, [FromBody] RevisePendingOperationRequest request, CancellationToken cancellationToken)
    {
        if (HttpContext.User.GetAgentAuthMethod() is AgentAuthMethod.ApiKey or AgentAuthMethod.OAuth)
            return Forbid();

        var userId = HttpContext.GetUserId();
        var result = await revisionService.ReviseAsync(userId, id, request, cancellationToken);
        await auditService.RecordAsync(new AgentAuditEntry(
            userId, AgentCapabilityIds.ChatInteract, nameof(RevisePendingOperation),
            AgentExecutionSurface.Metadata, HttpContext.User.GetAgentAuthMethod(),
            AgentRiskClass.Destructive,
            result.IsSuccess ? AgentPolicyDecisionStatus.Allowed : AgentPolicyDecisionStatus.Denied,
            result.IsSuccess ? AgentOperationStatus.Succeeded : AgentOperationStatus.Failed,
            HttpContext.TraceIdentifier, "Revise pending agent operation",
            TargetId: id.ToString(), Error: result.Error), cancellationToken);

        if (result.IsSuccess)
            return Ok(await sameTitleDetail.WriteAsync(userId, result, request.ClientContext, cancellationToken));
        if (result.Error == "pending_operation_not_found")
            return NotFound(result);
        if (result.Error is "stale_preview" or "revision_conflict")
            return Conflict(result);
        return BadRequest(result);
    }

    [HttpPost("pending-operations/{id:guid}/confirm")]
    [DistributedRateLimit("ai-operations")]
    [ProducesResponseType(typeof(ConfirmPendingOperationResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ConfirmPendingOperation(Guid id, CancellationToken cancellationToken,
        [FromQuery] string? clientContext = null)
    {
        if (HttpContext.User.GetAgentAuthMethod() is AgentAuthMethod.ApiKey or AgentAuthMethod.OAuth)
            return Forbid();

        var userId = HttpContext.GetUserId();
        if (!ClientContextQuery.TryParse(clientContext, out var parsedClientContext))
            return BadRequest(ErrorMessages.InvalidClientContext.ToErrorBody());
        var execution = pendingStores.OperationStore.GetExecution(userId, id);
        if (execution?.RequiresReproposal == true)
        {
            LogPendingRejection(id, execution.OperationId, "pending_operation_schema_changed");
            return Conflict(new { error = "pending_operation_schema_changed", message = "This approval uses an older tool schema. Ask for the change again." });
        }
        var approvalError = execution is null ? null
            : await revisionService.ApprovalErrorAsync(userId, execution, cancellationToken, parsedClientContext);
        var invalid = approvalError is not null;
        var confirmation = invalid ? null : pendingStores.OperationStore.Confirm(userId, id);
        await auditService.RecordAsync(new AgentAuditEntry(
            userId,
            AgentCapabilityIds.ChatInteract,
            nameof(ConfirmPendingOperation),
            AgentExecutionSurface.Metadata,
            HttpContext.User.GetAgentAuthMethod(),
            AgentRiskClass.Destructive,
            confirmation is null ? AgentPolicyDecisionStatus.Denied : AgentPolicyDecisionStatus.Allowed,
            confirmation is null ? AgentOperationStatus.Failed : AgentOperationStatus.Succeeded,
            HttpContext.TraceIdentifier,
            "Confirm pending agent operation",
            TargetId: id.ToString(),
            Error: approvalError ?? (confirmation is null ? "pending_operation_not_found" : null)), cancellationToken);

        if (confirmation is null)
            LogPendingRejection(id, execution?.OperationId ?? "unknown", approvalError ?? "pending_operation_not_found");
        if (invalid)
            return ApprovalFailure(approvalError!);

        return confirmation is null
            ? NotFound(ErrorMessages.PendingOperationNotFound.ToErrorBody())
            : Ok(new ConfirmPendingOperationResponse(
                confirmation.PendingOperationId,
                confirmation.ConfirmationToken,
                confirmation.ExpiresAtUtc,
                await ConversationPlanUpdates.AfterCommitAsync(plans, userId, id, "running",
                    logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<AiController>.Instance, cancellationToken)));
    }

    [HttpPost("pending-operations/{id:guid}/step-up")]
    [DistributedRateLimit("auth")]
    [ProducesResponseType(typeof(AgentStepUpChallenge), StatusCodes.Status200OK)]
    public async Task<IActionResult> MarkPendingOperationStepUp(
        Guid id,
        [FromBody] StepUpChallengeRequest? request,
        CancellationToken cancellationToken)
    {
        if (HttpContext.User.GetAgentAuthMethod() is AgentAuthMethod.ApiKey or AgentAuthMethod.OAuth)
            return Forbid();

        var userId = HttpContext.GetUserId();
        var result = await stepUpService.IssueChallengeAsync(
            userId,
            id,
            request?.Language ?? "en",
            cancellationToken);

        await auditService.RecordAsync(new AgentAuditEntry(
            userId,
            AgentCapabilityIds.ChatInteract,
            nameof(MarkPendingOperationStepUp),
            AgentExecutionSurface.Metadata,
            HttpContext.User.GetAgentAuthMethod(),
            AgentRiskClass.High,
            result.IsSuccess ? AgentPolicyDecisionStatus.Allowed : AgentPolicyDecisionStatus.Denied,
            result.IsSuccess ? AgentOperationStatus.Succeeded : AgentOperationStatus.Failed,
            HttpContext.TraceIdentifier,
            "Issue step-up challenge for pending agent operation",
            TargetId: id.ToString(),
            Error: result.IsSuccess ? null : result.Error), cancellationToken);

        return result.ToPayGateAwareResult(v => Ok(v));
    }

    [HttpPost("pending-operations/{id:guid}/step-up/verify")]
    [DistributedRateLimit("auth")]
    [ProducesResponseType(typeof(PendingAgentOperation), StatusCodes.Status200OK)]
    public async Task<IActionResult> VerifyPendingOperationStepUp(
        Guid id,
        [FromBody] VerifyStepUpRequest request,
        CancellationToken cancellationToken)
    {
        if (HttpContext.User.GetAgentAuthMethod() is AgentAuthMethod.ApiKey or AgentAuthMethod.OAuth)
            return Forbid();

        var userId = HttpContext.GetUserId();
        var result = await stepUpService.VerifyChallengeAsync(
            userId,
            id,
            request.ChallengeId,
            request.Code,
            cancellationToken);

        await auditService.RecordAsync(new AgentAuditEntry(
            userId,
            AgentCapabilityIds.ChatInteract,
            nameof(VerifyPendingOperationStepUp),
            AgentExecutionSurface.Metadata,
            HttpContext.User.GetAgentAuthMethod(),
            AgentRiskClass.High,
            result.IsSuccess ? AgentPolicyDecisionStatus.Allowed : AgentPolicyDecisionStatus.Denied,
            result.IsSuccess ? AgentOperationStatus.Succeeded : AgentOperationStatus.Failed,
            HttpContext.TraceIdentifier,
            "Verify step-up challenge for pending agent operation",
            TargetId: id.ToString(),
            Error: result.IsSuccess ? null : result.Error), cancellationToken);

        if (result.IsSuccess)
            result = Result.Success(await sameTitleDetail.WriteAsync(userId, result.Value, null, cancellationToken));
        return result.ToPayGateAwareResult(v => Ok(v));
    }

    [HttpPost("pending-operations/{id:guid}/execute")]
    [DistributedRateLimit("ai-operations")]
    [ProducesResponseType(typeof(AgentExecuteOperationResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ExecutePendingOperation(
        Guid id,
        [FromBody] ExecutePendingOperationRequest request,
        CancellationToken cancellationToken)
    {
        if (HttpContext.User.GetAgentAuthMethod() is AgentAuthMethod.ApiKey or AgentAuthMethod.OAuth)
            return Forbid();

        var userId = HttpContext.GetUserId();
        var pendingExecution = pendingStores.OperationStore.GetExecution(userId, id);
        if (pendingExecution is null)
        {
            LogPendingRejection(id, "unknown", "pending_operation_not_found");
            await auditService.RecordAsync(new AgentAuditEntry(
                userId,
                AgentCapabilityIds.ChatInteract,
                nameof(ExecutePendingOperation),
                AgentExecutionSurface.Metadata,
                HttpContext.User.GetAgentAuthMethod(),
                AgentRiskClass.High,
                AgentPolicyDecisionStatus.Denied,
                AgentOperationStatus.Failed,
                HttpContext.TraceIdentifier,
                "Execute pending agent operation",
                TargetId: id.ToString(),
                Error: "pending_operation_not_found"), cancellationToken);

            return NotFound(ErrorMessages.PendingOperationNotFound.ToErrorBody());
        }

        if (pendingExecution.RequiresReproposal)
        {
            LogPendingRejection(id, pendingExecution.OperationId, "pending_operation_schema_changed");
            return Conflict(new { error = "pending_operation_schema_changed", message = "This approval uses an older tool schema. Ask for the change again." });
        }

        if (await revisionService.ApprovalErrorAsync(userId, pendingExecution, cancellationToken, request.ClientContext) is { } approvalError)
        {
            LogPendingRejection(id, pendingExecution.OperationId, approvalError);
            return ApprovalFailure(approvalError);
        }

        if (!await revisionService.IsCurrentAsync(userId, pendingExecution, cancellationToken, request.ClientContext))
        {
            LogPendingRejection(id, pendingExecution.OperationId, "stale_preview");
            return Conflict(new { error = "stale_preview" });
        }

        var result = await operationExecutor.ExecuteAsync(new AgentExecuteOperationRequest(
            userId,
            pendingExecution.OperationId,
            pendingExecution.Arguments,
            pendingExecution.Surface,
            HttpContext.User.GetAgentAuthMethod(),
            HttpContext.User.GetGrantedAgentScopes(),
            HttpContext.User.IsReadOnlyCredential(),
            request.ConfirmationToken,
            HttpContext.TraceIdentifier, ClientContext: request.ClientContext)
        {
            RequiresConfirmedOperation = true
        }, cancellationToken);

        if (AgentPolicyReasons.IsStalePreview(result.Operation))
        {
            LogPendingRejection(id, pendingExecution.OperationId, AgentPolicyReasons.StalePreview);
            return Conflict(new { error = AgentPolicyReasons.StalePreview });
        }

        if (parentOffers is not null)
            result = await parentOffers.AttachAsync(userId, pendingExecution, result, request.ClientContext, cancellationToken);
        return Ok(await sameTitleDetail.WriteAsync(userId, result, request.ClientContext, cancellationToken));
    }

    private BadRequestObjectResult ApprovalFailure(string error) => error == "parent_choice_required"
        ? BadRequest(new { error, message = "Choose a parent habit or No parent in the preview." })
        : BadRequest(ErrorMessages.ValidationError.ToErrorBody());

    [HttpPost("clarifications/{operationId:guid}/resolve")]
    [DistributedRateLimit("ai-resolve")]
    [ProducesResponseType(typeof(AgentExecuteOperationResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ResolveClarification(
        Guid operationId,
        [FromBody] ResolveClarificationRequest body,
        CancellationToken cancellationToken)
    {
        var authMethod = HttpContext.User.GetAgentAuthMethod();
        if (authMethod is AgentAuthMethod.ApiKey or AgentAuthMethod.OAuth)
            return Forbid();

        var userId = HttpContext.GetUserId();

        var validation = await resolveClarificationValidator.ValidateAsync(body, cancellationToken);
        if (!validation.IsValid)
        {
            var firstError = validation.Errors[0];
            return await DenyResolveClarificationAsync(
                userId,
                authMethod,
                operationId,
                $"invalid_clarification_value:{firstError.PropertyName}",
                BadRequest(new AppError(firstError.ErrorCode ?? ErrorCodes.ValidationError, firstError.ErrorMessage).ToErrorBody()),
                cancellationToken);
        }

        var pending = await pendingStores.ClarificationStore.GetForResolutionAsync(operationId, userId, cancellationToken);
        if (pending is null)
        {
            return await DenyResolveClarificationAsync(
                userId,
                authMethod,
                operationId,
                "clarification_not_found",
                NotFound(ErrorMessages.ClarificationNotFound.ToErrorBody()),
                cancellationToken);
        }

        if (!pending.AllowedValues.Contains(body.Value, StringComparer.Ordinal))
        {
            return await DenyResolveClarificationAsync(
                userId,
                authMethod,
                operationId,
                "clarification_value_not_offered",
                BadRequest(ErrorMessages.ClarificationValueNotOffered.ToErrorBody()),
                cancellationToken);
        }

        JsonElement mergedArgs;
        try
        {
            mergedArgs = MergeClarificationValue(pending.PartialArgumentsJson, body.Value);
        }
        catch (JsonException)
        {
            return await DenyResolveClarificationAsync(
                userId,
                authMethod,
                operationId,
                "invalid_clarification_value",
                BadRequest(ErrorMessages.ClarificationValueNotJsonObject.ToErrorBody()),
                cancellationToken);
        }

        var claimed = await pendingStores.ClarificationStore.MarkResolvedAsync(operationId, userId, cancellationToken);
        if (!claimed)
        {
            var auditError = pending.ExpiresAtUtc <= DateTime.UtcNow
                ? "clarification_expired_mid_flight"
                : "clarification_already_resolved";
            return await DenyResolveClarificationAsync(
                userId,
                authMethod,
                operationId,
                auditError,
                Conflict(ErrorMessages.ClarificationAlreadyResolved.ToErrorBody()),
                cancellationToken);
        }

        return await ExecuteResolvedClarificationAsync(userId, authMethod, operationId, pending, mergedArgs, cancellationToken);
    }

    private async Task<IActionResult> DenyResolveClarificationAsync(
        Guid userId,
        AgentAuthMethod authMethod,
        Guid operationId,
        string auditError,
        IActionResult response,
        CancellationToken cancellationToken)
    {
        await RecordResolveAuditAsync(
            userId,
            authMethod,
            operationId,
            new ResolveAuditOutcome(AgentPolicyDecisionStatus.Denied, AgentOperationStatus.Failed, auditError),
            cancellationToken);

        return response;
    }

    private async Task<IActionResult> ExecuteResolvedClarificationAsync(
        Guid userId,
        AgentAuthMethod authMethod,
        Guid operationId,
        PendingClarificationData pending,
        JsonElement mergedArgs,
        CancellationToken cancellationToken)
    {
        var result = await operationExecutor.ExecuteAsync(new AgentExecuteOperationRequest(
            userId,
            pending.ToolName,
            mergedArgs,
            AgentExecutionSurface.Chat,
            authMethod,
            HttpContext.User.GetGrantedAgentScopes(),
            HttpContext.User.IsReadOnlyCredential(),
            ConfirmationToken: null,
            HttpContext.TraceIdentifier,
            IncludeChangePreview: true,
            ClientContext: pending.ClientContext), cancellationToken);

        await RecordResolveAuditAsync(
            userId,
            authMethod,
            operationId,
            new ResolveAuditOutcome(
                result.Operation.Status == AgentOperationStatus.Succeeded
                    ? AgentPolicyDecisionStatus.Allowed
                    : AgentPolicyDecisionStatus.Denied,
                result.Operation.Status,
                result.Operation.PolicyReason,
                result.Operation.TargetName),
            cancellationToken);

        return Ok(await sameTitleDetail.WriteAsync(userId, result, pending.ClientContext, cancellationToken));
    }

    private sealed record ResolveAuditOutcome(
        AgentPolicyDecisionStatus PolicyDecision,
        AgentOperationStatus Status,
        string? Error,
        string? TargetName = null);

    private Task RecordResolveAuditAsync(
        Guid userId,
        AgentAuthMethod authMethod,
        Guid operationId,
        ResolveAuditOutcome auditOutcome,
        CancellationToken cancellationToken)
    {
        return auditService.RecordAsync(new AgentAuditEntry(
            userId,
            AgentCapabilityIds.ChatInteract,
            nameof(ResolveClarification),
            AgentExecutionSurface.Chat,
            authMethod,
            AgentRiskClass.Low,
            auditOutcome.PolicyDecision,
            auditOutcome.Status,
            HttpContext.TraceIdentifier,
            "Resolve clarification",
            TargetId: operationId.ToString(),
            TargetName: auditOutcome.TargetName,
            Error: auditOutcome.Error), cancellationToken);
    }

    private static JsonElement MergeClarificationValue(string baseJson, string value)
    {
        if (JsonNode.Parse(baseJson) is not JsonObject baseNode)
            throw new JsonException("Stored partial arguments are not a JSON object.");

        if (!string.IsNullOrWhiteSpace(value))
        {
            if (JsonNode.Parse(value) is not JsonObject patchNode)
                throw new JsonException("Clarification value must be a JSON object.");

            DeepMerge(baseNode, patchNode);
        }

        return JsonDocument.Parse(baseNode.ToJsonString()).RootElement.Clone();
    }

    private void LogPendingRejection(Guid pendingOperationId, string operationId, string reasonCode) =>
        logger?.LogWarning("Pending operation {PendingOperationId} for {OperationId} rejected with {ReasonCode} (correlation {CorrelationId})",
            pendingOperationId, operationId, reasonCode, HttpContext.TraceIdentifier);

    private static void DeepMerge(JsonObject target, JsonObject patch)
    {
        foreach (var kvp in patch.ToList())
        {
            if (target[kvp.Key] is JsonObject targetChild && kvp.Value is JsonObject patchChild)
            {
                DeepMerge(targetChild, patchChild);
            }
            else
            {
                target[kvp.Key] = kvp.Value?.DeepClone();
            }
        }
    }
}
