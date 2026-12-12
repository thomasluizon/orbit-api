using System.ClientModel;
using System.Diagnostics.CodeAnalysis;
using System.ClientModel.Primitives;
using System.Net;
using System.Text.Json;
using Orbit.Infrastructure.Common;

namespace Orbit.Infrastructure.AI;

public static class AiProviderErrors
{
    /// <summary>
    /// True when the AI provider failed in a way that comes back by itself: a transport failure with no response,
    /// or a response that <see cref="HttpRetryPolicy.IsTransient"/> accepts (408, 429, 500, 502, 503, 504).
    /// A 429 that reports exhausted quota is a billing defect and returns false. The SDK wraps its exception at most
    /// once, so one <see cref="Exception.InnerException"/> level is read.
    /// OpenAI documents 500 and 503 as expected, to retry after a short wait: https://developers.openai.com/api/docs/guides/error-codes
    /// </summary>
    public static bool IsTransientProviderFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return IsTransientClientFailure(exception)
            || (exception.InnerException is { } inner && IsTransientClientFailure(inner));
    }

    private static bool IsTransientClientFailure(Exception exception) =>
        exception is ClientResultException clientException
        && !IsQuotaExhausted(clientException)
        && (clientException.GetRawResponse() is not { } response
            || HttpRetryPolicy.IsTransient((HttpStatusCode)response.Status));

    internal static bool IsQuotaCandidate([NotNullWhen(true)] PipelineResponse? response) =>
        response?.Status == 429;

    internal static bool IsQuotaExhausted(Exception exception) =>
        exception is ClientResultException clientException
        && IsQuotaExhausted(clientException.GetRawResponse());

    internal static bool IsQuotaExhausted(PipelineResponse? response)
    {
        if (!IsQuotaCandidate(response))
            return false;

        try
        {
            using var document = JsonDocument.Parse(response.Content);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                    ? IsQuotaCode(code)
                    : error.TryGetProperty("type", out var type) && IsQuotaCode(type));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsQuotaCode(JsonElement value) =>
        value.ValueKind == JsonValueKind.String
        && value.GetString() is "insufficient_quota" or "credit_balance_exhausted";
}
