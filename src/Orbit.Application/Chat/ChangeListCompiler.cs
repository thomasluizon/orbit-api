using System.Text.Json;
using System.Text.Json.Serialization;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>One change of the typed change list: its id, its kind and the arguments of that kind.</summary>
public sealed record ProposedChange(string Id, string Kind, JsonElement Arguments);

/// <summary>
/// One typed error of a change list. <see cref="Change"/> is the id of the change, <see cref="Path"/> the argument that
/// the error names, or an empty text when the error names the whole change.
/// </summary>
public sealed record ChangeError(
    [property: JsonPropertyName("change")] string Change,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("allowed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Allowed = null,
    [property: JsonPropertyName("candidates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Candidates = null);

/// <summary>
/// The result of one change after its write tool ran: the preview that it prepared, or its error. A change that the turn
/// merged into another change of the same response prepares no preview of its own and has no error.
/// </summary>
public sealed record ChangeResult(string ChangeId, PendingAgentOperation? Preview, ChangeError? Error);

/// <summary>
/// A preview that an earlier change list of the same turn holds, with the change kind of the write that prepared it.
/// </summary>
public sealed record HeldPreview(string Kind, PendingAgentOperation Preview);

/// <summary>
/// The changes of a list that can run, the changes that wait for the answer of an <c>ask</c> in the same response, and
/// the errors that the list holds before any write runs.
/// </summary>
public sealed record ChangeListCheck(IReadOnlyList<AiToolCall> Runnable, IReadOnlyList<ChangeError> Waiting,
    IReadOnlyList<ChangeError> Errors);

/// <summary>
/// A compiled change list: the result of each change that ran, the errors of the list, and the changes that wait for an
/// answer. A list with an error holds no preview.
/// </summary>
public sealed record ChangeListOutcome(IReadOnlyList<ChangeResult> Results, IReadOnlyList<ChangeError> Errors,
    IReadOnlyList<ChangeError> Waiting)
{
    public bool IsSuccess => Errors.Count == 0;

    /// <summary>The previews that the list holds: none when the list has an error.</summary>
    public IReadOnlyList<PendingAgentOperation> Previews => IsSuccess ? Prepared(Results) : [];

    internal static IReadOnlyList<PendingAgentOperation> Prepared(IEnumerable<ChangeResult> results) =>
        [.. results.Where(result => result.Preview is not null).Select(result => result.Preview!)];
}

/// <summary>
/// Compiles the typed change list of one model response as one unit, through the write tools and the executor that exist.
/// All atomic changes form one change-set preview, each other change gets its own preview, and one response holds
/// <see cref="MaxPreviews"/> previews at most. A record that a change deletes takes no other change, and two edits do not set one field of a record.
/// If one change fails, the list holds nothing and returns every error in one typed list.
/// </summary>
public sealed class ChangeListCompiler(AiToolRegistry registry)
{
    public const int MaxPreviews = 3;
    public const string NotPrepared = "changes_not_prepared";
    public const string UnknownKind = "unknown_kind";
    public const string DuplicateChange = "duplicate_change";
    public const string WaitsForAnswer = "waits_for_answer";
    public const string TooManyPreviews = "too_many_previews";
    public const string MissingField = "missing_field";
    public const string InvalidArguments = "invalid_arguments";
    public const string AskNeeded = "ask_needed";
    public const string RecordInTwoChanges = "record_in_two_changes";

    private static readonly HashSet<string> EditKinds = new(StringComparer.Ordinal)
    {
        "update_habit", "bulk_update_habits", "bulk_update_habit_emojis", "update_goal"
    };

    private sealed record HeldRecord(string Source, string Kind, PendingOperationItem Item)
    {
        public bool Deletes => Item.Fields.Any(change => change.Field == "delete");

        public bool Edits => EditKinds.Contains(ChangeKinds.KindOf(Kind));

        public IEnumerable<string> EditedFields => Item.Fields.Select(change => change.Field)
            .Where(name => name is not ("habit_id" or "goal_id"));
    }

    /// <summary>
    /// Checks the list before any write runs. A change of an unknown kind and a change id that repeats are errors. A
    /// change whose arguments name a record of <paramref name="askRecords"/> waits for the answer: it does not run, and it
    /// is not an error of the list. A change in <paramref name="refused"/> is an error of the list and does not run.
    /// </summary>
    public ChangeListCheck Check(IReadOnlyList<ProposedChange> changes, IReadOnlySet<Guid> askRecords,
        IReadOnlyList<ChangeError>? refused = null)
    {
        var kinds = ChangeKinds.All(registry).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var runnable = new List<AiToolCall>();
        var waiting = new List<ChangeError>();
        var errors = new List<ChangeError>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (string.IsNullOrWhiteSpace(change.Id) || !ids.Add(change.Id))
                errors.Add(new(change.Id, "id", DuplicateChange, "Each change needs its own id."));
            else if (!kinds.Contains(change.Kind))
                errors.Add(new(change.Id, "kind", UnknownKind, $"{change.Kind} is not a change kind.", [.. kinds.Order(StringComparer.Ordinal)]));
            else if (change.Arguments.ValueKind != JsonValueKind.Object)
                errors.Add(new(change.Id, "arguments", InvalidArguments, "The arguments of a change are an object."));
            else if (refused?.FirstOrDefault(error => error.Change == change.Id) is { } refusal)
                errors.Add(refusal);
            else if (RecordIds(change.Arguments).Where(askRecords.Contains).ToArray() is { Length: > 0 } held)
                waiting.Add(new(change.Id, "arguments", WaitsForAnswer, "This change names a record of the question in the same response.",
                    Candidates: [.. held.Select(id => id.ToString())]));
            else
                runnable.Add(new AiToolCall(change.Kind, change.Id, change.Arguments));
        }
        return new(runnable, waiting, errors);
    }

    /// <summary>
    /// Decides the list after its writes ran: the error of each change that failed, then each record that two changes
    /// contradict on, and <c>too_many_previews</c> when the previews of the list need more than
    /// <see cref="MaxPreviews"/> cards. Older previews do not count.
    /// </summary>
    private async Task<IReadOnlyList<ChangeError>> SettleAsync(Guid userId, IReadOnlyList<AiToolCall> changes,
        IReadOnlyList<ChangeResult> results, Func<IReadOnlyList<HeldPreview>>? earlier, IPendingAgentOperationStore store,
        CancellationToken ct)
    {
        var errors = results.Where(result => result.Error is not null).Select(result => result.Error!).ToList();
        if (errors.Count > 0) return errors;
        errors.AddRange(SharedRecordErrors(changes, results, earlier?.Invoke() ?? []));
        if (errors.Count > 0) return errors;
        var atomic = new List<ChangeResult>();
        var separate = new List<ChangeResult>();
        foreach (var result in results.Where(result => result.Preview is not null))
        {
            var stored = store.GetExecution(userId, result.Preview!.Id);
            if (stored is not null && AiToolAtomicity.Supports(registry.GetTool(stored.OperationId), stored.Arguments))
                atomic.Add(result);
            else
                separate.Add(result);
        }
        var cards = (atomic.Count >= 2 ? 1 : atomic.Count) + separate.Count;
        if (cards <= MaxPreviews) return [];
        var beyond = separate.Skip(MaxPreviews - (atomic.Count >= 2 ? 1 : atomic.Count)).First();
        return [new(beyond.ChangeId, string.Empty, TooManyPreviews,
            $"One response holds at most {MaxPreviews} previews; this list needs {cards}.")];
    }

    /// <summary>
    /// One error for each change that contradicts an earlier change of the list, or a preview that an earlier list of the
    /// turn holds, on a record. The records come from the previews, so a change that selects by filter is held too. A
    /// record that one change deletes takes no other change of any kind. Two edits do not set the same field of one record. Two
    /// other actions on one record, such as a rename and a skip, are no contradiction. A write that found an earlier preview
    /// of the turn again does not contradict it.
    /// </summary>
    private static IEnumerable<ChangeError> SharedRecordErrors(IReadOnlyList<AiToolCall> changes,
        IReadOnlyList<ChangeResult> results, IReadOnlyList<HeldPreview> earlier)
    {
        var kinds = changes.ToDictionary(change => change.Id, change => change.Name, StringComparer.Ordinal);
        var listed = results.Where(result => result.Preview is not null).Select(result => result.Preview!.Id).ToHashSet();
        var held = earlier.Where(preview => !listed.Contains(preview.Preview.Id))
            .SelectMany(preview => Records(EarlierSource, preview.Kind, preview.Preview))
            .Concat(results.Where(result => result.Preview is not null)
                .SelectMany(result => Records(result.ChangeId, kinds[result.ChangeId], result.Preview!)));
        return held.GroupBy(entry => entry.Item.EntityId!.Value)
            .SelectMany(record => record.SelectMany((later, index) => record.Take(index)
                .Where(first => Contradict(first, later))
                .Take(1)
                .Select(first => (Later: later.Source, Earlier: first.Source, Record: record.Key))))
            .Where(clash => clash.Later != EarlierSource)
            .GroupBy(clash => (clash.Later, clash.Earlier))
            .Select(pair => new ChangeError(pair.Key.Later, "arguments", RecordInTwoChanges,
                pair.Key.Earlier == EarlierSource
                    ? "A preview of an earlier change list of this request already holds these records. Leave them out of this change, or keep each record in one change only."
                    : $"The change {pair.Key.Earlier} already holds these records. Keep each record in one of the two changes only.",
                Candidates: [.. pair.Select(clash => clash.Record.ToString()).Distinct()]));
    }

    private const string EarlierSource = "";

    private static IEnumerable<HeldRecord> Records(string source, string kind, PendingAgentOperation preview) =>
        (preview.Items ?? []).Where(item => item.EntityId is not null).Select(item => new HeldRecord(source, kind, item));

    private static bool Contradict(HeldRecord first, HeldRecord second) =>
        first.Source != second.Source
        && (first.Deletes || second.Deletes
            || first.Edits && second.Edits && first.EditedFields.Intersect(second.EditedFields).Any());

    /// <summary>
    /// The one compile flow of the chat round and of the pickList answer. <paramref name="dispatch"/> runs once with the
    /// write call of each change that can run. A list with an error holds nothing: <paramref name="withdraw"/> takes back what
    /// the list prepared. A caller with no ledger of the turn leaves it out, and the store withdraws each preview of the list.
    /// <paramref name="earlier"/> reads the previews of the earlier lists of the turn after the writes of this list ran, so a
    /// later list cannot contradict a preview that still waits, and a preview that a write of this list closed is gone.
    /// </summary>
    public async Task<ChangeListOutcome> CompileAsync(Guid userId, IReadOnlyList<ProposedChange> changes, IReadOnlySet<Guid> askRecords,
        Func<IReadOnlyList<AiToolCall>, CancellationToken, Task<IReadOnlyList<ChangeResult>>> dispatch,
        IPendingAgentOperationStore store, CancellationToken ct,
        Action<IReadOnlyList<PendingAgentOperation>>? withdraw = null, IReadOnlyList<ChangeError>? refused = null,
        Func<IReadOnlyList<HeldPreview>>? earlier = null)
    {
        var check = Check(changes, askRecords, refused);
        var results = await dispatch(check.Runnable, ct);
        var errors = check.Errors.Concat(await SettleAsync(userId, check.Runnable, results, earlier, store, ct)).ToArray();
        if (errors.Length == 0)
            return new(results, [], check.Waiting);
        var prepared = ChangeListOutcome.Prepared(results);
        if (withdraw is not null)
            withdraw(prepared);
        else
            foreach (var preview in prepared)
                Withdraw(userId, preview.Id, store);
        return new(results, errors, check.Waiting);
    }

    /// <summary>Withdraws a preview that a failed change list prepared.</summary>
    private static void Withdraw(Guid userId, Guid pendingOperationId, IPendingAgentOperationStore store)
    {
        if (store.GetExecution(userId, pendingOperationId) is { } stored)
            store.Withdraw(userId, pendingOperationId,
                AgentOperationFingerprint.Compute(stored.OperationId, stored.Arguments.GetRawText()));
    }

    /// <summary>
    /// The typed error of a change whose write tool did not prepare a preview, from the result that the executor gave.
    /// </summary>
    public static ChangeError ErrorOf(string changeId, AgentOperationResult? operation, AiToolCallResult toolResult, string? failureKey)
    {
        var message = toolResult.Error ?? operation?.PolicyReason ?? "The change could not be prepared.";
        var code = operation switch
        {
            { ErrorCode: { Length: > 0 } errorCode } => errorCode,
            { Status: AgentOperationStatus.Denied or AgentOperationStatus.UnsupportedByPolicy, PolicyReason: { Length: > 0 } reason } => reason,
            _ => failureKey ?? InvalidArguments
        };
        return new(changeId, string.Empty, code, message);
    }

    /// <summary>The record ids that the arguments of a change or of an <c>ask</c> name, also inside JSON-text values.</summary>
    public static IEnumerable<Guid> RecordIds(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().SelectMany(property => RecordIds(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(RecordIds),
        JsonValueKind.String when value.TryGetGuid(out var id) => [id],
        JsonValueKind.String when value.GetString() is { Length: > 1 } text && text[0] is '{' or '[' => ParsedRecordIds(text),
        _ => []
    };

    private static IEnumerable<Guid> ParsedRecordIds(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return RecordIds(document.RootElement).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
