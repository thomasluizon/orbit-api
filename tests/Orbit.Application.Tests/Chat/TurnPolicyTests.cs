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

/// <summary>Drives each path of a turn through its policy (thomasluizon/orbit-tickets#2159).</summary>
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
    public void ChangePlanPolicy_RunsNoDuplicateGuardAndKeepsEveryWriteInTheScope()
    {
        var habits = Enumerable.Range(0, 3).Select(_ => CreateHabit()).ToArray();
        var first = BulkDelete("first", habits[1], habits[2]);
        var second = BulkDelete("second", habits[0]);
        var results = new ProcessUserChatCommandHandler.ToolExecutionAccumulator
        {
            AllHabits = habits,
            Policy = ProcessUserChatCommandHandler.TurnPolicy.For([FeatureFlagKeys.AiChangePlan])
        };
        results.ReadHabitItems[habits[0].Id.ToString()] = new(habits[0].Id.ToString(), habits[0].Title, null, 0, false, "general");
        var resolved = new Dictionary<string, AiToolCall?> { [first.Id] = first, [second.Id] = second };
        var outcomes = new Dictionary<string, ProcessUserChatCommandHandler.ToolCallOutcome>();

        var scope = results.Policy.RejectHeldSelections(new(UserId, "delete two of the Water habits"),
            [first, second], resolved, results, outcomes);

        outcomes.Should().BeEmpty();
        resolved.Values.Should().OnlyContain(call => call != null);
        scope.TurnWrites.Select(write => write.Id).Should().BeEquivalentTo([first.Id, second.Id]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadSelection_IsRecordedAndHoldsAWriteOnlyOffTheFlag(bool changePlan)
    {
        var habit = CreateHabit();
        HabitListCardItem item = new(habit.Id.ToString(), habit.Title, null, 0, false, "general");
        var selection = new HabitSelectionCandidates(null, [item], true);
        var policy = ProcessUserChatCommandHandler.TurnPolicy.For(changePlan ? [FeatureFlagKeys.AiChangePlan] : []);
        var results = new ProcessUserChatCommandHandler.ToolExecutionAccumulator { AllHabits = [habit], Policy = policy };
        var write = BulkDelete("write", habit);
        var read = new AgentOperationResult("query_habits", "query_habits", AgentRiskClass.Low, AgentConfirmationRequirement.None,
            AgentOperationStatus.Succeeded, Payload: new HabitListCard("all", [item]) { Selection = selection });

        policy.RecordReadSelection(new(new("query_habits", "read", true, null, null, null), null, read, null, null), results);

        results.PendingSelection.Should().Be(changePlan ? null : selection);
        results.PendingSelection = selection;
        policy.HoldsUnansweredSelection(write, write, results, new("delete it", [write]), []).Should().Be(!changePlan);
    }

    [Fact]
    public void ResultBoundary_SendsInstructionTextOnTheOldPathAndATypedErrorOnTheFlagPath()
    {
        var call = new AiToolCall("query_habits", "call-1", JsonSerializer.SerializeToElement(new { }));
        var legacy = ProcessUserChatCommandHandler.TurnPolicy.Legacy;
        var plan = ProcessUserChatCommandHandler.TurnPolicy.For([FeatureFlagKeys.AiChangePlan]);
        var details = new Dictionary<string, object?> { ["limit"] = 3 };
        var payload = new { status = "discarded" };

        var old = legacy.FailedOutcome(call, "read_call_limit", "Narrow the request.", null, details);
        var typed = plan.FailedOutcome(call, "read_call_limit", "Narrow the request.", null, details);

        old.ToolResult.Should().Be(new AiToolCallResult(call.Name, call.Id, false, null, null, "Narrow the request."));
        old.FailureKey.Should().Be("read_call_limit");
        typed.ToolResult.Error.Should().Be("read_call_limit");
        JsonSerializer.Serialize(typed.ToolResult.Payload).Should().Be("""{"error":"read_call_limit","limit":3}""");
        typed.FailureKey.Should().Be("read_call_limit");
        legacy.Instruction("Do it.").Should().Be("Do it.");
        plan.Instruction("Do it.").Should().BeNull();
        legacy.ForModel(payload).Should().BeSameAs(payload);
        plan.ForModel(payload).Should().BeSameAs(payload);
    }

    /// <summary>
    /// Each fork of the path is a member of the policy. Until the change list path has its own members, both policies
    /// give the result that the old path gives.
    /// </summary>
    [Fact]
    public void PathMembers_DifferByPolicyOnly()
    {
        var policies = new[]
        {
            ProcessUserChatCommandHandler.TurnPolicy.Legacy,
            ProcessUserChatCommandHandler.TurnPolicy.For([FeatureFlagKeys.AiChangePlan])
        };

        foreach (var policy in policies)
        {
            policy.DefersCreationBesideRead.Should().BeTrue();
            policy.WithTerminalDirective("system").Should().StartWith("system").And.EndWith(TerminalWriteDirective.Instruction);
        }
    }
}
