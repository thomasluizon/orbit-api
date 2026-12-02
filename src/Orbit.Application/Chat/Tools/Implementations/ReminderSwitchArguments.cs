using System.Text.Json;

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
}
