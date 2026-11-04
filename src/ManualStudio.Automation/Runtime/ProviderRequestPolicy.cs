namespace ManualStudio.Automation.Runtime;

public enum ProviderFailureKind
{
    Authentication,
    RateLimited,
    Transient,
    InvalidRequest,
    Refusal,
    Cancelled,
    Unknown,
}

public sealed record ProviderRetryDecision(bool Retry, TimeSpan Delay, string ErrorCode, string Message);

/// <summary>
/// One place for retry classification. Authentication/refusal/invalid input never retry; 429 and transient 5xx/network
/// use bounded backoff. The caller still enforces a single overall budget so SDK and workflow retries cannot nest.
/// </summary>
public static class ProviderRequestPolicy
{
    public static ProviderRetryDecision Classify(ProviderFailureKind kind, int attemptNo, int maxAttempts = 3)
    {
        var retry = kind is ProviderFailureKind.RateLimited or ProviderFailureKind.Transient;
        if (!retry || attemptNo >= maxAttempts)
            return new ProviderRetryDecision(false, TimeSpan.Zero, ErrorCode(kind), Message(kind));
        var seconds = Math.Min(30, Math.Pow(2, Math.Max(0, attemptNo - 1)) * 2);
        return new ProviderRetryDecision(true, TimeSpan.FromSeconds(seconds), ErrorCode(kind), Message(kind));
    }

    /// <param name="callerCancelled">
    /// True when the caller's token was cancelled. A <see cref="TaskCanceledException"/> from an HTTP timeout is not a
    /// user cancellation and should be retried as a transient failure instead of ending the run.
    /// </param>
    public static ProviderRetryDecision ClassifyException(Exception exception, int attemptNo, bool callerCancelled = true)
    {
        if (exception is OperationCanceledException)
            return Classify(callerCancelled ? ProviderFailureKind.Cancelled : ProviderFailureKind.Transient, attemptNo);
        if (exception is UnauthorizedAccessException) return Classify(ProviderFailureKind.Authentication, attemptNo);
        if (exception is HttpRequestException http)
        {
            var status = (int?)http.StatusCode;
            if (status is 401 or 403) return Classify(ProviderFailureKind.Authentication, attemptNo);
            if (status == 429) return Classify(ProviderFailureKind.RateLimited, attemptNo);
            if (status is >= 500 and < 600) return Classify(ProviderFailureKind.Transient, attemptNo);
            if (status is >= 400) return Classify(ProviderFailureKind.InvalidRequest, attemptNo);
            return Classify(ProviderFailureKind.Transient, attemptNo);
        }
        if (exception is TimeoutException or IOException) return Classify(ProviderFailureKind.Transient, attemptNo);
        return Classify(ProviderFailureKind.Unknown, attemptNo);
    }

    private static string ErrorCode(ProviderFailureKind kind) => kind switch
    {
        ProviderFailureKind.Authentication => Contracts.Common.AutomationErrorCodes.ProviderAuthentication,
        ProviderFailureKind.RateLimited => Contracts.Common.AutomationErrorCodes.ProviderRateLimited,
        ProviderFailureKind.Transient => Contracts.Common.AutomationErrorCodes.ProviderUnavailable,
        ProviderFailureKind.Cancelled => Contracts.Common.AutomationErrorCodes.RunCancelled,
        ProviderFailureKind.Refusal => Contracts.Common.AutomationErrorCodes.ModelRefused,
        ProviderFailureKind.InvalidRequest => Contracts.Common.AutomationErrorCodes.SourceInvalid,
        _ => Contracts.Common.AutomationErrorCodes.ProviderUnavailable,
    };

    private static string Message(ProviderFailureKind kind) => kind switch
    {
        ProviderFailureKind.Authentication => "模型接口认证失败；不重试。",
        ProviderFailureKind.RateLimited => "模型接口限流，按退避重试。",
        ProviderFailureKind.Transient => "模型接口暂时不可用，按退避重试。",
        ProviderFailureKind.InvalidRequest => "请求无效，不重试。",
        ProviderFailureKind.Refusal => "模型拒绝回答，不重试。",
        ProviderFailureKind.Cancelled => "请求已取消。",
        _ => "模型请求失败。",
    };
}
