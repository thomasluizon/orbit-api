using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed class ParentResolutionOfferTests
{
    private static readonly Guid RootId = Guid.NewGuid(), ParentId = Guid.NewGuid(), FirstId = Guid.NewGuid(), SecondId = Guid.NewGuid(), ExtraId = Guid.NewGuid();
    private static readonly DateOnly Day = new(2026, 11, 30);
    private static ParentResolutionHabit Item(Guid id, Guid? parent, bool bad, bool general, bool due, string state) =>
        new(id, parent, id == ParentId ? (bad ? "Bad Habits" : "Morning routine") : "Item", bad, general, due, state == "completed", state == "log", state == "skip");

    public static TheoryData<bool, bool, string, string, bool?> MatrixCases => new()
    {
        { false, false, "log", "log", false }, { false, false, "log", "skip", false }, { false, false, "skip", "log", false }, { false, false, "skip", "skip", true },
        { false, true, "log", "skip", false }, { true, false, "log", "log", false }, { true, false, "log", "skip", false }, { true, false, "skip", "log", false },
        { true, false, "skip", "skip", true }, { true, true, "log", "log", false }, { false, false, "log", "open", null }, { true, false, "log", "open", null }
    };

    public static TheoryData<string, bool, bool, string, string> CopyCases => new()
    {
        { "en", false, false, "Log Morning routine too", "Log Morning routine for 11/30/2026." }, { "pt-BR", false, false, "Registrar Morning routine também", "Registre Morning routine em 30/11/2026." },
        { "en", true, false, "Log a slip on Bad Habits too", "Log a slip on Bad Habits for 11/30/2026." }, { "pt-BR", true, false, "Registrar deslize em Bad Habits também", "Registre um deslize em Bad Habits em 30/11/2026." },
        { "en", false, true, "Skip Morning routine too", "Skip Morning routine on 11/30/2026." }, { "pt-BR", false, true, "Pular Morning routine também", "Pule Morning routine em 30/11/2026." }
    };

    [Fact]
    public void Decide_IgnoresCompletedSiblingOutsideTheDate()
    {
        ParentResolutionOffer.Decide([Item(ParentId, null, false, false, true, "open"), Item(FirstId, ParentId, false, false, true, "skip"), Item(SecondId, ParentId, false, false, false, "completed")], ParentId).Should().Be(new ParentResolution(ParentId, "Morning routine", false, true));
        ParentResolutionOffer.Decide([Item(ParentId, null, true, false, true, "open"), Item(FirstId, ParentId, true, false, true, "skip"), Item(SecondId, ParentId, true, false, false, "completed")], ParentId).Should().Be(new ParentResolution(ParentId, "Bad Habits", true, true));
        ParentResolutionOffer.Decide([Item(ParentId, null, true, false, true, "open"), Item(FirstId, ParentId, true, false, true, "log"), Item(SecondId, ParentId, false, false, false, "completed")], ParentId).Should().Be(new ParentResolution(ParentId, "Bad Habits", true, false));
    }

    [Theory, MemberData(nameof(MatrixCases))]
    public void Decide_FollowsTheAppParentPromptMatrix(bool bad, bool general, string first, string second, bool? isSkip) =>
        (ParentResolutionOffer.Decide([Item(ParentId, null, bad, general, !general, "open"), Item(FirstId, ParentId, bad, general, !general, first), Item(SecondId, ParentId, bad, general, !general, second)], ParentId)?.IsSkip).Should().Be(isSkip);

    [Fact]
    public void Nearest_HandlesMixedChildrenUnscheduledBadSiblingResolvedParentAndNestedAncestors()
    {
        ParentResolutionOffer.Nearest([Item(ParentId, null, false, false, true, "open"), Item(FirstId, ParentId, false, false, true, "log"), Item(SecondId, ParentId, true, false, true, "open")], FirstId).Should().Be(new ParentResolution(ParentId, "Morning routine", false, false));
        ParentResolutionOffer.Nearest([Item(ParentId, null, true, false, true, "open"), Item(FirstId, ParentId, true, false, true, "log"), Item(SecondId, ParentId, false, false, true, "log")], FirstId).Should().BeNull();
        ParentResolutionOffer.Nearest([Item(ParentId, null, true, false, true, "open"), Item(FirstId, ParentId, true, false, true, "log"), Item(SecondId, ParentId, true, false, true, "log"), Item(ExtraId, ParentId, true, false, false, "open")], SecondId).Should().Be(new ParentResolution(ParentId, "Bad Habits", true, false));
        ParentResolutionOffer.Decide([Item(ParentId, null, false, false, true, "log"), Item(FirstId, ParentId, false, false, true, "log")], ParentId).Should().BeNull();
        ParentResolutionOffer.Decide([Item(ParentId, null, false, false, false, "open"), Item(FirstId, ParentId, false, false, true, "log")], ParentId).Should().BeNull();
        ParentResolutionOffer.Nearest([Item(RootId, null, false, false, true, "open"), Item(ExtraId, RootId, false, false, true, "log"), Item(ParentId, RootId, false, false, true, "open"), Item(FirstId, ParentId, false, false, true, "log")], FirstId)!.ParentId.Should().Be(ParentId);
        ParentResolutionOffer.Nearest([Item(RootId, null, false, false, true, "open"), Item(ExtraId, RootId, false, false, true, "log"), Item(ParentId, RootId, false, false, true, "log"), Item(FirstId, ParentId, false, false, true, "log")], FirstId)!.ParentId.Should().Be(RootId);
    }

    [Theory, MemberData(nameof(CopyCases))]
    public void Offer_LocalizesCopyAndNeverCallsABadParentComplete(string locale, bool bad, bool skip, string label, string prompt)
    {
        var fact = ParentResolutionOffer.Offer(new(ParentId, bad ? "Bad Habits" : "Morning routine", bad, skip), Day, Day, locale);
        fact.Action.Should().Be(new AiNextAction($"parent:{ParentId}:2026-11-30", "preparePreview", label, Prompt: prompt, EntityId: ParentId, Date: Day));
        fact.SourceKind.Should().Be("parentResolution");
        if (bad) (fact.Action.Label + fact.Action.Prompt).ToLowerInvariant().Should().NotContainAny("complete", "concluído", "concluido");
    }
}
