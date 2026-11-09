using Microsoft.Extensions.AI;

namespace ManualStudio.AI;

/// <summary>One request to the model and its raw reply, as sent and received.</summary>
/// <param name="Attempt">1 for the first request, 2 for the retry after a reply that was not JSON.</param>
/// <param name="Error">Set when the request failed; <paramref name="Response"/> is then empty.</param>
public sealed record AiExchange(
    string Feature,
    string Model,
    string Endpoint,
    IReadOnlyList<ChatMessage> Messages,
    string Response,
    TimeSpan Duration,
    int Attempt,
    long? InputTokens,
    long? OutputTokens,
    string? Error,
    string? ReportedModel = null);

/// <summary>Keeps AI requests and replies, so a strange draft can be traced back to exactly what the model saw.</summary>
public interface IAiRecorder
{
    void Record(AiExchange exchange);
}
