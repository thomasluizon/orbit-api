using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// The pickList answer on the <c>ai_change_plan</c> path (thomasluizon/orbit-tickets#2160): the chosen items compile
/// with the change list compiler, with no model call, through the same executor call as the old path.
/// </summary>
public partial class AiBlockAnswerServiceTests
{
    private sealed class BulkKindTool(string name, bool readOnly = false) : IAiTool
    {
        public string Name => name;
        public bool IsReadOnly => readOnly;
        public string Description => name;
        public object GetParameterSchema() => new { type = "object", properties = new { } };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) => Task.FromResult(new ToolResult(true));
    }

    private static readonly AiToolRegistry PickListKinds = new(
        [new BulkKindTool("bulk_create_habits"), new BulkKindTool("bulk_log_habits"), new BulkKindTool("bulk_skip_habits")]);

    [Theory]
    [InlineData("create_habits")]
    [InlineData("log_habits")]
    [InlineData("skip_habits")]
    public async Task PickListAnswer_OnTheChangePlanPathGivesTheSamePreviewThroughTheSameExecutorCall(string action)
    {
        var items = Enumerable.Range(0, 4).Select(i => new AiBlockItem(i.ToString(), "Habit " + i,
            action == "create_habits" ? JsonSerializer.SerializeToElement(new { title = "Habit " + i })
                : JsonSerializer.SerializeToElement(new { habit_id = Guid.NewGuid(), date = "2026-04-03" }))).ToArray();
        var requests = new List<AgentExecuteOperationRequest>();
        var conversation = new PendingOperationConversation(Guid.NewGuid(), new DateTime(2026, 4, 3, 9, 0, 0, DateTimeKind.Utc));
        var clientContext = new AgentClientContext(SupportsParts: true, ConversationId: Guid.NewGuid());
        var responses = new List<PendingAgentOperation>();
        PendingAgentOperation? current = null;
        _executor.ExecuteAsync(Arg.Do<AgentExecuteOperationRequest>(requests.Add), Arg.Any<CancellationToken>())
            .Returns(_ => new AgentExecuteOperationResponse(new("bulk_" + action, "bulk_" + action, AgentRiskClass.Low,
                AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.PendingConfirmation), current));
        foreach (var changePlan in new[] { false, true })
        {
            var block = IssuedAiBlock.Create(UserId, new("pickList", "Choose", [], items, true, Action: action));
            _store.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
            _store.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
            var pending = new PendingAgentOperation(Guid.NewGuid(), "habits", "Habits", "Preview",
                AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, block.ExpiresAtUtc,
                Items: [new("1", null, "Habit 1", [], "fingerprint1"), new("3", null, "Habit 3", [], "fingerprint3")]);
            current = pending;
            _featureFlags.GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
                .Returns(changePlan ? [FeatureFlagKeys.AiBlockFirst, FeatureFlagKeys.AiChangePlan] : [FeatureFlagKeys.AiBlockFirst]);
            var service = new AiBlockAnswerService(_store, _work, _quota, _executor, _users, _analytics, _featureFlags,
                Substitute.For<IPendingAgentOperationStore>(), _dates, clarifications: _clarifications, registry: PickListKinds);

            var result = await service.PrepareAsync(Request(block.Id, ["3", "1"]) with
            { ClientContext = clientContext, PendingOperationConversation = conversation }, default);

            result.IsSuccess.Should().BeTrue(result.Error);
            responses.Add(result.Value.Response!.PendingOperations.Should().ContainSingle().Subject);
            responses[^1].Should().Be(pending);
        }

        requests.Should().HaveCount(2);
        requests[1].OperationId.Should().Be("bulk_" + action).And.Be(requests[0].OperationId);
        requests[1].Arguments.GetRawText().Should().Be(requests[0].Arguments.GetRawText());
        requests[1].PreviewOnly.Should().BeTrue();
        requests.Should().OnlyContain(call => call.ClientContext == clientContext, "both paths pass the client context of the request");
        requests[1].PendingOperationConversation.Should().Be(conversation).And.Be(requests[0].PendingOperationConversation);
        await _quota.DidNotReceiveWithAnyArgs().TryConsumeAiMessage(default, default!, default);
    }

    /// <summary>
    /// A preview that misses a chosen item is no preview of the answer, on both paths. The compiler gets no preview of
    /// that change, so it withdraws nothing. The refusal leaves the transaction of the answer with an exception, so the
    /// unit of work rolls back the claim of the block and the row of the preview together.
    /// </summary>
    [Fact]
    public async Task PickListAnswer_RefusesAPreviewThatMissesAChosenItemInsideTheAnswerTransaction()
    {
        var items = Enumerable.Range(0, 2).Select(i => new AiBlockItem(i.ToString(), "Habit " + i,
            JsonSerializer.SerializeToElement(new { habit_id = Guid.NewGuid(), date = "2026-04-03" }))).ToArray();
        var block = IssuedAiBlock.Create(UserId, new("pickList", "Choose", [], items, true, Action: "log_habits"));
        _store.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _store.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        var pending = new PendingAgentOperation(Guid.NewGuid(), "habits", "Habits", "Preview",
            AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, block.ExpiresAtUtc,
            Items: [new("0", null, "Habit 0", [], "fingerprint0")]);
        _executor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new("bulk_log_habits", "bulk_log_habits", AgentRiskClass.Low,
                AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.PendingConfirmation), pending));
        _featureFlags.GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns([FeatureFlagKeys.AiBlockFirst, FeatureFlagKeys.AiChangePlan]);
        var transactionFailed = false;
        _work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<PreparedAiBlockAnswer>>>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                try
                {
                    return await call.Arg<Func<CancellationToken, Task<Result<PreparedAiBlockAnswer>>>>()(default);
                }
                catch
                {
                    transactionFailed = true;
                    throw;
                }
            });
        var pendingOperations = Substitute.For<IPendingAgentOperationStore>();
        var service = new AiBlockAnswerService(_store, _work, _quota, _executor, _users, _analytics, _featureFlags,
            pendingOperations, _dates, clarifications: _clarifications, registry: PickListKinds);

        var result = await service.PrepareAsync(Request(block.Id, ["0", "1"]) with { ClientContext = new(SupportsParts: true) }, default);

        result.ErrorCode.Should().Be(ErrorCodes.AiBlockPreviewUnavailable);
        transactionFailed.Should().BeTrue("the refusal leaves the transaction with an exception, so the unit of work rolls it back");
        pendingOperations.DidNotReceiveWithAnyArgs().Withdraw(default, default, default!, default);
        await _store.DidNotReceiveWithAnyArgs().RecordAnswerAsync(default, default, default, default!, default, default, default);
    }

    /// <summary>
    /// Only the compile flow checks the kind of the answer against the change kinds of the registry. A registry with no
    /// write tool of the action, or with a read-only one, gives no preview on the flag, and the executor gets no call.
    /// With the flag off the same answer previews through the executor.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PickListAnswer_OnTheChangePlanPathRefusesAKindThatTheRegistryDoesNotHoldAndTheOldPathStillPreviews(bool readOnlyKind)
    {
        var items = Enumerable.Range(0, 2).Select(i => new AiBlockItem(i.ToString(), "Habit " + i,
            JsonSerializer.SerializeToElement(new { habit_id = Guid.NewGuid(), date = "2026-04-03" }))).ToArray();
        AiToolRegistry registry = new(readOnlyKind
            ? [new BulkKindTool("bulk_log_habits", readOnly: true)]
            : [new BulkKindTool("bulk_create_habits")]);
        var outcomes = new List<(bool Flag, string? Code, int Calls)>();
        foreach (var changePlan in new[] { true, false })
        {
            _executor.ClearReceivedCalls();
            var block = IssuedAiBlock.Create(UserId, new("pickList", "Choose", [], items, true, Action: "log_habits"));
            _store.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
            _store.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
            var pending = new PendingAgentOperation(Guid.NewGuid(), "habits", "Habits", "Preview",
                AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, block.ExpiresAtUtc,
                Items: [new("0", null, "Habit 0", [], "fingerprint0"), new("1", null, "Habit 1", [], "fingerprint1")]);
            _executor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
                .Returns(new AgentExecuteOperationResponse(new("bulk_log_habits", "bulk_log_habits", AgentRiskClass.Low,
                    AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.PendingConfirmation), pending));
            _featureFlags.GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
                .Returns(changePlan ? [FeatureFlagKeys.AiBlockFirst, FeatureFlagKeys.AiChangePlan] : [FeatureFlagKeys.AiBlockFirst]);
            var service = new AiBlockAnswerService(_store, _work, _quota, _executor, _users, _analytics, _featureFlags,
                Substitute.For<IPendingAgentOperationStore>(), _dates, clarifications: _clarifications, registry: registry);

            var result = await service.PrepareAsync(Request(block.Id, ["0", "1"]), default);

            outcomes.Add((changePlan, result.IsSuccess ? null : result.ErrorCode, _executor.ReceivedCalls().Count()));
        }

        outcomes[0].Should().Be((true, ErrorCodes.AiBlockPreviewUnavailable, 0), "the compiler refuses the kind before any write runs");
        outcomes[1].Should().Be((false, null, 1), "the old path previews through the executor");
    }
}
