using System.Globalization;
using System.Text.Json;
using Orbit.Application.Chat.References;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private const int MaxChoiceRecords = 4;
    private const int MaxQuestionRecords = 10;

    /// <summary>The <c>ask</c> of the <c>ai_change_plan</c> path: no read-before-ask gate, <c>about</c> record hydration, and typed errors.</summary>
    private async Task<ToolCallOutcome> ExecuteChangePlanAskAsync(AiToolCall call, ProcessUserChatCommand request,
        ToolExecutionAccumulator results, CancellationToken ct)
    {
        var flags = await data.FeatureFlagService.GetEnabledKeysForUserAsync(request.UserId, ct);
        if (request.AuthMethod != AgentAuthMethod.Jwt || flags.Contains(FeatureFlagKeys.AiAskBlocksDisabled)
            || flags.Contains(FeatureFlagKeys.AiPartsDisabled) || request.ClientContext?.SupportsParts != true || results.AskBlock is not null)
            return TypedAskError(call, "ask_unavailable");
        var client = request.ClientContext;
        var kinds = client.PartKinds ?? [];
        var user = await data.UserRepository.GetByIdAsync(request.UserId, ct);
        var card = AboutRecords(call.Args) is { } about
            ? RecordsCard(call, about, request.UserId, results.AllHabits, kinds,
                LocaleHelper.IsPortuguese(ChatLocale.Resolve(client, user?.Language)))
            : await ParseChangePlanAskAsync(call, request.UserId, client, ct);
        if (card.Error is { } error)
            return error;
        if (ChangePlanRepeatedDecisionError(card.Definition!, results) is { } repeated)
            return TypedAskError(call, "repeated_decision", new Dictionary<string, object?> { ["detail"] = repeated });
        return kinds.Contains(card.Definition!.Form, StringComparer.Ordinal)
            ? await IssueAskBlockAsync(call, card.Definition, request, results, user, ct)
            : TypedAskError(call, "ask_form_unsupported");
    }

    private async Task<RecordsCardVerdict> ParseChangePlanAskAsync(AiToolCall call, Guid userId,
        AgentClientContext client, CancellationToken ct)
    {
        if (!CanAttemptAsk(call.Args, client))
            return new(null, TypedAskError(call, "ask_form_unsupported"));
        if (ai.ToolRegistry.GetTool("ask") is not { } tool)
            return new(null, TypedAskError(call, "ask_unavailable"));
        var result = await tool.ExecuteAsync(call.Args, userId, ct);
        return result is { Success: true, Payload: AiBlockDefinition parsed }
            ? new(AskBlockNegotiation.Definition(parsed, client, call.Args), null)
            : new(null, TypedAskError(call, "ask_invalid_arguments", new Dictionary<string, object?> { ["detail"] = result.Error }));
    }

    private static ToolCallOutcome TypedAskError(AiToolCall call, string code, IReadOnlyDictionary<string, object?>? details = null) =>
        new(TypedToolError(call, code, details), null, null, null, null, FailureKey: code);

    private static IReadOnlyList<string>? AboutRecords(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && JsonArgumentParser.GetOptionalString(args, "form") == AiBlockKinds.Choice
        && args.TryGetProperty(AskTool.AboutArgument, out var about) && about.ValueKind == JsonValueKind.Array
            ? [.. about.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : string.Empty)]
            : null;

    /// <summary>
    /// After the person answered a choice about records in this turn, a new question about the same records asks the same
    /// decision again. The typed error tells the model to prepare the preview from the answer.
    /// </summary>
    private static string? ChangePlanRepeatedDecisionError(AiBlockDefinition definition, ToolExecutionAccumulator results)
    {
        if (results.AnsweredTargetIds.Count == 0)
            return null;
        var targets = definition.Form switch
        {
            AiBlockKinds.Choice => definition.Options.SelectMany(AiChoiceSelection.TargetsOf),
            AiBlockKinds.Question => (definition.Questions ?? []).SelectMany(question => question.Options ?? []).Select(option => option.Id),
            _ => definition.Items.Select(item => item.Id)
        };
        return targets.Any(target => Guid.TryParse(target, out var id) && results.AnsweredTargetIds.Contains(id))
            ? "The person already answered this decision, and the answer covers these records. Do not ask it again, from another side or as a confirmation. Prepare the change for the chosen record with the matching write tool."
            : null;
    }

    private sealed record RecordsCardVerdict(AiBlockDefinition? Definition, ToolCallOutcome? Error);

    private static RecordsCardVerdict RecordsCard(AiToolCall call, IReadOnlyList<string> about, Guid userId,
        IReadOnlyList<Habit> habits, IReadOnlyCollection<string> kinds, bool portuguese)
    {
        var question = JsonArgumentParser.GetOptionalString(call.Args, "question");
        var ids = about.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (string.IsNullOrWhiteSpace(question) || question.Length > 120 || ids.Length < 2)
            return new(null, TypedAskError(call, "ask_invalid_arguments",
                new Dictionary<string, object?> { ["detail"] = "A choice about records needs a question of 1 to 120 characters and at least 2 distinct records." }));
        var owned = habits.Where(habit => habit.UserId == userId).ToDictionary(habit => habit.Id);
        var unknown = ids.Where(id => !Guid.TryParse(id, out var parsed) || !owned.ContainsKey(parsed)).ToArray();
        if (unknown.Length > 0)
            return new(null, TypedAskError(call, "unknown_record", new Dictionary<string, object?>
            {
                ["count"] = unknown.Length,
                ["forms"] = unknown.Select(IdForm).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            }));
        var choice = kinds.Contains(AiBlockKinds.Choice, StringComparer.Ordinal);
        var form = kinds.Contains(AiBlockKinds.Question, StringComparer.Ordinal);
        if (!choice && !form)
            return new(null, TypedAskError(call, "ask_form_unsupported"));
        var limit = form ? MaxQuestionRecords : MaxChoiceRecords;
        if (ids.Length > limit)
            return new(null, TypedAskError(call, "too_many_candidates", new Dictionary<string, object?> { ["count"] = ids.Length, ["limit"] = limit }));

        var chosen = ids.Select(Guid.Parse).ToHashSet();
        var records = HabitAppListOrder.Order(owned.Values).Where(habit => chosen.Contains(habit.Id)).ToArray();
        var several = JsonArgumentParser.GetOptionalBool(call.Args, AskTool.SeveralArgument) == true;
        var freeText = JsonArgumentParser.GetOptionalBool(call.Args, "allowFreeText") == true;
        return choice && records.Length <= MaxChoiceRecords
            ? new(new AiBlockDefinition(AiBlockKinds.Choice, question,
                [.. records.Select(record => new AiBlockOption(record.Id.ToString(), Shorten(record.Title, 20), RecordDetail(record, owned, portuguese, 24)))],
                [], several, freeText), null)
            : new(new AiBlockDefinition(AiBlockKinds.Question, string.Empty, [], [],
                Questions: [new AiQuestion(RecordQuestionId, several ? "multipleChoice" : "singleChoice", question,
                    [.. records.Select(record => new AiQuestionOption(record.Id.ToString(),
                        RecordDetail(record, owned, portuguese, 37) is { } detail ? $"{Shorten(record.Title, 80)} ({detail})" : Shorten(record.Title, 120)))], freeText)]), null);
    }

    /// <summary>The form of an id that names no habit of the person: <c>guid</c>, <c>reference</c> (a short reference) or <c>text</c>. It holds no value of the id.</summary>
    private static string IdForm(string id) => Guid.TryParse(id, out _) ? "guid" : ReferenceCodes.IsReference(id) ? "reference" : "text";

    private static string? RecordDetail(Habit record, IReadOnlyDictionary<Guid, Habit> owned, bool portuguese, int max)
    {
        var parent = record.ParentHabitId is { } parentId && owned.TryGetValue(parentId, out var parentHabit) ? parentHabit.Title : null;
        var group = HabitAppListOrder.SameTitleGroup(record, owned.Values, HabitNameMatcher.TitleKey);
        var place = group.Count < 2 ? null : string.Format(CultureInfo.InvariantCulture,
            portuguese ? "{0}º de {1}" : "{0} of {1}", group.ToList().FindIndex(habit => habit.Id == record.Id) + 1, group.Count);
        return (parent, place) switch
        {
            (null, null) => null,
            (null, _) => place,
            (_, null) => Shorten(parent, max),
            _ => $"{Shorten(parent, Math.Max(1, max - place.Length - 2))}, {place}"
        };
    }
}
