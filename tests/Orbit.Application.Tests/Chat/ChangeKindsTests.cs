using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;

namespace Orbit.Application.Tests.Chat;

public sealed class ChangeKindsTests
{
    private sealed class FakeTool(string name, bool readOnly = false) : IAiTool
    {
        public string Name => name;
        public string Description => name;
        public bool IsReadOnly => readOnly;
        public object GetParameterSchema() => new { type = "object", properties = new { } };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) => Task.FromResult(new ToolResult(true));
    }

    private sealed class McpOnlyTool : IAiTool, IMcpOnlyAiTool
    {
        public string Name => "manage_feature_flags";
        public string Description => Name;
        public object GetParameterSchema() => new { type = "object" };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) => Task.FromResult(new ToolResult(true));
    }

    private static readonly AiToolRegistry Registry = new([
        new FakeTool("bulk_delete_habits"), new FakeTool("bulk_update_habits"), new FakeTool("bulk_log_habits"),
        new FakeTool("bulk_skip_habits"), new FakeTool("bulk_create_habits"), new FakeTool("update_habit"),
        new FakeTool("delete_habit"), new FakeTool("log_habit"), new FakeTool("skip_habit"), new FakeTool("create_habit"),
        new FakeTool("create_sub_habit"), new FakeTool("manage_subscription"), new FakeTool("query_habits", readOnly: true),
        new McpOnlyTool()]);

    [Fact]
    public void Kinds_AreTheChatWriteToolsWithTheSingleFormsMergedIntoTheirBulkForm()
    {
        ChangeKinds.All(Registry).Select(tool => tool.Name).Should().Equal(
            "bulk_create_habits", "bulk_delete_habits", "bulk_log_habits", "bulk_skip_habits", "bulk_update_habits",
            "manage_subscription", "update_habit");
    }

    [Theory]
    [InlineData("delete_habit", "bulk_delete_habits")]
    [InlineData("log_habit", "bulk_log_habits")]
    [InlineData("skip_habit", "bulk_skip_habits")]
    [InlineData("create_habit", "bulk_create_habits")]
    [InlineData("create_sub_habit", "bulk_create_habits")]
    [InlineData("bulk_delete_habits", "bulk_delete_habits")]
    [InlineData("update_habit", "update_habit")]
    [InlineData("manage_subscription", "manage_subscription")]
    public void KindOf_NamesTheBulkFormForASingleForm(string toolName, string kind) =>
        ChangeKinds.KindOf(toolName).Should().Be(kind);

    [Fact]
    public void IsKind_RefusesAReadToolAnMcpOnlyToolAndASingleForm()
    {
        ChangeKinds.IsKind(new FakeTool("query_habits", readOnly: true)).Should().BeFalse();
        ChangeKinds.IsKind(new McpOnlyTool()).Should().BeFalse();
        ChangeKinds.IsKind(new FakeTool("delete_habit")).Should().BeFalse();
        ChangeKinds.IsKind(new FakeTool("bulk_delete_habits")).Should().BeTrue();
    }
}
