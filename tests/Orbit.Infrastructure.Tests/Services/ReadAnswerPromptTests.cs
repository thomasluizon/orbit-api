using FluentAssertions;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>A read request is answered before any question (thomasluizon/orbit-tickets#2669).</summary>
public class ReadAnswerPromptTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortPrompt_AnswersAReadRequestBeforeAnyQuestion(bool composition)
    {
        var prompt = new SystemPromptBuilder().BuildStatic(
            new PromptBuildRequest([], BlockFirstComposition: composition, ChangePlan: true));

        prompt.Should().Contain(
            "A read request never needs a question. Call the read tool and answer first; "
            + "never ask which habits to show or whether to include completed ones: a day's list includes them.");
    }
}
