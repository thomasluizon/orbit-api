using System.Text.Json;
using FluentAssertions;
using MediatR;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat;

public class CreateHabitToolStartDateTests
{
    private static readonly DateOnly Today = new(2026, 12, 11);

    [Theory]
    [InlineData("""{"title":"Trip","frequency_unit":"OneTime","start_date":"2026-12-17"}""", true)]
    [InlineData("""{"title":"Trip","frequency_unit":"OneTime","start_date":"2026-12-17","due_date":"2026-12-17"}""", true)]
    [InlineData("""{"title":"Trip","frequency_unit":"OneTime","start_date":"2026-12-17","due_date":"2026-12-18"}""", false)]
    [InlineData("""{"title":"Read","frequency_unit":"Day","start_date":"2026-12-17"}""", true)]
    public async Task CheckArguments_StartDateOnOneTimeTask_MeansTheDueDate(string json, bool valid)
    {
        var userId = Guid.NewGuid();
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(userId, Arg.Any<CancellationToken>()).Returns(Today);
        var tool = new CreateHabitTool(dates, Substitute.For<IMediator>());

        var result = await tool.CheckArgumentsAsync(JsonSerializer.SerializeToElement(JsonDocument.Parse(json).RootElement), userId, default);

        result.IsSuccess.Should().Be(valid, result.Error);
        if (!valid)
            result.Error.Should().Contain("startDate").And.Contain("dueDate");
    }
}
