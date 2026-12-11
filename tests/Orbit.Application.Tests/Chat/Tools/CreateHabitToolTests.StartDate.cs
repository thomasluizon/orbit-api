using System.Text.Json;
using FluentAssertions;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat.Tools;

public partial class CreateHabitToolTests
{
    [Theory]
    [InlineData("""{"title":"Trip","frequency_unit":"OneTime","start_date":"2026-12-17"}""", true)]
    [InlineData("""{"title":"Trip","frequency_unit":"OneTime","start_date":"2026-12-17","due_date":"2026-12-17"}""", true)]
    [InlineData("""{"title":"Trip","frequency_unit":"OneTime","start_date":"2026-12-17","due_date":"2026-12-18"}""", false)]
    [InlineData("""{"title":"Read","frequency_unit":"Day","start_date":"2026-12-17"}""", true)]
    public async Task CheckArguments_StartDateOnOneTimeTask_MeansTheDueDate(string json, bool valid)
    {
        using var args = JsonDocument.Parse(json);

        var result = await _tool.CheckArgumentsAsync(args.RootElement, UserId, CancellationToken.None);

        result.IsSuccess.Should().Be(valid, result.Error);
        if (!valid)
            result.Error.Should().Contain("startDate").And.Contain("dueDate");
    }

    [Fact]
    public async Task Execute_StartDateOnOneTimeTask_SavesItAsTheDueDate()
    {
        var result = await Execute("""{"title":"Trip","frequency_unit":"OneTime","start_date":"2026-12-17"}""");

        result.Success.Should().BeTrue(result.Error);
        var habit = AddedHabits().Should().ContainSingle().Subject;
        habit.Schedule.Should().Be(HabitSchedule.OneTime);
        habit.NextDueDate.Should().Be(new DateOnly(2026, 12, 17));
    }
}
