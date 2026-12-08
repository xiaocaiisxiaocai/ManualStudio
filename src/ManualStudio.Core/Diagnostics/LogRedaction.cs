using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace ManualStudio.Core.Diagnostics;

/// <summary>
/// Exception-associated secrets live only as long as the exception. No process-wide plaintext key registry is kept.
/// Final log text is sanitized after formatting, including nested exception messages and stack traces.
/// </summary>
internal static partial class LogRedaction
{
    private sealed class SecretSet
    {
        public HashSet<string> Values { get; } = new(StringComparer.Ordinal);
    }

    private static readonly ConditionalWeakTable<Exception, SecretSet> Secrets = new();

    public static void Protect(Exception exception, IEnumerable<string?> secrets)
    {
        var set = Secrets.GetValue(exception, _ => new SecretSet());
        lock (set)
            foreach (var secret in secrets.Where(secret => !string.IsNullOrEmpty(secret)))
                set.Values.Add(secret!);
    }

    public static string Text(string text, Exception? exception = null)
    {
        var result = SafeReplace(Url(), text, match =>
            Uri.TryCreate(match.Value, UriKind.Absolute, out var uri)
                ? uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
                : "[接口地址已隐藏]");
        var values = new HashSet<string>(StringComparer.Ordinal);
        if (exception is not null)
        {
            var pending = new Stack<Exception>();
            var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            pending.Push(exception);
            while (pending.TryPop(out var error))
            {
                if (!seen.Add(error)) continue;
                if (Secrets.TryGetValue(error, out var set))
                    lock (set)
                        values.UnionWith(set.Values);
                if (error is AggregateException aggregate)
                    foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
                else if (error.InnerException is { } inner)
                    pending.Push(inner);
            }
        }
        foreach (var value in values.Where(v => v.Length >= 4).OrderByDescending(value => value.Length))
        {
            result = result.Replace(value, "[已隐藏]", StringComparison.Ordinal);
            // Proxies sometimes include the percent-encoded value rather than the original secret.
            result = result.Replace(Uri.EscapeDataString(value), "[已隐藏]", StringComparison.OrdinalIgnoreCase);
        }
        result = SafeReplace(Bearer(), result, match => match.Groups[1].Value + " [已隐藏]");
        result = SafeReplace(CredentialAssignment(), result, match => match.Groups[1].Value + "[已隐藏]");
        return SafeReplace(OpenAiStyleKey(), result, _ => "[已隐藏]");
    }

    private static string SafeReplace(Regex regex, string input, MatchEvaluator evaluator)
    {
        try
        {
            return regex.Replace(input, evaluator);
        }
        catch (RegexMatchTimeoutException)
        {
            // Never leak unredacted text or crash the logger if a pathological payload hits the regex timeout.
            return "[日志内容脱敏超时已省略]";
        }
    }

    [GeneratedRegex("""https?://[^\s<>"'，。；：、）】》」』]+""", RegexOptions.IgnoreCase, 200)]
    private static partial Regex Url();

    [GeneratedRegex("""\b(Bearer|Basic)\s+[^\s,;"']+""", RegexOptions.IgnoreCase, 200)]
    private static partial Regex Bearer();

    [GeneratedRegex("""(["']?(?:api[_-]?key|access[_-]?token|token|password|secret)["']?\s*[:=]\s*)(?:"[^"]*"|'[^']*'|[^\s,;]+)""", RegexOptions.IgnoreCase, 200)]
    private static partial Regex CredentialAssignment();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_-]{6,}", RegexOptions.IgnoreCase, 200)]
    private static partial Regex OpenAiStyleKey();
}
