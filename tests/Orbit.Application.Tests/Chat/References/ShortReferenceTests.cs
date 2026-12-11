using FluentAssertions;
using Orbit.Application.Chat.References;

namespace Orbit.Application.Tests.Chat.References;

/// <summary>The reference rules of the chat boundary (thomasluizon/orbit-tickets#2154).</summary>
public class ShortReferenceTests
{
    private static readonly ReferenceRecord Water = new(Guid.Parse("dab2ad98-e891-4a8f-a8c6-91d0c3b2a1f4"), "Water");
    private static readonly ReferenceRecord Twin = new(Guid.Parse("dab2ad98-77aa-4b1c-9d2e-3f4a5b6c7d8e"), "Water");
    private static readonly ReferenceRecord Reading = new(Guid.Parse("4c1e7f20-3b5a-4d6c-8e9f-0a1b2c3d4e5f"), "Reading");

    private static string CutShort(Guid id)
    {
        var text = id.ToString();
        return $"{text[..8]}-{text[9..12]}-{text[14..18]}-{text[19..23]}-{text[24..27]}";
    }


    [Fact]
    public void Resolve_Run4CutIdResolvesByItsFirstEightDigits()
    {
        ReferenceCodes.Resolve([Water, Reading], CutShort(Water.Id)).Record.Should().Be(Water);
        ReferenceCodes.Resolve([Water, Reading], "dab2ad98").Record.Should().Be(Water);
    }

    [Fact]
    public void Resolve_CollisionUsesTheNextDigitsAndWithoutThemNamesBoth()
    {
        ReferenceCodes.Resolve([Water, Twin], ReferenceCodes.Hex(Water.Id)[..12]).Record.Should().Be(Water);
        ReferenceCodes.Resolve([Water, Twin], ReferenceCodes.Hex(Twin.Id)[..12]).Record.Should().Be(Twin);
        var unknown = ReferenceCodes.Resolve([Water, Twin, Reading], "dab2ad98");
        unknown.IsResolved.Should().BeFalse();
        unknown.Closest.Take(2).Should().BeEquivalentTo([Water, Twin]);
        ReferenceCodes.Lengths([Water, Twin, Reading]).Should().BeEquivalentTo(new Dictionary<Guid, int>
        {
            [Water.Id] = 12,
            [Twin.Id] = 12,
            [Reading.Id] = 8
        });
    }

    [Fact]
    public void Resolve_FullGuidResolvesOnlyAsItself()
    {
        ReferenceCodes.Resolve([Water], Water.Id.ToString()).Record.Should().Be(Water);
        var foreign = Guid.Parse("dab2ad98-0000-4000-8000-000000000000");
        ReferenceCodes.Resolve([Water], foreign.ToString()).IsResolved.Should().BeFalse("a full GUID of no record of the person never resolves");
    }
}
