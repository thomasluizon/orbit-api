using System.Globalization;
using Orbit.Application.Common;
using Orbit.Domain.Models;
using static Orbit.Application.Chat.ProactiveOfferActionKinds;

namespace Orbit.Application.Chat;

/// <summary>What the person did to a habit for one date. Both fields are false for an open habit.</summary>
public sealed record ParentResolutionHabit(Guid Id, Guid? ParentId, string Title, bool IsBad, bool IsGeneral,
    bool DueOrOverdue, bool IsCompleted, bool Logged, bool Skipped)
{
    public bool Resolved => IsCompleted || Logged || Skipped;
}

public sealed record ParentResolution(Guid ParentId, string Title, bool IsBad, bool IsSkip);

/// <summary>
/// The parent prompt of the app, as the server decides it. It follows <c>computeParentPromptProgress</c> and
/// <c>computeParentSettlementDecision</c> in <c>orbit-ui-mobile/packages/shared/src/utils/habit-list-progress.ts</c>.
/// </summary>
public static class ParentResolutionOffer
{
    public const string SourceKind = "parentResolution";

    private sealed record Progress(int Done, int Total, int Logged, int Slipped)
    {
        public Progress Add(Progress other) => new(Done + other.Done, Total + other.Total, Logged + other.Logged, Slipped + other.Slipped);
    }

    /// <summary>The nearest ancestor of <paramref name="habitId"/> that is ready to resolve, or null.</summary>
    public static ParentResolution? Nearest(IReadOnlyList<ParentResolutionHabit> habits, Guid habitId)
    {
        var byId = habits.ToDictionary(habit => habit.Id);
        var visited = new HashSet<Guid> { habitId };
        while (byId.GetValueOrDefault(habitId) is { ParentId: { } parentId } && visited.Add(parentId))
        {
            if (Decide(habits, parentId) is { } ready) return ready;
            habitId = parentId;
        }
        return null;
    }

    public static ParentResolution? Decide(IReadOnlyList<ParentResolutionHabit> habits, Guid parentId)
    {
        var parent = habits.SingleOrDefault(habit => habit.Id == parentId);
        if (parent is null || !(parent.IsGeneral || parent.DueOrOverdue) || parent.Resolved) return null;
        var children = habits.Where(habit => habit.ParentId is not null).ToLookup(habit => habit.ParentId!.Value);
        var progress = Descend(children, parentId, parent.IsBad, [parentId]);
        if (progress.Total == 0 || progress.Done < progress.Total || parent.IsBad && progress.Logged != progress.Slipped) return null;
        return new ParentResolution(parent.Id, parent.Title, parent.IsBad, IsSkip: progress.Logged == 0);
    }

    private static Progress Descend(ILookup<Guid, ParentResolutionHabit> children, Guid parentId, bool parentIsBad, HashSet<Guid> path)
    {
        var total = new Progress(0, 0, 0, 0);
        foreach (var child in children[parentId])
        {
            if (child.IsBad && !parentIsBad || !path.Add(child.Id)) continue;
            var counts = child.IsGeneral || child.DueOrOverdue || child.Logged || child.Skipped;
            var skipped = child.Skipped && !child.Logged;
            if (counts)
                total = total.Add(new Progress(child.Resolved ? 1 : 0, 1, child.Resolved && !skipped ? 1 : 0,
                    child.Resolved && !skipped && child.IsBad ? 1 : 0));
            total = total.Add(Descend(children, child.Id, parentIsBad, path));
            path.Remove(child.Id);
        }
        return total;
    }

    public static string Key(Guid parentId, DateOnly date) =>
        $"parent:{parentId}:{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    public static AiOfferFact Offer(ParentResolution parent, DateOnly date, DateOnly today, string? language)
    {
        var pt = LocaleHelper.IsPortuguese(language);
        var key = Key(parent.ParentId, date);
        var us = date.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
        var br = date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        var (label, prompt) = (parent.IsSkip, parent.IsBad, pt) switch
        {
            (true, _, false) => ($"Skip {parent.Title} too", $"Skip {parent.Title} on {us}."),
            (true, _, true) => ($"Pular {parent.Title} também", $"Pule {parent.Title} em {br}."),
            (false, true, false) => ($"Log a slip on {parent.Title} too", $"Log a slip on {parent.Title} for {us}."),
            (false, true, true) => ($"Registrar deslize em {parent.Title} também", $"Registre um deslize em {parent.Title} em {br}."),
            (false, false, false) => ($"Log {parent.Title} too", $"Log {parent.Title} for {us}."),
            _ => ($"Registrar {parent.Title} também", $"Registre {parent.Title} em {br}.")
        };
        return new AiOfferFact(key, parent.IsSkip ? "skip" : "log",
            "Every counted sub-habit of this parent is resolved for the date and the parent is open.",
            new AiNextAction(key, PreparePreview, label, Prompt: prompt, EntityId: parent.ParentId, Date: date),
            parent.ParentId, Revision(parent, date), today)
        { SourceKind = SourceKind };
    }

    public static string Revision(ParentResolution parent, DateOnly date) =>
        $"{(parent.IsSkip ? "skip" : "log")}:{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
}
