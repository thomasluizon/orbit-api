using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.References;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The id form of <c>about</c> on the <c>ai_change_plan</c> ask (thomasluizon/orbit-tickets#2611). The reads of the turn show
/// each habit by its short reference, so the model sends that reference in <c>about</c>. The chat boundary resolves it to the
/// full GUID that the record card reads, and the typed error names the form that arrived.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    public async Task ChangePlanAskRecords_ShortReferencesBuildTheCardOfTheirHabits(int length)
    {
        _shortReferences = true;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"],
            (children, _) => children.Select(child => ReferenceCodes.Hex(child.Id)[..length]));

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var definition = run.Issued.Should().ContainSingle().Subject.ReadDefinition();
        definition.Options.Select(option => option.Id).Should().BeEquivalentTo(run.Children.Select(child => child.Id.ToString()));
        run.ToolResults.Should().BeEmpty("a valid ask ends the reply");
    }

    [Fact]
    public async Task ChangePlanAskRecords_GuidsAndShortReferencesMixInOneCard()
    {
        _shortReferences = true;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"],
            (children, _) => [children[0], ReferenceCodes.Hex(children[1].Id)[..8], children[2]]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Issued.Should().ContainSingle().Subject.ReadDefinition().Options.Select(option => option.Id)
            .Should().BeEquivalentTo(run.Children.Select(child => child.Id.ToString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangePlanAskRecords_GuidsBuildTheCardWithShortReferencesOnOrOff(bool shortReferences)
    {
        _shortReferences = shortReferences;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"], (children, _) => children);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("reference")]
    [InlineData("guid")]
    [InlineData("text")]
    public async Task ChangePlanAskRecords_AnUnknownRecordIsTurnedDownWithTheFormThatArrived(string form)
    {
        _shortReferences = true;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"], (children, stranger) =>
        [
            children[0], children[1],
            form switch
            {
                "reference" => "0a1b2c3d",
                "guid" => stranger.Id,
                _ => "Water - 710ml"
            }
        ]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Issued.Should().BeEmpty();
        var failed = run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Subject;
        failed.Error.Should().Be("unknown_record");
        JsonSerializer.Serialize(failed.Payload).Should().Be($$"""{"error":"unknown_record","count":1,"forms":["{{form}}"]}""");
        JsonSerializer.Serialize(failed).Should().NotContain(run.Stranger.Id.ToString());
    }
}
