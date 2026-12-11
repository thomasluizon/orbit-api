using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// The compiler of the typed change list (thomasluizon/orbit-tickets#2160) with no model: each change runs through its
/// write tool call, and each error path gives its typed error.
/// </summary>
public sealed class ChangeListCompilerTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private readonly IPendingAgentOperationStore _store = Substitute.For<IPendingAgentOperationStore>();
    private readonly Dictionary<Guid, PendingAgentOperationExecution> _stored = [];

    public ChangeListCompilerTests() =>
        _store.GetExecution(UserId, Arg.Any<Guid>()).Returns(call => _stored.GetValueOrDefault(call.ArgAt<Guid>(1)));

    private sealed class FakeTool(string name, bool readOnly = false, bool atomic = false) : IAiTool, ITransactionalAiTool
    {
        public string Name => name;
        public string Description => name;
        public bool IsReadOnly => readOnly;
        public object GetParameterSchema() => new { type = "object", properties = new { } };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) => Task.FromResult(new ToolResult(true));
        public bool SupportsAtomicExecution(JsonElement arguments) => atomic;
    }

    private sealed class ExternalTool(string name) : IAiTool
    {
        public string Name => name;
        public string Description => name;
        public object GetParameterSchema() => new { type = "object", properties = new { } };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) => Task.FromResult(new ToolResult(true));
    }

    private static readonly AiToolRegistry Registry = new([
        new FakeTool("bulk_delete_habits", atomic: true), new FakeTool("bulk_update_habits", atomic: true),
        new FakeTool("delete_habit"), new FakeTool("bulk_log_habits"), new FakeTool("bulk_create_habits"),
        new FakeTool("query_habits", readOnly: true), new ExternalTool("manage_subscription")]);

    private static ProposedChange Change(string id, string kind, object? arguments = null) =>
        new(id, kind, JsonSerializer.SerializeToElement(arguments ?? new { }));

    private PendingAgentOperation Prepare(string operation, JsonElement arguments)
    {
        var pending = new PendingAgentOperation(Guid.NewGuid(), operation, operation, operation, AgentRiskClass.Low,
            AgentConfirmationRequirement.FreshConfirmation, DateTime.UtcNow.AddMinutes(10),
            Items: [new PendingOperationItem("0", Guid.NewGuid(), "Water", [], "state")], PreviewFingerprint: "preview");
        _stored[pending.Id] = new PendingAgentOperationExecution(pending.Id, operation, operation, arguments,
            AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation, "preview");
        return pending;
    }

    private Func<IReadOnlyList<AiToolCall>, CancellationToken, Task<IReadOnlyList<ChangeResult>>> Prepares(List<AiToolCall> dispatched) =>
        (calls, _) =>
        {
            dispatched.AddRange(calls);
            return Task.FromResult<IReadOnlyList<ChangeResult>>(
                [.. calls.Select(call => new ChangeResult(call.Id, Prepare(call.Name, call.Args), null))]);
        };

    [Theory]
    [InlineData("bulk_delete_habits", """{"habit_ids":["a"]}""")]
    [InlineData("bulk_update_habits", """{"filter":{"habit_ids":["a"]},"updates":{"title":"Water"}}""")]
    [InlineData("bulk_log_habits", """{"habit_ids":["a"],"date":"2026-04-03"}""")]
    [InlineData("bulk_create_habits", """{"habits":[{"title":"Walk"},{"title":"Run"}]}""")]
    [InlineData("manage_subscription", """{"action":"cancel"}""")]
    public async Task EachKind_RunsItsWriteToolWithItsArgumentsAndGivesItsPreview(string kind, string arguments)
    {
        var dispatched = new List<AiToolCall>();
        var change = new ProposedChange("one", kind, JsonDocument.Parse(arguments).RootElement);

        var outcome = await new ChangeListCompiler(Registry).CompileAsync(UserId, [change], Prepares(dispatched), _store, default);

        outcome.IsSuccess.Should().BeTrue();
        var call = dispatched.Should().ContainSingle().Subject;
        call.Name.Should().Be(kind);
        call.Id.Should().Be("one");
        call.Args.GetRawText().Should().Be(change.Arguments.GetRawText());
        outcome.Previews.Should().ContainSingle().Which.CapabilityId.Should().Be(kind);
    }

    [Fact]
    public void Check_GivesUnknownKindDuplicateChangeAndInvalidArgumentsBeforeAnyWrite()
    {
        var check = new ChangeListCompiler(Registry).Check([
            Change("a", "delete_habit"), Change("b", "bulk_delete_habits"), Change("b", "bulk_update_habits"),
            new ProposedChange("c", "bulk_log_habits", JsonSerializer.SerializeToElement("text")), Change("d", "query_habits")]);

        check.Runnable.Select(call => call.Id).Should().Equal("b");
        check.Errors.Select(error => (error.Change, error.Path, error.Code)).Should().Equal(
            ("a", "kind", ChangeListCompiler.UnknownKind), ("b", "id", ChangeListCompiler.DuplicateChange),
            ("c", "arguments", ChangeListCompiler.InvalidArguments), ("d", "kind", ChangeListCompiler.UnknownKind));
        check.Errors[0].Allowed.Should().Equal(
            "bulk_create_habits", "bulk_delete_habits", "bulk_log_habits", "bulk_update_habits", "manage_subscription");
    }

    [Fact]
    public async Task AListWithACheckErrorStillGivesNoPreview()
    {
        var outcome = await new ChangeListCompiler(Registry).CompileAsync(UserId,
            [Change("a", "bulk_delete_habits"), Change("b", "delete_habit")], Prepares([]), _store, default);

        outcome.IsSuccess.Should().BeFalse();
        outcome.Previews.Should().BeEmpty();
        outcome.Errors.Should().ContainSingle().Which.Change.Should().Be("b");
    }

    [Fact]
    public async Task AnExternalChangeBesideTwoAtomicChangesGetsItsOwnPreview()
    {
        var outcome = await new ChangeListCompiler(Registry).CompileAsync(UserId,
            [Change("a", "bulk_delete_habits"), Change("b", "bulk_update_habits"), Change("c", "manage_subscription")],
            Prepares([]), _store, default);

        outcome.IsSuccess.Should().BeTrue();
        outcome.Previews.Should().HaveCount(3);
    }

    [Theory]
    [InlineData(4, 0, true)]
    [InlineData(3, 0, false)]
    [InlineData(2, 5, false)]
    [InlineData(3, 5, true)]
    [InlineData(3, 1, true)]
    [InlineData(2, 1, false)]
    public async Task APreviewBeyondTheThirdReturnsTooManyPreviews(int separate, int atomic, bool tooMany)
    {
        var changes = Enumerable.Range(0, separate).Select(index => Change("s" + index, "manage_subscription"))
            .Concat(Enumerable.Range(0, atomic).Select(index => Change("a" + index, index % 2 == 0 ? "bulk_delete_habits" : "bulk_update_habits")))
            .ToArray();

        var outcome = await new ChangeListCompiler(Registry).CompileAsync(UserId, changes, Prepares([]), _store, default);

        if (tooMany)
        {
            outcome.Errors.Should().ContainSingle().Which.Code.Should().Be(ChangeListCompiler.TooManyPreviews);
            outcome.Previews.Should().BeEmpty();
        }
        else
            outcome.Previews.Should().HaveCount(separate + atomic);
    }
}
