using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Models;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public class AiControllerTests
{
    private readonly IAgentCatalogService _catalogService = Substitute.For<IAgentCatalogService>();
    private readonly IAgentPolicyEvaluator _policyEvaluator = Substitute.For<IAgentPolicyEvaluator>();
    private readonly IPendingAgentOperationStore _pendingOperationStore = Substitute.For<IPendingAgentOperationStore>();
    private readonly IPendingClarificationStore _pendingClarificationStore = Substitute.For<IPendingClarificationStore>();
    private readonly IAgentStepUpService _stepUpService = Substitute.For<IAgentStepUpService>();
    private readonly IAgentAuditService _auditService = Substitute.For<IAgentAuditService>();
    private readonly IAgentOperationExecutor _operationExecutor = Substitute.For<IAgentOperationExecutor>();
    private readonly IPendingOperationChangePreviewer _changePreviewer = Substitute.For<IPendingOperationChangePreviewer>();
    private readonly IValidator<ResolveClarificationRequest> _resolveClarificationValidator =
        Substitute.For<IValidator<ResolveClarificationRequest>>();
    private readonly AiController _controller;
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 11, 30);

    public AiControllerTests()
    {
        _changePreviewer.PreviewAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<PendingOperationChangePreview?>(null));
        _controller = new AiController(
            _catalogService,
            _policyEvaluator,
            new AgentPendingStores(_pendingOperationStore, _pendingClarificationStore),
            _stepUpService,
            _auditService,
            _operationExecutor,
            new PendingOperationRevisionService(_pendingOperationStore,
                _changePreviewer,
                Substitute.For<IValidator<RevisePendingOperationRequest>>(),
                new AiToolRegistry([])),
            _resolveClarificationValidator, SameTitleDetailWriters.NoHabits());

        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) };
        var identity = new ClaimsIdentity(claims, "Test");
        var principal = new ClaimsPrincipal(identity);
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyNullClear_ReturnsClearReproposalMessageBeforeApproval(bool confirm)
    {
        var id = Guid.NewGuid();
        _pendingOperationStore.GetExecution(UserId, id).Returns(new PendingAgentOperationExecution(
            id, AgentCapabilityIds.GoalsWrite, "update_goal", Parse("""{"deadline":null}"""),
            AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation, ArgumentSchemaVersion: 0));
        var result = confirm
            ? await _controller.ConfirmPendingOperation(id, default)
            : await _controller.ExecutePendingOperation(id, new AiController.ExecutePendingOperationRequest("token"), default);
        var body = JsonSerializer.SerializeToElement(result.Should().BeOfType<ConflictObjectResult>().Subject.Value);
        body.GetProperty("error").GetString().Should().Be("pending_operation_schema_changed");
        body.GetProperty("message").GetString().Should().Contain("Ask for the change again");
        _pendingOperationStore.DidNotReceiveWithAnyArgs().Confirm(default, default);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Fact]
    public async Task GetCapabilitiesMetadata_ReturnsForbidWhenPolicyDenies()
    {
        _policyEvaluator.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>())
            .Returns(new AgentPolicyDecision(AgentPolicyDecisionStatus.Denied, null));

        var result = await _controller.GetCapabilitiesMetadata(CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
        await _auditService.DidNotReceiveWithAnyArgs().RecordAsync(default!, default);
    }

    [Fact]
    public async Task GetCapabilitiesMetadata_ReturnsCatalogAndAudits()
    {
        IReadOnlyList<AgentCapability> capabilities =
        [
            new AgentCapability(
                AgentCapabilityIds.CatalogCapabilitiesRead,
                "Capabilities",
                "Read capability catalog",
                "catalog",
                AgentScopes.CatalogRead,
                AgentRiskClass.Low,
                false,
                false,
                AgentConfirmationRequirement.None)
        ];
        _policyEvaluator.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>())
            .Returns(new AgentPolicyDecision(AgentPolicyDecisionStatus.Allowed, null));
        _catalogService.GetCapabilities().Returns(capabilities);

        var result = await _controller.GetCapabilitiesMetadata(CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().Be(capabilities);
        await _auditService.Received(1).RecordAsync(
            Arg.Is<AgentAuditEntry>(entry =>
                entry.UserId == UserId &&
                entry.SourceName == nameof(AiController.GetCapabilitiesMetadata) &&
                entry.PolicyDecision == AgentPolicyDecisionStatus.Allowed),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetOperationsMetadata_ReturnsCatalogAndAudits()
    {
        IReadOnlyList<AgentOperation> operations =
        [
            new AgentOperation(
                "list_habits",
                "List habits",
                "Read habits",
                AgentCapabilityIds.HabitsRead,
                AgentRiskClass.Low,
                AgentConfirmationRequirement.None,
                false,
                true,
                Parse("{}"),
                Parse("{}"))
        ];
        _policyEvaluator.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>())
            .Returns(new AgentPolicyDecision(AgentPolicyDecisionStatus.Allowed, null));
        _catalogService.GetOperations().Returns(operations);

        var result = await _controller.GetOperationsMetadata(CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().Be(operations);
        await _auditService.Received(1).RecordAsync(
            Arg.Is<AgentAuditEntry>(entry => entry.SourceName == nameof(AiController.GetOperationsMetadata)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetUserDataCatalog_ReturnsCatalogAndAudits()
    {
        IReadOnlyList<UserDataCatalogEntry> dataCatalog =
        [
            new UserDataCatalogEntry("profile", "Profile", "Profile data", "medium", "keep", true, true, [])
        ];
        _policyEvaluator.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>())
            .Returns(new AgentPolicyDecision(AgentPolicyDecisionStatus.Allowed, null));
        _catalogService.GetUserDataCatalog().Returns(dataCatalog);

        var result = await _controller.GetUserDataCatalog(CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().Be(dataCatalog);
        await _auditService.Received(1).RecordAsync(
            Arg.Is<AgentAuditEntry>(entry => entry.SourceName == nameof(AiController.GetUserDataCatalog)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAppSurfaces_ReturnsCatalogAndAudits()
    {
        IReadOnlyList<AppSurface> surfaces =
        [
            new AppSurface("today", "Today", "Today screen", [], [], [], [])
        ];
        _policyEvaluator.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>())
            .Returns(new AgentPolicyDecision(AgentPolicyDecisionStatus.Allowed, null));
        _catalogService.GetSurfaces().Returns(surfaces);

        var result = await _controller.GetAppSurfaces(CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().Be(surfaces);
        await _auditService.Received(1).RecordAsync(
            Arg.Is<AgentAuditEntry>(entry => entry.SourceName == nameof(AiController.GetAppSurfaces)),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("api_key")]
    [InlineData("oauth")]
    public async Task ConfirmPendingOperation_ForApiKeyUser_ReturnsForbid(string authMethod)
    {
        SetUser(isApiKey: true, authMethod: authMethod);

        var result = await _controller.ConfirmPendingOperation(Guid.NewGuid(), CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
    }

    [Theory]
    [InlineData("api_key")]
    [InlineData("oauth")]
    public async Task RefreshPendingOperationPreview_ForApiKeyUser_ReturnsForbid(string authMethod)
    {
        SetUser(isApiKey: true, authMethod: authMethod);

        var result = await _controller.RefreshPendingOperationPreview(Guid.NewGuid(), CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
        _pendingOperationStore.DidNotReceiveWithAnyArgs().GetExecution(default, default);
    }

    [Fact]
    public async Task RefreshPendingOperationPreview_ReturnsFreshPreviewWithoutExecuting()
    {
        var pendingId = Guid.NewGuid();
        var arguments = JsonDocument.Parse("""{"habits":[{"title":"First"}]}""").RootElement.Clone();
        _pendingOperationStore.GetExecution(UserId, pendingId).Returns(new PendingAgentOperationExecution(
            pendingId, AgentCapabilityIds.HabitsBulkWrite, "bulk_create_habits", arguments,
            AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation,
            PreviewFingerprint: "old"));
        var item = new PendingOperationItem("0", null, "First", [], "item-state");
        _changePreviewer.PreviewAsync(UserId, "bulk_create_habits", arguments,
                Arg.Any<CancellationToken>())
            .Returns(Result.Success<PendingOperationChangePreview?>(new PendingOperationChangePreview([], 1, [item], "fresh")));
        _pendingOperationStore.Revise(UserId, pendingId, Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), "fresh", Arg.Is<PendingOperationChangePreview?>(preview => preview!.PreviewFingerprint == "fresh"))
            .Returns(true);

        var result = await _controller.RefreshPendingOperationPreview(pendingId, CancellationToken.None);

        var response = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<PendingOperationRevisionResult>().Subject;
        response.Preview!.Items.Should().ContainSingle().Which.ItemId.Should().Be("0");
        response.Preview.ChangeTargetCount.Should().Be(1);
        response.Preview.PreviewFingerprint.Should().Be("fresh");
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
        await _auditService.Received(1).RecordAsync(
            Arg.Is<AgentAuditEntry>(entry => entry.TargetId == pendingId.ToString()
                && entry.OutcomeStatus == AgentOperationStatus.Succeeded),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, 404, "pending_operation_not_found")]
    [InlineData(true, 409, "preview_unavailable")]
    public async Task RefreshPendingOperationPreview_ReturnsExplicitFailure(
        bool exists, int status, string error)
    {
        var pendingId = Guid.NewGuid();
        if (exists)
        {
            var arguments = JsonDocument.Parse("{}").RootElement.Clone();
            _pendingOperationStore.GetExecution(UserId, pendingId).Returns(new PendingAgentOperationExecution(
                pendingId, AgentCapabilityIds.HabitsBulkWrite, "bulk_create_habits", arguments,
                AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation));
        }

        var result = await _controller.RefreshPendingOperationPreview(pendingId, CancellationToken.None);

        var response = result.Should().BeAssignableTo<ObjectResult>().Subject;
        response.StatusCode.Should().Be(status);
        response.Value.Should().BeOfType<PendingOperationRevisionResult>()
            .Which.Error.Should().Be(error);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Fact]
    public async Task ConfirmPendingOperation_NotFound_ReturnsNotFoundAndAudits()
    {
        var pendingOperationId = Guid.NewGuid();
        _pendingOperationStore.Confirm(UserId, pendingOperationId).Returns((PendingAgentOperationConfirmation?)null);

        var result = await _controller.ConfirmPendingOperation(pendingOperationId, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(404);
        await _auditService.Received(1).RecordAsync(
            Arg.Is<AgentAuditEntry>(entry =>
                entry.TargetId == pendingOperationId.ToString() &&
                entry.OutcomeStatus == AgentOperationStatus.Failed &&
                entry.Error == "pending_operation_not_found"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConfirmPendingOperation_ReturnsConfirmationToken()
    {
        var pendingOperationId = Guid.NewGuid();
        var confirmation = new PendingAgentOperationConfirmation(
            pendingOperationId,
            "agc_token",
            DateTime.UtcNow.AddMinutes(5));
        _pendingOperationStore.Confirm(UserId, pendingOperationId).Returns(confirmation);

        var result = await _controller.ConfirmPendingOperation(pendingOperationId, CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<AiController.ConfirmPendingOperationResponse>().Subject;
        response.PendingOperationId.Should().Be(pendingOperationId);
        response.ConfirmationToken.Should().Be("agc_token");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task PendingOperation_InvalidBulkCreateCannotConfirmOrExecute(bool confirm, bool hasFingerprint)
    {
        var (controller, id) = await SetupBulkCreateAsync(
            """{"habits":[{"title":"Valid"},{"title":"Invalid","frequency_unit":"Day","frequency_quantity":0}]}""",
            hasFingerprint);

        var result = confirm
            ? await controller.ConfirmPendingOperation(id, CancellationToken.None)
            : await controller.ExecutePendingOperation(id,
                new AiController.ExecutePendingOperationRequest("agc_token"), CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        _pendingOperationStore.DidNotReceiveWithAnyArgs().Confirm(default, default);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingOperation_ParentChoiceRequiredReturnsTypedErrorBeforeApproval(bool confirm)
    {
        var id = Guid.NewGuid();
        _pendingOperationStore.GetExecution(UserId, id).Returns(new PendingAgentOperationExecution(id,
            AgentCapabilityIds.HabitsBulkWrite, "bulk_create_habits", Parse("""{"habits":[{"title":"Take vitamin D","parent_habit_id":"Post Lunch"}]}"""),
            AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation));
        _changePreviewer.PreviewAsync(UserId, "bulk_create_habits", Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<PendingOperationChangePreview?>(new([], 1,
                [new("0", null, "Take vitamin D", [], "state", ValidationErrors:
                    [new("parent_habit_id", "parent_choice_required", "Choose a parent habit or No parent.")])], "preview")));

        var result = confirm ? await _controller.ConfirmPendingOperation(id, default)
            : await _controller.ExecutePendingOperation(id, new("token"), default);

        var body = JsonSerializer.SerializeToElement(result.Should().BeOfType<BadRequestObjectResult>().Which.Value);
        body.GetProperty("error").GetString().Should().Be("parent_choice_required");
        _pendingOperationStore.DidNotReceiveWithAnyArgs().Confirm(default, default);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingOperation_ValidBulkCreateExecutesOnlyWithStoredFingerprint(bool hasFingerprint)
    {
        var (controller, id) = await SetupBulkCreateAsync(
            """{"habits":[{"title":"Valid","frequency_unit":"Day","frequency_quantity":1}]}""",
            hasFingerprint);
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new AgentOperationResult("bulk_create_habits", "bulk_create_habits",
                AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.Succeeded)));

        var confirmation = await controller.ConfirmPendingOperation(id, CancellationToken.None);
        var execution = await controller.ExecutePendingOperation(id,
            new AiController.ExecutePendingOperationRequest("agc_token"), CancellationToken.None);

        confirmation.Should().BeOfType<OkObjectResult>();
        if (!hasFingerprint)
        {
            execution.Should().BeOfType<ConflictObjectResult>();
            await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
            return;
        }
        execution.Should().BeOfType<OkObjectResult>();
        _pendingOperationStore.Received(1).Confirm(UserId, id);
        await _operationExecutor.Received(1).ExecuteAsync(
            Arg.Is<AgentExecuteOperationRequest>(request => request.OperationId == "bulk_create_habits"
                && request.RequiresConfirmedOperation),
            Arg.Any<CancellationToken>());
    }

    private async Task<(AiController Controller, Guid Id)> SetupBulkCreateAsync(string json, bool hasFingerprint)
    {
        var id = Guid.NewGuid();
        var arguments = Parse(json);
        var previewer = new PendingOperationChangePreviewer(Substitute.For<IGenericRepository<Habit>>(),
            Substitute.For<IGenericRepository<Goal>>(), Substitute.For<IGenericRepository<Tag>>(),
            Substitute.For<IUserDateService>(), new AiToolRegistry([]));
        var preview = (await previewer.PreviewAsync(UserId, "bulk_create_habits", arguments)).Value;
        _pendingOperationStore.GetExecution(UserId, id).Returns(new PendingAgentOperationExecution(id,
            AgentCapabilityIds.HabitsBulkWrite, "bulk_create_habits", arguments,
            AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation,
            PreviewFingerprint: hasFingerprint ? preview!.PreviewFingerprint : null));
        _pendingOperationStore.Confirm(UserId, id).Returns(new PendingAgentOperationConfirmation(
            id, "agc_token", DateTime.UtcNow.AddMinutes(5)));
        var controller = new AiController(_catalogService, _policyEvaluator,
            new AgentPendingStores(_pendingOperationStore, _pendingClarificationStore),
            _stepUpService, _auditService, _operationExecutor,
            new PendingOperationRevisionService(_pendingOperationStore, previewer,
                Substitute.For<IValidator<RevisePendingOperationRequest>>(), new AiToolRegistry([])),
            _resolveClarificationValidator, SameTitleDetailWriters.NoHabits())
        {
            ControllerContext = _controller.ControllerContext
        };
        return (controller, id);
    }

    [Theory]
    [InlineData("api_key")]
    [InlineData("oauth")]
    public async Task MarkPendingOperationStepUp_ForApiKeyUser_ReturnsForbid(string authMethod)
    {
        SetUser(isApiKey: true, authMethod: authMethod);

        var result = await _controller.MarkPendingOperationStepUp(Guid.NewGuid(), new AiController.StepUpChallengeRequest(), CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task MarkPendingOperationStepUp_ReturnsBadRequestOnFailure()
    {
        var pendingOperationId = Guid.NewGuid();
        _stepUpService.IssueChallengeAsync(UserId, pendingOperationId, "pt-BR", Arg.Any<CancellationToken>())
            .Returns(Result.Failure<AgentStepUpChallenge>("step_up_failed"));

        var result = await _controller.MarkPendingOperationStepUp(
            pendingOperationId,
            new AiController.StepUpChallengeRequest("pt-BR"),
            CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
        await _auditService.Received(1).RecordAsync(
            Arg.Is<AgentAuditEntry>(entry => entry.Error == "step_up_failed"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MarkPendingOperationStepUp_ReturnsChallenge()
    {
        var pendingOperationId = Guid.NewGuid();
        var challenge = new AgentStepUpChallenge(Guid.NewGuid(), pendingOperationId, DateTime.UtcNow.AddMinutes(10));
        _stepUpService.IssueChallengeAsync(UserId, pendingOperationId, "en", Arg.Any<CancellationToken>())
            .Returns(Result.Success(challenge));

        var result = await _controller.MarkPendingOperationStepUp(
            pendingOperationId,
            new AiController.StepUpChallengeRequest(),
            CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().Be(challenge);
    }

    [Theory]
    [InlineData("api_key")]
    [InlineData("oauth")]
    public async Task VerifyPendingOperationStepUp_ForApiKeyUser_ReturnsForbid(string authMethod)
    {
        SetUser(isApiKey: true, authMethod: authMethod);

        var result = await _controller.VerifyPendingOperationStepUp(
            Guid.NewGuid(),
            new AiController.VerifyStepUpRequest(Guid.NewGuid(), "123456"),
            CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task VerifyPendingOperationStepUp_ReturnsBadRequestOnFailure()
    {
        var pendingOperationId = Guid.NewGuid();
        var challengeId = Guid.NewGuid();
        _stepUpService.VerifyChallengeAsync(UserId, pendingOperationId, challengeId, "123456", Arg.Any<CancellationToken>())
            .Returns(Result.Failure<PendingAgentOperation>("verify_failed"));

        var result = await _controller.VerifyPendingOperationStepUp(
            pendingOperationId,
            new AiController.VerifyStepUpRequest(challengeId, "123456"),
            CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
        await _auditService.Received(1).RecordAsync(
            Arg.Is<AgentAuditEntry>(entry => entry.Error == "verify_failed"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerifyPendingOperationStepUp_ReturnsPendingOperation()
    {
        var pendingOperationId = Guid.NewGuid();
        var challengeId = Guid.NewGuid();
        var pendingOperation = new PendingAgentOperation(
            pendingOperationId,
            AgentCapabilityIds.HabitsDelete,
            "Delete habit",
            "Delete a habit",
            AgentRiskClass.High,
            AgentConfirmationRequirement.StepUp,
            DateTime.UtcNow.AddMinutes(10));
        _stepUpService.VerifyChallengeAsync(UserId, pendingOperationId, challengeId, "123456", Arg.Any<CancellationToken>())
            .Returns(Result.Success(pendingOperation));

        var result = await _controller.VerifyPendingOperationStepUp(
            pendingOperationId,
            new AiController.VerifyStepUpRequest(challengeId, "123456"),
            CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().Be(pendingOperation);
    }

    [Fact]
    public async Task ExecutePendingOperation_NotFound_ReturnsNotFound()
    {
        _pendingOperationStore.GetExecution(UserId, Arg.Any<Guid>()).Returns((PendingAgentOperationExecution?)null);

        var result = await _controller.ExecutePendingOperation(
            Guid.NewGuid(),
            new AiController.ExecutePendingOperationRequest("agc_token"),
            CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task ExecutePendingOperation_UsesStoredPayload()
    {
        var pendingOperationId = Guid.NewGuid();
        using var argsDocument = JsonDocument.Parse("{\"habit_id\":\"habit-123\"}");

        _pendingOperationStore.GetExecution(UserId, pendingOperationId)
            .Returns(new PendingAgentOperationExecution(
                pendingOperationId,
                AgentCapabilityIds.HabitsDelete,
                "delete_habit",
                argsDocument.RootElement.Clone(),
                AgentExecutionSurface.Chat,
                AgentConfirmationRequirement.FreshConfirmation, PreviewFingerprint: "prepared"));
        _changePreviewer.PreviewAsync(UserId, "delete_habit", Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<PendingOperationChangePreview?>(new PendingOperationChangePreview([], 1,
                [new PendingOperationItem("habit-123", null, "Exercise", [], "state")], "prepared")));

        var response = new AgentExecuteOperationResponse(new AgentOperationResult(
            "delete_habit",
            "delete_habit",
            AgentRiskClass.Destructive,
            AgentConfirmationRequirement.FreshConfirmation,
            AgentOperationStatus.Succeeded,
            Summary: "Delete habit requested via Chat",
            TargetId: "habit-123",
            TargetName: "Exercise"));

        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(response);

        var result = await _controller.ExecutePendingOperation(
            pendingOperationId,
            new AiController.ExecutePendingOperationRequest("agc_token"),
            CancellationToken.None);

        var okResult = result.Should().BeOfType<OkObjectResult>().Subject;
        okResult.Value.Should().Be(response);

        await _operationExecutor.Received(1).ExecuteAsync(
            Arg.Is<AgentExecuteOperationRequest>(request =>
                request.UserId == UserId &&
                request.OperationId == "delete_habit" &&
                request.Surface == AgentExecutionSurface.Chat &&
                request.ConfirmationToken == "agc_token" &&
                request.Arguments.ValueKind == JsonValueKind.Object &&
                request.Arguments.GetProperty("habit_id").GetString() == "habit-123"),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, "Morning", "Log Morning too")]
    [InlineData(true, "Bad Habits", "Log a slip on Bad Habits too")]
    public async Task ExecutePendingOperation_LastChildLogged_OffersTheParent(bool bad, string parentTitle, string label)
    {
        var parent = Habit.Create(new(HabitSchedule.Recurring, UserId, parentTitle, FrequencyUnit.Day, 1, Today,
            IsBadHabit: bad)).Value;
        var child = Habit.Create(new(HabitSchedule.Recurring, UserId, "Cheat diet", FrequencyUnit.Day, 1, Today,
            IsBadHabit: bad, ParentHabitId: parent.Id)).Value;
        var controller = ParentOfferController([parent, child], [new HabitScheduleLogDay(child.Id, Today, 1, 0, true)]);
        var id = Guid.NewGuid();
        _pendingOperationStore.GetExecution(UserId, id).Returns(new PendingAgentOperationExecution(id,
            AgentCapabilityIds.HabitsWrite, "log_habit", JsonSerializer.SerializeToElement(new { habit_id = child.Id }),
            AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation, PreviewFingerprint: "prepared"));
        _changePreviewer.PreviewAsync(UserId, "log_habit", Arg.Any<JsonElement>(), Arg.Any<CancellationToken>(),
                Arg.Any<AgentClientContext?>())
            .Returns(Result.Success<PendingOperationChangePreview?>(new([], 1, [], "prepared")));
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new AgentOperationResult("log_habit", "log_habit",
                AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.Succeeded)));
        var client = new AgentClientContext(Locale: "en", SupportsParts: true, SupportsPendingOperationChanges: true,
            SupportsProactiveOffers: true, ConversationId: Guid.NewGuid());

        var result = await controller.ExecutePendingOperation(id,
            new AiController.ExecutePendingOperationRequest("agc_token", client), CancellationToken.None);

        var action = result.Should().BeOfType<OkObjectResult>().Which.Value.Should()
            .BeOfType<AgentExecuteOperationResponse>().Which.NextAction;
        action.Should().NotBeNull();
        action!.EntityId.Should().Be(parent.Id);
        action.Label.Should().Be(label);
    }

    private AiController ParentOfferController(List<Habit> habits, List<HabitScheduleLogDay> logs)
    {
        var habitRepository = Substitute.For<IGenericRepository<Habit>>();
        habitRepository.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(habits);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        var reader = Substitute.For<IHabitScheduleLogReader>();
        reader.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(),
            Arg.Any<CancellationToken>()).Returns(logs);
        var offers = Substitute.For<IConversationOfferStore>();
        offers.DismissedAsync(UserId, Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new HashSet<string>());
        var parentOffers = new ParentResolutionOfferService(habitRepository, Substitute.For<IGenericRepository<User>>(),
            dates, reader, offers, NullLogger<ParentResolutionOfferService>.Instance);
        return new AiController(_catalogService, _policyEvaluator,
            new AgentPendingStores(_pendingOperationStore, _pendingClarificationStore),
            _stepUpService, _auditService, _operationExecutor,
            new PendingOperationRevisionService(_pendingOperationStore, _changePreviewer,
                Substitute.For<IValidator<RevisePendingOperationRequest>>(), new AiToolRegistry([])),
            _resolveClarificationValidator, SameTitleDetailWriters.NoHabits(), parentOffers: parentOffers)
        {
            ControllerContext = _controller.ControllerContext
        };
    }

    [Fact]
    public async Task ExecutePendingOperation_ChangedTargetReturnsConflictWithoutExecuting()
    {
        var pendingOperationId = Guid.NewGuid();
        var arguments = JsonDocument.Parse("""{"filter":{"all":true}}""").RootElement.Clone();
        _pendingOperationStore.GetExecution(UserId, pendingOperationId)
            .Returns(new PendingAgentOperationExecution(pendingOperationId,
                AgentCapabilityIds.HabitsBulkDelete, "bulk_delete_habits", arguments,
                AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation,
                PreviewFingerprint: "old-state"));
        _changePreviewer.PreviewAsync(UserId, "bulk_delete_habits", Arg.Any<JsonElement>(),
                Arg.Any<CancellationToken>())
            .Returns(Result.Success<PendingOperationChangePreview?>(new PendingOperationChangePreview([], 0, [], "new-state")));

        var result = await _controller.ExecutePendingOperation(pendingOperationId,
            new AiController.ExecutePendingOperationRequest("agc_token"), CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(409);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Theory]
    [InlineData("api_key")]
    [InlineData("oauth")]
    public async Task ExecutePendingOperation_ForApiKeyUser_ReturnsForbid(string authMethod)
    {
        SetUser(isApiKey: true, authMethod: authMethod);

        var result = await _controller.ExecutePendingOperation(
            Guid.NewGuid(),
            new AiController.ExecutePendingOperationRequest("agc_token"),
            CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
    }

    [Theory]
    [InlineData("api_key")]
    [InlineData("oauth")]
    public async Task ResolveClarification_ForApiKeyUser_ReturnsForbid(string authMethod)
    {
        SetUser(isApiKey: true, authMethod: authMethod);

        var result = await _controller.ResolveClarification(
            Guid.NewGuid(),
            new ResolveClarificationRequest("{\"frequency_unit\":\"Day\"}"),
            CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task ResolveClarification_InvalidBody_ReturnsBadRequest()
    {
        StubValidatorOutcome(isValid: false, propertyName: "Value", message: "Clarification value cannot be empty.");

        var result = await _controller.ResolveClarification(
            Guid.NewGuid(),
            new ResolveClarificationRequest(""),
            CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
        await _pendingClarificationStore.DidNotReceiveWithAnyArgs()
            .GetForResolutionAsync(default, default, default);
    }

    [Fact]
    public async Task ResolveClarification_NotFound_ReturnsNotFound()
    {
        StubValidatorOutcome(isValid: true);
        _pendingClarificationStore
            .GetForResolutionAsync(Arg.Any<Guid>(), UserId, Arg.Any<CancellationToken>())
            .Returns((PendingClarificationData?)null);

        var result = await _controller.ResolveClarification(
            Guid.NewGuid(),
            new ResolveClarificationRequest("{\"frequency_unit\":\"Day\"}"),
            CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(404);
        await _operationExecutor.DidNotReceiveWithAnyArgs()
            .ExecuteAsync(default!, default);
    }

    [Fact]
    public async Task ResolveClarification_ValueNotOffered_ReturnsBadRequest()
    {
        StubValidatorOutcome(isValid: true);
        StubPendingClarification(allowedValues: ["{\"frequency_unit\":\"Day\"}"]);

        var result = await _controller.ResolveClarification(
            Guid.NewGuid(),
            new ResolveClarificationRequest("{\"frequency_unit\":\"InjectedValue\"}"),
            CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
        await _operationExecutor.DidNotReceiveWithAnyArgs()
            .ExecuteAsync(default!, default);
    }

    [Fact]
    public async Task ResolveClarification_ClaimRaceLost_ReturnsConflict()
    {
        StubValidatorOutcome(isValid: true);
        StubPendingClarification(allowedValues: ["{\"frequency_unit\":\"Day\"}"]);
        _pendingClarificationStore
            .MarkResolvedAsync(Arg.Any<Guid>(), UserId, Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _controller.ResolveClarification(
            Guid.NewGuid(),
            new ResolveClarificationRequest("{\"frequency_unit\":\"Day\"}"),
            CancellationToken.None);

        result.Should().BeOfType<ConflictObjectResult>();
        await _operationExecutor.DidNotReceiveWithAnyArgs()
            .ExecuteAsync(default!, default);
    }

    [Fact]
    public async Task ResolveClarification_SuccessfulPath_DispatchesAndReturnsOk()
    {
        StubValidatorOutcome(isValid: true);
        StubPendingClarification(
            toolName: "create_habit",
            partialArgs: "{\"title\":\"Morning habit\"}",
            allowedValues: ["{\"frequency_unit\":\"Day\",\"frequency_quantity\":1}"]);
        _pendingClarificationStore
            .MarkResolvedAsync(Arg.Any<Guid>(), UserId, Arg.Any<CancellationToken>())
            .Returns(true);
        var executorResponse = new AgentExecuteOperationResponse(new AgentOperationResult(
            OperationId: "create_habit",
            SourceName: "create_habit",
            RiskClass: AgentRiskClass.Low,
            ConfirmationRequirement: AgentConfirmationRequirement.None,
            Status: AgentOperationStatus.Succeeded,
            TargetName: "Morning habit"));
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(executorResponse);

        var result = await _controller.ResolveClarification(
            Guid.NewGuid(),
            new ResolveClarificationRequest("{\"frequency_unit\":\"Day\",\"frequency_quantity\":1}"),
            CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().Be(executorResponse);
    }

    [Fact]
    public async Task ResolveClarification_SuccessfulPath_DispatchesMergedArgsThroughExecutorWithoutBilling()
    {
        StubValidatorOutcome(isValid: true);
        StubPendingClarification(
            toolName: "create_habit",
            partialArgs: "{\"title\":\"Morning habit\"}",
            allowedValues: ["{\"frequency_unit\":\"Day\",\"frequency_quantity\":1}"]);
        _pendingClarificationStore
            .MarkResolvedAsync(Arg.Any<Guid>(), UserId, Arg.Any<CancellationToken>())
            .Returns(true);
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new AgentOperationResult(
                OperationId: "create_habit",
                SourceName: "create_habit",
                RiskClass: AgentRiskClass.Low,
                ConfirmationRequirement: AgentConfirmationRequirement.None,
                Status: AgentOperationStatus.Succeeded,
                TargetName: "Morning habit")));

        await _controller.ResolveClarification(
            Guid.NewGuid(),
            new ResolveClarificationRequest("{\"frequency_unit\":\"Day\",\"frequency_quantity\":1}"),
            CancellationToken.None);

        await _operationExecutor.Received(1).ExecuteAsync(
            Arg.Is<AgentExecuteOperationRequest>(request =>
                request.UserId == UserId &&
                request.OperationId == "create_habit" &&
                request.Surface == AgentExecutionSurface.Chat &&
                request.ConfirmationToken == null &&
                request.Arguments.GetProperty("title").GetString() == "Morning habit" &&
                request.Arguments.GetProperty("frequency_unit").GetString() == "Day"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveClarification_AsksForTheChangePreview()
    {
        StubValidatorOutcome(isValid: true);
        StubPendingClarification(
            toolName: "create_habit",
            partialArgs: "{\"title\":\"Morning habit\"}",
            allowedValues: ["{\"frequency_unit\":\"Day\",\"frequency_quantity\":1}"]);
        _pendingClarificationStore
            .MarkResolvedAsync(Arg.Any<Guid>(), UserId, Arg.Any<CancellationToken>())
            .Returns(true);
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new AgentOperationResult(
                OperationId: "create_habit",
                SourceName: "create_habit",
                RiskClass: AgentRiskClass.Low,
                ConfirmationRequirement: AgentConfirmationRequirement.FreshConfirmation,
                Status: AgentOperationStatus.PendingConfirmation)));

        await _controller.ResolveClarification(
            Guid.NewGuid(),
            new ResolveClarificationRequest("{\"frequency_unit\":\"Day\",\"frequency_quantity\":1}"),
            CancellationToken.None);

        await _operationExecutor.Received(1).ExecuteAsync(
            Arg.Is<AgentExecuteOperationRequest>(request => request.IncludeChangePreview),
            Arg.Any<CancellationToken>());
    }

    private void StubValidatorOutcome(bool isValid, string? propertyName = null, string? message = null)
    {
        var validationResult = isValid
            ? new FluentValidation.Results.ValidationResult()
            : new FluentValidation.Results.ValidationResult(
                [new FluentValidation.Results.ValidationFailure(propertyName ?? "Value", message ?? "invalid")]);
        _resolveClarificationValidator.ValidateAsync(Arg.Any<ResolveClarificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(validationResult);
    }

    private void StubPendingClarification(
        string toolName = "create_habit",
        string partialArgs = "{}",
        IReadOnlyList<string>? allowedValues = null)
    {
        var data = new PendingClarificationData(
            toolName,
            partialArgs,
            "frequency_unit",
            allowedValues ?? Array.Empty<string>(),
            DateTime.UtcNow.AddMinutes(30));
        _pendingClarificationStore
            .GetForResolutionAsync(Arg.Any<Guid>(), UserId, Arg.Any<CancellationToken>())
            .Returns(data);
    }

    private void SetUser(bool isApiKey = false, string authMethod = "api_key")
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, UserId.ToString()) };
        if (isApiKey)
            claims.Add(new Claim("auth_method", authMethod));

        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"))
            }
        };
    }

    private static JsonElement Parse(string json)
    {
        return JsonDocument.Parse(json).RootElement.Clone();
    }
}
