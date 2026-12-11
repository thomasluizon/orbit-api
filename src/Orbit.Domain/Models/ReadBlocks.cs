using System.Text.Json;

namespace Orbit.Domain.Models;

public sealed record ReadBlockMetadata(
    Guid QueryId, string QueryFamily, JsonElement Scope, string Revision,
    string Completeness, string RefreshToken, string? NextCursor = null,
    int? TotalCount = null, string? Recovery = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    AiNextAction? NextAction = null);

public sealed record AiNextAction(string OfferKey, string Kind, string Label,
    string? Surface = null, string? Prompt = null, Guid? EntityId = null,
    DateOnly? Date = null);

public sealed record AiOfferFact(string Id, string Family, string Evidence,
    AiNextAction Action, Guid QueryId, string Revision, DateOnly LocalDate)
{
    public ReadBlockMetadata? Source { get; init; }
    public string? SourceKind { get; init; }
    public Guid? PendingOperationId { get; init; }
    /// <summary>
    /// The habits that the executed operation skipped for the date of a parent offer. A skip of a past
    /// occurrence writes no log, so the current check of the offer cannot read it again.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? SkippedHabitIds { get; init; }
}

public sealed record QueryReadBlock(string Kind, object Block, ReadBlockMetadata Read);
public sealed record ReadQueryTicket(Guid UserId, Guid QueryId, string Tool, JsonElement Arguments,
    string Kind, string Revision, DateTime ExpiresAtUtc, int Offset = 0);
