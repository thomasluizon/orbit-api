using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orbit.Application.Chat;

/// <summary>
/// The model-facing declarations of the typed change list on the <c>ai_change_plan</c> path, in the kinds shape: one
/// tool for each change kind, and the calls of one response form its change list.
/// </summary>
public static class ChangeDeclarations
{
    public const string PlanTitleArgument = "plan_title";

    private const string PlanTitleDescription = "A title of at most 40 characters for the plan of this request, in the person's language, when the request holds two or more changes. Null for one change.";

    /// <summary>The prompt instruction of the kinds shape, in place of <c>present_plan</c> and the write directive of the old path.</summary>
    public const string Instruction = "Send every account change of the request in one response: one call of its kind for each change. "
        + $"When the response holds two or more changes, set {PlanTitleArgument} on one of them. Set {TerminalWriteDirective.CompleteArgument} to true on every change of a response that covers the entire request, and false when a read or a dependent change is still needed. "
        + "The server prepares every change of one response as one unit and saves nothing before the person's approval. "
        + "When a change has an error, the server prepares nothing and returns the error list: each error names the change id, the argument path, a code, a message and, where the server knows them, the allowed values or the candidate records. Correct every listed error and send the whole change list again once. "
        + "A change that names a record of an ask in the same response waits for the answer and returns waits_for_answer; send it again after the answer. "
        + "One response holds at most 3 previews: all changes that can share one preview count as one. "
        + "Each change kind covers one record or many: use one change with habit_ids or a filter for the same action on several habits. A skip uses bulk_skip_habits, never a log. "
        + "When a create change returns missing_field, ask for that field with draft_call_id set to the change id and missing_field set to the error path. "
        + "If a change returns HABIT_LIMIT_REACHED, explain the returned limit in the person's language. It applies to every plan; do not propose upgrading, deleting data or bypassing it. "
        + "Corrections to an earlier preview still use revise_pending_changes and preserve all unrelated fields and items.";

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
}
