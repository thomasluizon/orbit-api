using System.Text.Json;
using Orbit.Application.Chat.Models;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    internal sealed class ToolExecutionAccumulator
    {
        private readonly List<string> _relatedSurfaces = [];
        private readonly HashSet<string> _seenRelatedSurfaces = new(StringComparer.Ordinal);
        private readonly HashSet<string> _calledToolNames = new(StringComparer.Ordinal);
        private readonly HashSet<(string Domain, string Access)> _seenToolSteps = [];
        private readonly HashSet<Guid> _supersededPendingIds = [];
        private readonly HashSet<(Guid Id, AgentOperationStatus Status)> _reportedPendingOutcomes = [];
        private readonly SemaphoreSlim _toolStepGate = new(1, 1);

        /// <summary>A turn that started with no open preview.</summary>
        public ToolExecutionAccumulator() : this(new HashSet<Guid>())
        {
        }

        /// <param name="earlierPendingIds">
        /// The previews that were open before this turn ran a tool, approved or not. A write of the turn that the store
        /// hands one of them did not create it, so the turn never withdraws or cancels it.
        /// </param>
        public ToolExecutionAccumulator(IReadOnlySet<Guid> earlierPendingIds) =>
            Previews = new TurnPreviewLedger(this, earlierPendingIds);

        /// <summary>The previews of this turn and how each one closes.</summary>
        public TurnPreviewLedger Previews { get; }

        public ChatTurnState? Recording { get; init; }

        /// <summary>The path of the turn (<see cref="ChatContext.Policy"/>).</summary>
        public TurnPolicy Policy { get; init; } = TurnPolicy.Legacy;

        /// <summary>The change lists of the turn that failed to compile. The model gets one repair round.</summary>
        public int FailedChangeLists { get; set; }

        /// <summary>A round of this turn called <c>ask</c>, even when the call failed: the model has used its question.</summary>
        public bool AskCalled { get; set; }

        /// <summary>The records that <c>ask_needed</c> refused once in this turn. A second change on them runs.</summary>
        public HashSet<Guid> AskNeededRefused { get; } = [];

        /// <summary>This turn refused one question that it already answers. The next question is issued.</summary>
        public bool SettledAskRefused { get; set; }

        /// <summary>The last change list of the turn failed, so the turn holds no preview of it.</summary>
        public bool ChangesNotPrepared { get; set; }

        public SemaphoreSlim PlanGate => _toolStepGate;
        public IReadOnlyList<Orbit.Domain.Entities.Habit> Habits { get; set; } = [];
        public IReadOnlyList<Orbit.Domain.Entities.Habit> AllHabits { get; set; } = [];
        public bool HasMutationContext { get; set; }
        public bool RequestNotPrepared { get; set; }
        public bool RequiresCreationProposal { get; set; }
        public bool RequiresExistingParent { get; init; }
        public IReadOnlyList<HabitHeadingParents.Heading> ParentHeadings { get; init; } = [];
        public HashSet<(Guid? ParentId, string Name)> ProposedHabitNames { get; } = [];
        public Dictionary<(Guid? ParentId, string Name), string> PendingHabitNames { get; } = [];
        public bool IsTaggingIntent { get; init; }
        public HashSet<string> ExistingDuplicateNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> PendingDuplicateNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> BlockedReplacementNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string[]> AmbiguousHabitNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> InvalidCalls { get; } = new(StringComparer.Ordinal);
        public HashSet<string> MissingHabitNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> PreviewedCalls { get; } = new(StringComparer.Ordinal);
        public HashSet<string> MergedCallIds { get; } = new(StringComparer.Ordinal);
        public List<AiToolCall> PreviousWriteCalls { get; } = [];
        internal List<CorrectionOccurrence> CorrectionOccurrences { get; } = [];

        /// <summary>
        /// The writes that a guard of the handler turned down with no operation result. The end of the tool loop compares
        /// them with <see cref="PreparedWrites"/>.
        /// </summary>
        internal List<CorrectionOccurrence> RefusedWrites { get; } = [];

        /// <summary>The writes of the turn that prepared a preview or ran, in every round.</summary>
        internal List<CorrectionOccurrence> PreparedWrites { get; } = [];
        public Dictionary<Guid, (string ToolName, PendingAgentOperation Preview)> PendingWriteCalls { get; } = [];

        public DateTime? AnsweredAtUtc { get; init; }
        public ChatEvalTraceCollector? EvalTrace { get; init; }
        public List<ActionResult> CommittedActions { get; } = [];
        public List<PendingAgentOperation> CommittedPendingOperations { get; } = [];

        public ChatBlockPart? AskBlock { get; set; }
        public int AskAttempts { get; set; }
        public bool CanRetryAsk { get; set; }
        public bool HasSuccessfulSelectionRead { get; set; }
        public bool HasSuccessfulAccountRead { get; set; }
        public Dictionary<string, HabitSetupDraft> MissingHabitDrafts { get; } = new(StringComparer.Ordinal);
        public OrderedDictionary<string, HabitListCardItem> ReadHabitItems { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<Guid> AnsweredTargetIds { get; } = [];
        public HabitSelectionCandidates? PendingSelection { get; set; }
        public List<HabitSelectionCandidates> SelectionCandidates { get; } = [];
        public bool HasBudgetRecovery { get; set; }
        public bool IsPreviewDiscussion { get; set; }
        public string? PreviewDiscussionText { get; private set; }

        public void CapturePreviewDiscussionText(string? text)
        {
            if (IsPreviewDiscussion && !string.IsNullOrWhiteSpace(text))
                PreviewDiscussionText ??= text;
        }

        public List<ActionResult> ActionResults { get; } = [];
        public List<AgentOperationResult> OperationResults { get; } = [];
        public Dictionary<string, QueryReadBlock> QueryReads { get; } = new(StringComparer.Ordinal);
        public Dictionary<Guid, string> ReadOfferIntents { get; } = [];
        public List<PendingAgentOperation> PendingOperations { get; } = [];

        /// <summary>Puts a card back in the answer, after the turn took it out to close it.</summary>
        public void KeepPendingOperation(string toolName, PendingAgentOperation pending)
        {
            _supersededPendingIds.Remove(pending.Id);
            PendingWriteCalls[pending.Id] = (toolName, pending);
            PendingOperations.RemoveAll(item => item.Id == pending.Id);
            if (pending.ChangeTargetCount != 0 && pending.Items is not { Count: 0 })
                PendingOperations.Add(pending);
        }

        public List<AgentPolicyDenial> PolicyDenials { get; } = [];
        public List<AiToolCallResult> ToolResults { get; } = [];
        public List<IReadOnlyList<AiToolCall>> CompositionRounds { get; } = [];

        /// <summary>
        /// Distinct names of every tool invoked this turn, used to decide whether the turn is safe to
        /// serve from the shared FAQ cache (only static, user-data-free tools may have run).
        /// </summary>
        public IReadOnlyCollection<string> CalledToolNames => _calledToolNames;

        public async Task EmitToolStepAsync(string domain, string access, Func<ChatStreamEvent, Task> streamSink)
        {
            await _toolStepGate.WaitAsync();
            try
            {
                if (_seenToolSteps.Add((domain, access)))
                    await streamSink(ChatStreamEvent.Step(domain, access));
            }
            finally
            {
                _toolStepGate.Release();
            }
        }

        /// <summary>
        /// App surface IDs (e.g. "today", "gamification") surfaced by read-only tools such as
        /// describe_feature, deduplicated in first-seen order. The client maps these to deep links.
        /// </summary>
        public IReadOnlyList<string> RelatedSurfaces => _relatedSurfaces;

        public void AddRelatedSurface(string? surface)
        {
            if (surface is not null && _seenRelatedSurfaces.Add(surface))
                _relatedSurfaces.Add(surface);
        }

        public T? LastSuccessfulPayload<T>(string toolName, Func<T, bool>? predicate = null) where T : class =>
            OperationResults.LastOrDefault(operation => operation.OperationId == toolName
                && operation.Status == AgentOperationStatus.Succeeded && operation.Payload is T payload
                && (predicate is null || predicate(payload)))?.Payload as T;

        public AgentOperationResult? LastSuccessfulOperation(string toolName) =>
            OperationResults.LastOrDefault(operation => operation.OperationId == toolName
                && operation.Status == AgentOperationStatus.Succeeded);

        public void SanitizeFailedActions(string error)
        {
            for (var index = 0; index < ActionResults.Count; index++)
            {
                if (ActionResults[index].Status == ActionStatus.Failed)
                    ActionResults[index] = ActionResults[index] with
                    {
                        Error = error,
                        MessageKey = "chat.toolResult.toolFailure",
                        Params = new()
                    };
            }
        }

        public void Add(
            string toolName,
            ActionResult? actionResult,
            AgentOperationResult? operationResult,
            AgentPolicyDenial? policyDenial,
            PendingAgentOperation? pendingOperation)
        {
            _calledToolNames.Add(toolName);
            if ((pendingOperation?.Id ?? operationResult?.PendingOperationId) is { } pendingId
                && operationResult is not null && !_reportedPendingOutcomes.Add((pendingId, operationResult.Status)))
                return;

            if (actionResult is not null)
                ActionResults.Add(actionResult);

            if (operationResult is not null)
            {
                OperationResults.Add(operationResult);
                CollectRelatedSurfaces(operationResult);
            }

            if (policyDenial is not null)
                PolicyDenials.Add(policyDenial);

            if (pendingOperation is not null && !_supersededPendingIds.Contains(pendingOperation.Id))
            {
                PendingOperations.RemoveAll(item => item.Id == pendingOperation.Id);
                if (pendingOperation.ChangeTargetCount != 0 && pendingOperation.Items is not { Count: 0 })
                    PendingOperations.Add(pendingOperation);
            }
        }

        public void SupersedePendingOperation(Guid id)
        {
            _supersededPendingIds.Add(id);
            PendingWriteCalls.Remove(id);
            PendingOperations.RemoveAll(item => item.Id == id);
            CommittedPendingOperations.RemoveAll(item => item.Id == id);
        }

        private void CollectRelatedSurfaces(AgentOperationResult operationResult)
        {
            if (operationResult.Status != AgentOperationStatus.Succeeded)
                return;

            foreach (var surface in ExtractRelatedSurfaces(operationResult.Payload).Where(_seenRelatedSurfaces.Add))
                _relatedSurfaces.Add(surface);
        }
    }

    /// <summary>
    /// Reads the optional "related_surfaces" string array from a tool's anonymous payload
    /// (e.g. describe_feature) by round-tripping it through JSON. Returns an empty sequence
    /// when the payload is null, not an object, or carries no usable surface IDs.
    /// </summary>
    private static List<string> ExtractRelatedSurfaces(object? payload)
    {
        if (payload is null)
            return [];

        JsonElement element;
        try
        {
            element = JsonSerializer.SerializeToElement(payload);
        }
        catch (NotSupportedException)
        {
            return [];
        }

        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("related_surfaces", out var surfaces)
            || surfaces.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return surfaces
            .EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToList();
    }
}
