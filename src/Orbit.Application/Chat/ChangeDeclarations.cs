using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// The model-facing declarations of the typed change list and the reader of the change list in a model response.
/// </summary>
public static class ChangeDeclarations
{
    /// <summary>The name of the retired list tool. No declaration uses it; a test pins that no catalog holds it.</summary>
    public const string WrapperName = "propose_changes";
    public const string PlanTitleArgument = "plan_title";
    public const string ChangesArgument = "changes";

    private const string PlanTitleDescription = "A title of at most 40 characters for the plan of this request, in the person's language, when the request holds two or more changes. Null for one change.";

    private const string SharedInstruction = "The server prepares every change of one response as one unit and saves nothing before the person's approval. "
        + "When a change has an error, the server prepares nothing and returns the error list: each error names the change id, the argument path, a code, a message and, where the server knows them, the allowed values or the candidate records. Correct every listed error and send the whole change list again once. "
        + "A change that names a record of an ask in the same response waits for the answer and returns waits_for_answer; send it again after the answer. "
        + "One response holds at most 3 previews: all changes that can share one preview count as one. "
        + "Each change kind covers one record or many: use one change with habit_ids or a filter for the same action on several habits. A skip uses bulk_skip_habits, never a log. "
        + "When a create change returns missing_field, ask for that field with draft_call_id set to the change id and missing_field set to the error path. "
        + "If a change returns HABIT_LIMIT_REACHED, explain the returned limit in the person's language. It applies to every plan; do not propose upgrading, deleting data or bypassing it. "
        + "Corrections to an earlier preview still use revise_pending_changes and preserve all unrelated fields and items.";

    /// <summary>The prompt instruction of the change kinds, in place of <c>present_plan</c> and the write directive of the old path.</summary>
    public static string Instruction() => "Send every account change of the request in one response: one call of its kind for each change. "
        + $"When the response holds two or more changes, set {PlanTitleArgument} on one of them. Set {TerminalWriteDirective.CompleteArgument} to true on every change of a response that covers the entire request, and false when a read or a dependent change is still needed. "
        + SharedInstruction;

    /// <summary>The <c>plan_title</c> argument that each declaration of a change adds.</summary>
    public static JsonObject PlanTitleSchema() => new()
    {
        ["type"] = "string",
        ["description"] = PlanTitleDescription
    };

    /// <summary>Adds <c>plan_title</c> to the schema of one change kind.</summary>
    public static object WithPlanTitle(object schema)
    {
        var root = JsonSerializer.SerializeToNode(schema)!.AsObject();
        root["properties"] ??= new JsonObject();
        root["properties"]!.AsObject()[PlanTitleArgument] = PlanTitleSchema();
        ChatToolControlOrder.Apply(root);
        return root;
    }

    /// <summary>True when <paramref name="call"/> is a call of a change kind.</summary>
    public static bool IsChangeCall(AiToolCall call, AiToolRegistry registry) =>
        registry.GetTool(call.Name) is { } tool && ChangeKinds.IsKind(tool);

    /// <summary>The change of one change call: a kind call is one change with the id of the call.</summary>
    public static IReadOnlyList<ProposedChange> Read(AiToolCall call) =>
        [new ProposedChange(call.Id, call.Name, Without(call.Args, PlanTitleArgument))];

    /// <summary>The change of one change call. The shape has one value left; the follow-up part removes this overload.</summary>
    public static IReadOnlyList<ProposedChange> Read(AiToolCall call, ChangeDeclarationShape shape) => Read(call);

    /// <summary>The first plan title of the change calls of one response.</summary>
    public static string? PlanTitle(IEnumerable<AiToolCall> calls) => calls
        .Select(call => call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty(PlanTitleArgument, out var title)
            && title.ValueKind == JsonValueKind.String ? title.GetString()?.Trim() : null)
        .FirstOrDefault(title => !string.IsNullOrWhiteSpace(title));

    private static JsonElement Without(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(property, out _)) return args;
        var node = JsonNode.Parse(args.GetRawText())!.AsObject();
        node.Remove(property);
        return JsonSerializer.SerializeToElement(node);
    }
}
