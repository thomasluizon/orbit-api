using static Orbit.Application.Chat.ProactiveOfferActionKinds;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Application.Chat.Queries;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private static readonly JsonSerializerOptions OfferSelectionJsonOptions = new(JsonSerializerDefaults.Web);

    private async Task RecordModelOfferDismissalsAsync(AiResponse response, ProcessUserChatCommand request, CancellationToken ct)
    {
        if (!ProactiveProposal.Enabled(request.ClientContext) || offerStore is null || response.IsTruncated) return;
        var keys = ProactiveOfferDismissal.Read(response);
        if (keys.Count == 0) return;
        var conversation = request.ClientContext!.ConversationId!.Value;
        var issued = await offerStore.IssuedAsync(request.UserId, conversation, ct);
        var owned = await IssuedOfferKeysAsync(issued, keys, ct);
        if (owned.Length > 0) await offerStore.DismissAsync(request.UserId, conversation, owned, ct);
    }

    /// <summary>
    /// The issued keys that the model named. The model read each key with the reference of its record, so a key matches an
    /// issued key as it is or as the reference book of the turn writes it.
    /// </summary>
    private async Task<string[]> IssuedOfferKeysAsync(IReadOnlyList<AiOfferFact> issued, IReadOnlyList<string> keys, CancellationToken ct)
    {
        var fullKeys = issued.Select(offer => offer.Action.OfferKey).Distinct(StringComparer.Ordinal).ToArray();
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (fullKeys.Contains(key, StringComparer.Ordinal))
            {
                named.Add(key);
                continue;
            }
            if (_referenceTurn is not { } turn)
                continue;
            foreach (var fullKey in fullKeys)
                if (await turn.ModelTextAsync(fullKey, ct) == key)
                    named.Add(fullKey);
        }
        return named.ToArray();
    }

    private async Task<ProcessUserChatCommand> LoadOfferDismissalsAsync(ProcessUserChatCommand request, CancellationToken ct)
    {
        if (!ProactiveProposal.Enabled(request.ClientContext) || offerStore is null) return request;
        var client = request.ClientContext!;
        var conversation = client.ConversationId!.Value;
        if (client.DismissedOfferKeys is { Count: > 0 } keys)
            await offerStore.DismissAsync(request.UserId, conversation, keys, ct);
        var dismissed = await offerStore.DismissedAsync(request.UserId, conversation, ct);
        return request with { ClientContext = client with { DismissedOfferKeys = dismissed.ToArray() } };
    }

    private async Task<Result<ProcessUserChatCommand>> PrepareSelectedOfferAsync(ProcessUserChatCommand request, CancellationToken ct)
    {
        if (request.ClientContext?.SelectedOfferKey is not { } key) return Result.Success(request);
        if (!ProactiveProposal.Enabled(request.ClientContext) || offerStore is null)
            return Result.Failure<ProcessUserChatCommand>("offers_not_supported");
        var conversation = request.ClientContext.ConversationId!.Value;
        var selected = await offerStore.FindIssuedAsync(request.UserId, conversation, key, ct);
        var today = await execution.UserDateService.GetUserTodayAsync(request.UserId, ct);
        if (selected is null || selected.LocalDate != today
            || selected.Action.Kind is not (PreparePreview or ContinueChat) || selected.Action.Prompt is null
            || !await OfferSourceCurrentAsync(request, selected, ct)
            || (await offerStore.DismissedAsync(request.UserId, conversation, ct)).Contains(key))
            return Result.Failure<ProcessUserChatCommand>("stale_offer");
        await offerStore.DismissAsync(request.UserId, conversation, [key], ct);
        return Result.Success(request with { Message = selected.Action.Prompt, SelectedOffer = selected });
    }

    private async Task<bool> OfferSourceCurrentAsync(ProcessUserChatCommand request, AiOfferFact selected, CancellationToken ct)
    {
        if (selected.SourceKind == ParentResolutionOffer.SourceKind)
            return await new ParentResolutionOfferService(data.HabitRepository, data.UserRepository, execution.UserDateService,
                execution.ScheduleLogReader, offerStore!, NullLogger<ParentResolutionOfferService>.Instance)
                .IsCurrentAsync(request.UserId, selected, ct);
        if (selected.PendingOperationId is { } pendingId)
        {
            var pending = execution.PendingOperationStore.GetExecution(request.UserId, pendingId);
            if (pending is null || pending.RequiresReproposal || !execution.PendingOperationStore.IsAwaitingConfirmation(request.UserId, pendingId)) return false;
            var previewer = execution.PendingOperationPreviewer ?? new PendingOperationChangePreviewer(data.HabitRepository,
                data.GoalRepository, data.TagRepository, execution.UserDateService, ai.ToolRegistry);
            var current = await previewer.PreviewAsync(request.UserId, pending.OperationId, pending.Arguments, ct, request.ClientContext);
            return current.IsSuccess && current.Value?.PreviewFingerprint == selected.Revision;
        }
        if (selected.Source is not { } source) return false;
        var fresh = await execution.Mediator.Send(new RefreshReadBlockQuery(request.UserId, source.RefreshToken,
            request.ClientContext, AuthMethod: request.AuthMethod, GrantedScopes: request.GrantedScopes,
            ReadOnlyCredential: request.IsReadOnlyCredential, GamificationOnly: selected.SourceKind == "gamification",
            HabitMonthOnly: selected.SourceKind == "habitMonth"), ct);
        return fresh.IsSuccess && fresh.Value.Read.Revision == selected.Revision;
    }

    private static string? SelectedOfferScope(AiOfferFact selected) => (selected.Action.Kind, selected.Family) switch
    {
        (PreparePreview, "log") => "Prepare a log preview for the typed habit on its supplied local date.",
        (ContinueChat, "reviewHabit") => "Read the typed habit's current configuration and propose one useful adjustment.",
        (PreparePreview, "restart") => "Call query_habits for the complete current due and overdue set. Prepare a smaller restart plan with only a small set today and a concrete local date for every deferred item.",
        (PreparePreview, "skip") => "Read the current schedule and resolve an unresolved missed occurrence of the typed habit. Use the supplied date when present; otherwise keep the missed occurrence's original local date. Never replace it with today.",
        (PreparePreview, "reminder") => "Read the typed habit's current reminder configuration and propose a reminder without changing any other setting.",
        (PreparePreview, "goalLink") => "Read current habits and the typed goal's existing links first. Propose a suitable habit link while preserving all existing links.",
        (PreparePreview, "goalTarget") => "Read the typed goal's current target and prepare an editable target adjustment without changing any other goal field.",
        (ContinueChat, "smallStep") => "Call suggest_breakdown with one_small_step=true and language matching the person. Return exactly one concrete starting action for local today, with no prerequisite read and no write preview. " + SuggestBreakdownTool.ConcreteActionInstruction,
        (ContinueChat, "notion") => "Read the stored Notion task identified by the typed target. Preserve its stated date and propose recurrence only if it fits.",
        (PreparePreview, "notification") => "Prepare a preview to mark the typed unread alert as read.",
        (ContinueChat, "reuse") when selected.Source?.QueryFamily == "list_tags" => "Read the full stored tag identified by the typed target and the current habits. Propose a suitable use in one editable preview, preserving existing tags.",
        (ContinueChat, "reuse") when selected.Source?.QueryFamily == "get_checklist_templates" => "Read the full stored checklist template identified by the typed target and the current habits. Propose a suitable use in one editable preview, preserving existing checklist entries.",
        (ContinueChat, "aim") when selected.PendingOperationId.HasValue => "Check existing goals first and avoid an equivalent goal. Prepare a goal proposal for the expressed aim in the pending preview, preserving all pending work.",
        (ContinueChat, "aim") => "Check existing goals first and avoid an equivalent goal. Prepare a goal proposal for the expressed aim in this conversation.",
        _ => null
    };

    private async Task<(ResponseCards Cards, bool Offered)> ComposeOfferAsync(ProcessUserChatCommand request,
        ChatContext context, ResponseCards cards, ToolExecutionAccumulator results, bool truncated, CancellationToken ct)
    {
        if (truncated) return (cards, false);
        try
        {
            return results.PendingOperations.Count > 0
                ? await ComposePreviewOfferAsync(request, context, cards, results, ct)
                : await ComposeOfferCoreAsync(request, context, cards, results, truncated, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Optional AI offer selection failed");
            return (cards, false);
        }
    }

    private async Task<(ResponseCards Cards, bool Offered)> ComposeOfferCoreAsync(ProcessUserChatCommand request,
        ChatContext context, ResponseCards cards, ToolExecutionAccumulator results, bool truncated, CancellationToken ct)
    {
        if (!CanComposeOffer(request, results, truncated)) return (cards, false);
        var blocks = cards.Parts?.OfType<ChatBlockPart>().ToArray() ?? [];
        var reads = results.OperationResults.Where(operation => operation.ReadBlock is not null)
            .Select(operation => operation.ReadBlock!).Where(read => blocks.Any(block =>
                ReadBlockTelemetry.Describe(block.Block).Read?.QueryId == read.Read.QueryId)).ToArray();
        if (reads.Length == 0) return (cards, false);
        var conversation = request.ClientContext!.ConversationId!.Value;
        var facts = await OfferFactsAsync(request.UserId, reads, context, ct);
        var dismissed = await offerStore!.DismissedAsync(request.UserId, conversation, ct);
        var equivalentGoal = AimGoalEquivalence.HasEquivalentActiveGoal(request.Message, context.ActiveGoals);
        var candidates = ProactiveOfferPlanner.Build(reads, facts, context.Language)
            .Where(candidate => !dismissed.Contains(candidate.Action.OfferKey))
            .Where(candidate => candidate.Family != "aim" || !equivalentGoal).Take(100).ToArray();
        var candidate = DeclaredGoalAim(candidates, reads, results)
            ?? PreferredTypedOffer(candidates)
            ?? candidates.Where(candidate => candidate.Family switch
                {
                    "aim" => results.ReadOfferIntents.Values.Contains("aim"),
                    "calendar" => results.ReadOfferIntents.Values.Contains("dated_event"),
                    "inspect" => results.ReadOfferIntents.Values.Contains("inspect"),
                    _ => false
                }).OrderBy(candidate => candidate.Family == "inspect" ? 1 : 0)
                .ThenBy(candidate => candidate.SourceKind == "goalList" ? 0 : 1).FirstOrDefault();
        if (candidate is null) return (cards, false);
        if ((await offerStore.DismissedAsync(request.UserId, conversation, ct)).Contains(candidate.Action.OfferKey))
            return (cards, false);
        if (await execution.UserDateService.GetUserTodayAsync(request.UserId, ct) != candidate.LocalDate) return (cards, false);
        await offerStore.IssueAsync(request.UserId, conversation, candidate, ct);
        var updated = blocks.Select(block =>
        {
            var read = ReadBlockTelemetry.Describe(block.Block).Read;
            return read?.QueryId == candidate.QueryId && read.Revision == candidate.Revision
                ? block with { Block = ReadBlockFactory.Attach(block.Block, read with { NextAction = candidate.Action }) } : block;
        }).ToArray();
        return (cards with { Parts = updated, AiMessage = null, ServerComposedText = true }, true);
    }

    private static void RecordReadOfferIntents(AiResponse response, ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (!ProactiveProposal.Enabled(request.ClientContext) || response.IsTruncated || !TerminalReadDirective.IsComplete(response)) return;
        results.ReadOfferIntents.Clear();
        foreach (var call in response.ToolCalls ?? [])
            if (ProactiveReadOffer.Read(call.Args) is { } intent && results.QueryReads.TryGetValue(call.Id, out var read))
                results.ReadOfferIntents[read.Read.QueryId] = intent;
    }

    /// <summary>
    /// A declared aim on a goal read keeps its action when the turn also holds another read. A typed
    /// offer from that other read, such as one small step on an empty day, does not replace it.
    /// </summary>
    private static AiOfferFact? DeclaredGoalAim(IEnumerable<AiOfferFact> candidates, IReadOnlyList<QueryReadBlock> reads,
        ToolExecutionAccumulator results)
    {
        var goalReads = reads.Where(read => read.Block is GoalListCard
            && results.ReadOfferIntents.GetValueOrDefault(read.Read.QueryId) == "aim").Select(read => read.Read.QueryId).ToHashSet();
        return goalReads.Count == 0 ? null
            : candidates.FirstOrDefault(candidate => candidate.Family == "aim" && goalReads.Contains(candidate.QueryId));
    }

    private static AiOfferFact? PreferredTypedOffer(IEnumerable<AiOfferFact> candidates) => candidates
        .Where(candidate => candidate.Family is not ("aim" or "calendar" or "inspect"))
        .OrderBy(candidate => candidate.Family switch { "reminder" => 0, "restart" => 1, "skip" => 2, "log" => 3, _ => 4 })
        .FirstOrDefault();

    private bool CanComposeOffer(ProcessUserChatCommand request, ToolExecutionAccumulator results, bool truncated) =>
        ProactiveProposal.Enabled(request.ClientContext) && offerStore is not null && results.AskBlock is null
        && !truncated && results.PendingOperations.Count == 0 && results.PolicyDenials.Count == 0 && !results.HasBudgetRecovery
        && results.OperationResults.All(operation => operation.Status == AgentOperationStatus.Succeeded);

    private async Task<ProactiveAccountFacts> OfferFactsAsync(Guid userId, QueryReadBlock[] reads, ChatContext context, CancellationToken ct)
    {
        var ids = reads.SelectMany(read => read.Block switch
        {
            HabitListCard list => list.Items.Select(item => item.Id),
            DaySummaryCard day => (day.Rows ?? []).Select(item => item.Id),
            MetricsCard { HabitId: { } id } => [id.ToString()],
            PeriodInsightCard insight => insight.NeedsAttention.Where(item => item.HabitId.HasValue).Select(item => item.HabitId!.Value.ToString()),
            _ => Array.Empty<string>()
        }).Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty).Where(id => id != Guid.Empty).ToArray();
        var habits = ids.Length == 0 ? Array.Empty<Habit>() : await data.HabitRepository.FindAsync(
            habit => habit.UserId == userId && !habit.IsDeleted && ids.Contains(habit.Id), ct);
        var days = ids.Length == 0 ? Array.Empty<HabitScheduleLogDay>() : await execution.ScheduleLogReader.ReadDaysAsync(ids,
            context.UserToday.AddDays(-14), context.UserToday, ct);
        return new ProactiveAccountFacts(context.UserToday,
            await execution.UserDateService.GetUserWeekStartDayAsync(userId, ct), habits,
            context.ActiveGoals, days, context.HasProAccess && context.EnabledFeatureFlags.Contains(Common.FeatureFlagKeys.CalendarIntegration),
            context.User?.GoogleAccessToken is not null, context.HasProAccess && context.EnabledFeatureFlags.Contains("ai_summary"));
    }

    private sealed record OfferSelection(string? CandidateId, string? Interpretation, IReadOnlyList<string>? DismissedOfferKeys);

    private async Task<OfferSelection?> SelectOfferAsync(ProcessUserChatCommand request, AiOfferFact[] candidates,
        CancellationToken ct)
    {
        if (candidates.Length == 1)
            return new OfferSelection(candidates[0].Id, candidates[0].Family == "calendar" ? "dated_event" : "aim", []);
        if (candidates.Length == 0) return null;
        try
        {
            var response = await ai.IntentService.SendWithToolsAsync(new AiToolRequest(request.Message,
                ProactiveOfferPlanner.SelectionInstruction, [], request.UserId)
            {
                Purpose = "offer_selection",
                Timeout = TimeSpan.FromSeconds(3),
                DynamicContext = JsonSerializer.Serialize(new
                {
                    Candidates = candidates.Select(candidate => new { candidate.Id, candidate.Family, candidate.Evidence, candidate.Action })
                })
            }, cancellationToken: ct);
            if (response.IsFailure || response.Value.HasToolCalls || response.Value.IsTruncated
                || response.Value.TextMessage is not { Length: > 0 and <= 4000 } json) return null;
            return JsonSerializer.Deserialize<OfferSelection>(json, OfferSelectionJsonOptions);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (JsonException) { return null; }
    }
}
