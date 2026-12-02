using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orbit.Application.Chat.Tools.Implementations;

/// <summary>
/// The one rule that gives the reminder switch of a habit write. Each chat tool that creates or updates a habit
/// uses it, so the MCP tools, the agent operations and the chat agree.
/// </summary>
internal static class ReminderSwitchArguments
{
    /// <summary>
    /// Returns the explicit <c>reminder_enabled</c> value. Without one, returns true when the fields name a
    /// reminder (a repeat reminder or a reminder list that is not empty), and null when they name none.
    /// </summary>
    public static bool? Resolve(JsonElement fields) =>
        JsonArgumentParser.GetOptionalBool(fields, "reminder_enabled")
        ?? (NamesReminder(fields) ? true : null);

    private static bool NamesReminder(JsonElement fields) =>
        RepeatReminderToolArguments.Parse(fields) is not null
        || new[] { "reminder_times", "relative_reminders", "scheduled_reminders" }.Any(name =>
            fields.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0);

    /// <summary>Writes the switch that <see cref="Resolve"/> derives into a habit write, its items and its children, so the approval preview shows what the write stores.</summary>
    public static JsonElement Materialize(string operationId, JsonElement arguments) =>
        operationId is "create_habit" or "create_sub_habit" or "update_habit" or "bulk_create_habits" or "bulk_update_habits"
        && JsonNode.Parse(arguments.GetRawText()) is JsonObject node && AddSwitch(node) ? JsonSerializer.SerializeToElement(node) : arguments;

    private static bool AddSwitch(JsonObject habit)
    {
        var added = habit["reminder_enabled"] is null && Resolve(JsonSerializer.SerializeToElement(habit)) == true;
        if (added) habit["reminder_enabled"] = true;
        return new[] { "habits", "sub_habits", "updates" }.SelectMany(name => habit[name] is JsonArray list ? list.ToArray() : [habit[name]])
            .OfType<JsonObject>().Aggregate(added, (any, child) => AddSwitch(child) | any);
    }
}
