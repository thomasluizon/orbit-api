using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;
using Xunit;

namespace Orbit.Application.Tests.Chat;

/// <summary>Drives the old path of a turn through its policy (thomasluizon/orbit-tickets#2159).</summary>
public class TurnPolicyTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private static Habit CreateHabit() => Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Water", null, null,
        DueDate: new DateOnly(2026, 11, 18))).Value;

    private static AiToolCall BulkDelete(string id, params Habit[] habits) => new("bulk_delete_habits", id,
        JsonSerializer.SerializeToElement(new { habit_ids = habits.Select(habit => habit.Id) }));

    [Fact]
    public void For_ResolvesThePathFromTheFlagOnce()
    {
        var plan = ProcessUserChatCommandHandler.TurnPolicy.For([FeatureFlagKeys.AiChangePlan]);

        ProcessUserChatCommandHandler.TurnPolicy.For([]).Should().BeSameAs(ProcessUserChatCommandHandler.TurnPolicy.Legacy);
        ProcessUserChatCommandHandler.TurnPolicy.For(["other"]).ChangePlan.Should().BeFalse();
        plan.ChangePlan.Should().BeTrue();
        plan.Should().BeSameAs(ProcessUserChatCommandHandler.TurnPolicy.For(["other", FeatureFlagKeys.AiChangePlan]));
        plan.IsExplicitCreate("Create a habit").Should().BeFalse();
        ProcessUserChatCommandHandler.TurnPolicy.Legacy.IsExplicitCreate("Create a habit").Should().BeTrue();
    }

    /// <summary>The duplicate guard refuses the write to an unread record before the old path builds the scope of the turn.</summary>
    [Fact]
    public void LegacyPolicy_BuildsTheSelectionScopeAfterTheDuplicateGuardRefusedAWrite()
    {
        var habits = Enumerable.Range(0, 3).Select(_ => CreateHabit()).ToArray();
        var refused = BulkDelete("refused", habits[1], habits[2]);
        var partner = BulkDelete("partner", habits[0]);
        var results = new ProcessUserChatCommandHandler.ToolExecutionAccumulator { AllHabits = habits };
        foreach (var read in habits.Take(2))
            results.ReadHabitItems[read.Id.ToString()] = new(read.Id.ToString(), read.Title, null, 0, false, "general");
        var resolved = new Dictionary<string, AiToolCall?> { [refused.Id] = refused, [partner.Id] = partner };
        var outcomes = new Dictionary<string, ProcessUserChatCommandHandler.ToolCallOutcome>();

        var scope = results.Policy.RejectHeldSelections(new(UserId, "delete two of the Water habits"),
            [refused, partner], resolved, results, outcomes);

        results.Policy.Should().BeSameAs(ProcessUserChatCommandHandler.TurnPolicy.Legacy);
        outcomes[refused.Id].FailureKey.Should().Be("unread_duplicate_targets");
        resolved[refused.Id].Should().BeNull();
        scope.TurnWrites.Select(write => write.Id).Should().Equal(partner.Id);
    }

    [Fact]
    public void ResultBoundary_SendsInstructionTextOnTheOldPath()
    {
        var call = new AiToolCall("query_habits", "call-1", JsonSerializer.SerializeToElement(new { }));
        var legacy = ProcessUserChatCommandHandler.TurnPolicy.Legacy;
        var details = new Dictionary<string, object?> { ["limit"] = 3 };
        var payload = new { status = "discarded" };

        var failed = legacy.FailedOutcome(call, "read_call_limit", "Narrow the request.", null, details);
        var typed = ProcessUserChatCommandHandler.TypedToolError(call, "read_call_limit", details);

        failed.ToolResult.Should().Be(new AiToolCallResult(call.Name, call.Id, false, null, null, "Narrow the request."));
        failed.FailureKey.Should().Be("read_call_limit");
        legacy.Instruction("Do it.").Should().Be("Do it.");
        legacy.ForModel(payload).Should().BeSameAs(payload);
        typed.Error.Should().Be("read_call_limit");
        JsonSerializer.Serialize(typed.Payload).Should().Be("""{"error":"read_call_limit","limit":3}""");
    }
}
