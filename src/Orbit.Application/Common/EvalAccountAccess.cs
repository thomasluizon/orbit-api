using System.Text.RegularExpressions;

namespace Orbit.Application.Common;

public static class EvalAccountAccess
{
    public const string AccountIdsKey = "StagingEval:AccountIds";

    public static bool Contains(string? accountIds, Guid userId) => userId != Guid.Empty
        && (accountIds ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(value => Guid.TryParse(value, out var allowedId) && allowedId == userId);

    private static readonly Regex EvalEmailPattern = new(
        @"^thomaslrgregorio\+orbit-eval-[1-9][0-9]?@gmail\.com$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string NormalizeEmail(string? email) => (email ?? "").Trim().ToLowerInvariant();

    public static bool IsEvalEmail(string? email) => EvalEmailPattern.IsMatch(NormalizeEmail(email));
}
