using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Services;

public sealed partial class FirstTryPreviewTests
{
    [Fact]
    public async Task SingleOperationStaleAtExecute_Returns409WithoutARecordAndARefreshApproves()
    {
        var habit = AddHabit("Read");
        var preview = Pending(await _executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, "update_habit",
            JsonSerializer.SerializeToElement(new { habit_id = habit.Id, title = "Read daily" }),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, IncludeChangePreview: true, ClientContext: PlainClient)));
        _executor.BeforeNextExecute = async () => await _factory.Context.Habits.Where(item => item.Id == habit.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Title, "Read books"));

        var stale = await ApproveAsync(preview.Id, PlainClient);

        StalePreview(stale);
        (await _factory.Context.PendingAgentOperations.AsNoTracking().SingleAsync(item => item.Id == preview.Id))
            .ExecutionJson.Should().BeNull("a stale approval records no execution");
        await _plans.DidNotReceiveWithAnyArgs().ChangeAsync(default, default, default!, default);
        (await _revisions.RefreshAsync(_userId, preview.Id, default, PlainClient)).IsSuccess.Should().BeTrue();
        Succeeded(await ApproveAsync(preview.Id, PlainClient));
        (await _factory.Context.Habits.AsNoTracking().SingleAsync()).Title.Should().Be("Read daily");
    }

    [Fact]
    public async Task ChangeSetMemberStaleAtExecute_Returns409WithoutARecordAndARefreshApproves()
    {
        var existing = AddHabit("Read");
        var preview = await BindChangeSetAsync(existing.Id);
        _executor.BeforeNextExecute = async () => await _factory.Context.Habits.Where(item => item.Id == existing.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Title, "Read books"));

        var stale = await ApproveAsync(preview.Id, PlainClient);

        StalePreview(stale);
        (await _factory.Context.PendingAgentOperations.AsNoTracking().SingleAsync(item => item.Id == preview.Id))
            .ExecutionJson.Should().BeNull();
        await _plans.DidNotReceiveWithAnyArgs().ChangeAsync(default, default, default!, default);
        (await _revisions.RefreshAsync(_userId, preview.Id, default, PlainClient)).IsSuccess.Should().BeTrue();
        Succeeded(await ApproveAsync(preview.Id, PlainClient));
        (await _factory.Context.Habits.AsNoTracking().CountAsync()).Should().Be(2);
    }
}
