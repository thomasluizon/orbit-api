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
        if (SettledAskRefusal(card.Definition!, call.Args, request, results) is { } settled)
            return TypedAskError(call, settled.Code, new Dictionary<string, object?> { ["detail"] = settled.Detail });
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

    /// <summary>
    /// The refusal of a change on records of a set with one title (<see cref="LeavesTheRecordsOpen"/>) when nothing asks which
    /// one. The person answered no question about that set and the turn can ask one, so the model gets <c>ask_needed</c> once for
    /// each record set: it asks, or it sends the change again when the message already tells the records apart.
    /// </summary>
    private static IReadOnlyList<ChangeError> UnaskedDuplicates(ProcessUserChatCommand request,
        IReadOnlyList<ProposedChange> changes, ToolExecutionAccumulator results)
    {
        if (results.AskCalled || request.BlockAnswer is not null)
            return [];
        var question = LastAssistantQuestion(request.History);
        var owned = results.AllHabits.Where(habit => habit.UserId == request.UserId).ToDictionary(habit => habit.Id);
        var refused = new List<ChangeError>();
        foreach (var change in changes)
        {
            var named = ChangeListCompiler.RecordIds(change.Arguments).Where(owned.ContainsKey).ToHashSet();
            var shared = named.Select(id => HabitAppListOrder.SameTitleGroup(owned[id], owned.Values, HabitNameMatcher.TitleKey))
                .Where(group => group.Count > 1 && LeavesTheRecordsOpen(group, named, request.Message)
                    && !(question is not null && HabitNameMatcher.MentionsTitle(question, group[0].Title)))
                .SelectMany(group => group.Select(habit => habit.Id)).Distinct().ToArray();
            if (shared.Length == 0 || shared.All(results.AskNeededRefused.Contains))
                continue;
            results.AskNeededRefused.UnionWith(shared);
            refused.Add(new(change.Id, "arguments", ChangeListCompiler.AskNeeded,
                "Records with one title fit this change and nothing in this response asks which one. When the message, the conversation or the account does not tell them apart, send one ask with about set to the candidates and no change on them. Otherwise send this change again.",
                Candidates: [.. shared.Select(id => id.ToString())]));
        }
        return refused;
    }

    /// <summary>
    /// The change names one record of the set, or several although the message names their title with no word for more than one
    /// record. A change that names no record of the set, or a record that shares its title with no other, leaves nothing open.
    /// </summary>
    private static bool LeavesTheRecordsOpen(IReadOnlyList<Habit> group, HashSet<Guid> named, string message) =>
        group.Count(habit => named.Contains(habit.Id)) switch
        {
            0 => false,
            1 => true,
            _ => HabitNameMatcher.MentionsTitle(message, group[0].Title) && !HabitSetRequestScope.NamesSeveral(message, group[0].Title)
        };

    /// <summary>
    /// The questions of the last assistant message, or <c>null</c> when it asks none. A recorded conversation keeps the model
    /// context as JSON, wrapped under <c>data</c> when the recorder shortened it, so only its <c>assistant_text</c> and the
    /// questions and option labels of its <c>ask</c> blocks count, never a tool payload.
    /// </summary>
    private static string? LastAssistantQuestion(IReadOnlyList<ChatHistoryMessage>? history)
    {
        if (history?.LastOrDefault() is not { Role: "assistant" } last)
            return null;
        if (!last.ServerOwned)
            return last.Content.Contains('?') ? last.Content : null;
        var (text, blocks) = RecordedQuestions(last.Content);
        var questions = string.Join('\n', text.Contains('?') ? blocks.Prepend(text) : blocks);
        return questions.Length == 0 ? null : questions;
    }

    private static (string Text, IReadOnlyList<string> Blocks) RecordedQuestions(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = Unwrapped(document.RootElement);
            var parts = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("assistant_parts", out var response)
                ? Unwrapped(response) : default;
            return (StringProperty(root, "assistant_text") ?? string.Empty, [.. BlockQuestions(parts)]);
        }
        catch (JsonException)
        {
            return (content, []);
        }
    }

    private static JsonElement Unwrapped(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("truncated", out var truncated)
        && truncated.ValueKind == JsonValueKind.True && element.TryGetProperty("data", out var data) ? data : element;

    private static IEnumerable<string> BlockQuestions(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("block", out var block))
                continue;
            if (StringProperty(block, "question") is { Length: > 0 } question)
                yield return question;
            foreach (var label in Items(block, "options").Select(option => StringProperty(option, "label")).OfType<string>())
                yield return label;
            foreach (var item in Items(block, "questions"))
            {
                if (StringProperty(item, "prompt") is { } prompt)
                    yield return prompt;
                foreach (var label in Items(item, "options").Select(option => StringProperty(option, "label")).OfType<string>())
                    yield return label;
            }
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static string? StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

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
        return AskTargets(definition).Any(target => Guid.TryParse(target, out var id) && results.AnsweredTargetIds.Contains(id))
            ? "The person already answered this decision, and the answer covers these records. Do not ask it again, from another side or as a confirmation. Prepare the change for the chosen record with the matching write tool."
            : null;
    }

    private static IEnumerable<string> AskTargets(AiBlockDefinition definition) => definition.Form switch
    {
        AiBlockKinds.Choice => definition.Options.SelectMany(AiChoiceSelection.TargetsOf),
        _ => (definition.Questions ?? []).SelectMany(question => question.Options ?? []).Select(option => option.Id)
    };

    /// <summary>
    /// The refusal, once for each turn, of a question that the turn already answers. A yes or no question asks for the approval
    /// that the preview asks for. A question about records after the person answered the last question by the order of those
    /// records asks that decision again. The same question sent again is issued. Both replies are recorded in
    /// https://github.com/thomasluizon/orbit-tickets/issues/2668
    /// </summary>
    private static (string Code, string Detail)? SettledAskRefusal(AiBlockDefinition definition, JsonElement args,
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (results.SettledAskRefused)
            return null;
        (string, string)? refusal = null;
        if (AsksYesOrNo(definition) && JsonArgumentParser.GetOptionalString(args, "draft_call_id") is null)
            refusal = ("preview_asks_approval",
                "The preview already asks the person to approve. Prepare the change. Send this question again only when you cannot prepare it.");
        else if (request.BlockAnswer is null && LastAssistantQuestion(request.History) is not null
            && AskTargets(definition).ToHashSet(StringComparer.OrdinalIgnoreCase) is var targets
            && results.AllHabits.FirstOrDefault(habit => targets.Contains(habit.Id.ToString())) is { } record
            && HabitSetRequestScope.NamesMembersByOrder(request.Message, record.Title))
            refusal = ("repeated_decision",
                "The person answered your last question and named the records by their order. Prepare the change from that answer. Send this question again only when the answer does not settle the records.");
        results.SettledAskRefused = refusal is not null;
        return refusal;
    }

    private static bool AsksYesOrNo(AiBlockDefinition definition) => definition.Form switch
    {
        AiBlockKinds.Choice => IsYesAndNo(definition.Options.Select(option => option.Label)),
        AiBlockKinds.Question => definition.Questions is [var only]
            && (only.Type == "yesNo" || IsYesAndNo((only.Options ?? []).Select(option => option.Label))),
        _ => false
    };

    private static bool IsYesAndNo(IEnumerable<string> labels) =>
        labels.Select(HabitNameMatcher.Normalize).Order(StringComparer.Ordinal).ToArray() is ["no", "yes"] or ["nao", "sim"];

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
