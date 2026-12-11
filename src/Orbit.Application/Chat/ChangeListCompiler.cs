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

/// <summary>The result of one change after its write tool ran: the preview that it prepared, or its error.</summary>
public sealed record ChangeResult(string ChangeId, PendingAgentOperation? Preview, ChangeError? Error);

/// <summary>The changes of a list that can run, and the errors that the list holds before any write runs.</summary>
public sealed record ChangeListCheck(IReadOnlyList<AiToolCall> Runnable, IReadOnlyList<ChangeError> Errors);

/// <summary>A compiled change list: the result of each change that ran and the errors of the list.</summary>
public sealed record ChangeListOutcome(IReadOnlyList<ChangeResult> Results, IReadOnlyList<ChangeError> Errors)
{
    public bool IsSuccess => Errors.Count == 0;

    /// <summary>The previews that the list holds: none when the list has an error.</summary>
    public IReadOnlyList<PendingAgentOperation> Previews =>
        IsSuccess ? [.. Results.Where(result => result.Preview is not null).Select(result => result.Preview!)] : [];
}

/// <summary>
/// Compiles the typed change list of one model response as one unit, through the write tools that exist. All atomic
/// changes form one change-set preview, each other change gets its own preview, and one response holds
/// <see cref="MaxPreviews"/> previews at most.
/// </summary>
public sealed class ChangeListCompiler(AiToolRegistry registry)
{
    public const int MaxPreviews = 3;
    public const string UnknownKind = "unknown_kind";
    public const string DuplicateChange = "duplicate_change";
    public const string TooManyPreviews = "too_many_previews";
    public const string InvalidArguments = "invalid_arguments";

    /// <summary>
    /// Checks the list before any write runs. A change of an unknown kind, a change id that repeats and arguments that are
    /// not an object are errors of the list.
    /// </summary>
    public ChangeListCheck Check(IReadOnlyList<ProposedChange> changes)
    {
        var kinds = ChangeKinds.All(registry).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var runnable = new List<AiToolCall>();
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
            else
                runnable.Add(new AiToolCall(change.Kind, change.Id, change.Arguments));
        }
        return new(runnable, errors);
    }

    /// <summary>
    /// Decides the list after its writes ran: the error of each change that failed, and <c>too_many_previews</c> when the
    /// previews of the list need more than <see cref="MaxPreviews"/> cards. Atomic previews share one change-set card.
    /// Older previews do not count.
    /// </summary>
    private async Task<IReadOnlyList<ChangeError>> SettleAsync(Guid userId, IReadOnlyList<ChangeResult> results,
        IPendingAgentOperationStore store, CancellationToken ct)
    {
        var errors = results.Where(result => result.Error is not null).Select(result => result.Error!).ToList();
        if (errors.Count > 0) return errors;
        var atomic = 0;
        var separate = new List<ChangeResult>();
        foreach (var result in results.Where(result => result.Preview is not null))
        {
            var stored = store.GetExecution(userId, result.Preview!.Id);
            if (stored is not null && await AiToolAtomicity.SupportsAsync(registry.GetTool(stored.OperationId), userId, stored.Arguments, ct))
                atomic++;
            else
                separate.Add(result);
        }
        var setCards = atomic >= 2 ? 1 : atomic;
        var cards = setCards + separate.Count;
        if (cards <= MaxPreviews) return [];
        return [new(separate[MaxPreviews - setCards].ChangeId, string.Empty, TooManyPreviews,
            $"One response holds at most {MaxPreviews} previews; this list needs {cards}.")];
    }

    /// <summary>
    /// Compiles one list. <paramref name="dispatch"/> runs once with the write call of each change that can run. A list
    /// with an error returns its errors and no previews.
    /// </summary>
    public async Task<ChangeListOutcome> CompileAsync(Guid userId, IReadOnlyList<ProposedChange> changes,
        Func<IReadOnlyList<AiToolCall>, CancellationToken, Task<IReadOnlyList<ChangeResult>>> dispatch,
        IPendingAgentOperationStore store, CancellationToken ct)
    {
        var check = Check(changes);
        var results = await dispatch(check.Runnable, ct);
        var errors = check.Errors.Concat(await SettleAsync(userId, results, store, ct)).ToArray();
        return new(results, errors);
    }
}
