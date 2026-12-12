using System.Globalization;
using System.Text.Json;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// Writes the answer of a question block as plain lines: each prompt, then its answer. The history shows this text
/// to the person. The model still receives the structured answer.
/// </summary>
internal static class AiQuestionAnswerText
{
    private const string LegacyPrefix = "{\"form\":\"question\"";

    private sealed record StoredQuestionAnswer(IReadOnlyList<AiQuestion>? Questions, IReadOnlyList<AiQuestionAnswer>? Answers);

    public static string Render(IReadOnlyList<AiQuestion> questions, IReadOnlyList<AiQuestionAnswer> answers, string? locale)
    {
        var portuguese = LocaleHelper.IsPortuguese(locale);
        var blocks = questions.Select(question =>
            question.Prompt + "\n" + Answer(question, answers.FirstOrDefault(value => value.QuestionId == question.Id), portuguese));
        return string.Join("\n\n", blocks);
    }

    public static bool IsStoredAnswer(ConversationDisplayTurn turn) =>
        turn.Role == "user" && turn.Content?.StartsWith(LegacyPrefix, StringComparison.Ordinal) == true;

    /// <summary>Returns the plain lines for a message that an older version stored as the question JSON, and any other content unchanged.</summary>
    public static string? ReadStored(string? content, string? locale)
    {
        if (content is null || !content.StartsWith(LegacyPrefix, StringComparison.Ordinal))
            return content;
        try
        {
            var stored = JsonSerializer.Deserialize<StoredQuestionAnswer>(content, ChatStreamEvent.SerializerOptions);
            return stored is { Questions: { Count: > 0 } questions, Answers: { } answers }
                ? Render(questions, answers, locale)
                : content;
        }
        catch (JsonException)
        {
            return content;
        }
    }

    private static string Answer(AiQuestion question, AiQuestionAnswer? value, bool portuguese)
    {
        if (value is null)
            return string.Empty;
        if (value.Boolean is { } flag)
            return flag ? (portuguese ? "Sim" : "Yes") : (portuguese ? "Não" : "No");
        if (value.Number is { } number)
        {
            var text = number.ToString("0.##", CultureInfo.InvariantCulture);
            return question.Type == "slider" && question.Unit is { } unit ? text + " " + unit : text;
        }
        var labels = question.Options?.Where(option => value.SelectedIds?.Contains(option.Id) == true)
            .Select(option => option.Label) ?? [];
        return string.Join(", ", labels.Concat(string.IsNullOrWhiteSpace(value.FreeText) ? [] : new[] { value.FreeText }));
    }
}
