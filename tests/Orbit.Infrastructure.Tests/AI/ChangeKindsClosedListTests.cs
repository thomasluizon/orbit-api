using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;

namespace Orbit.Infrastructure.Tests.AI;

public sealed class ChangeKindsClosedListTests
{
    private static readonly string[] Kinds =
    [
        "assign_tags", "bulk_create_habits", "bulk_delete_habits", "bulk_log_habits", "bulk_reschedule_habits",
        "bulk_skip_habits", "bulk_update_habit_emojis", "bulk_update_habits", "create_checklist_template", "create_goal",
        "create_tag", "delete_checklist_template", "delete_goal", "delete_notifications", "delete_tag", "duplicate_habit",
        "get_referral_code", "link_goals_to_habit", "link_habits_to_goal", "manage_account", "manage_api_keys",
        "manage_calendar_sync", "manage_subscription", "move_habit", "move_habit_parent", "reorder_goals", "reorder_habits",
        "send_support_request", "set_ai_summary", "set_proactive_astra", "undo_skip_habit", "unlog_habit",
        "update_checklist", "update_checklist_template", "update_goal", "update_goal_progress", "update_goal_status",
        "update_habit", "update_notifications", "update_profile_preferences", "update_tag"
    ];

    [Fact]
    public void TheChangeKinds_AreAClosedList() =>
        ChangeKinds.All(new AiToolRegistry(StrictChatToolSchemaTests.AllTools())).Select(tool => tool.Name).Should().Equal(Kinds);
}
