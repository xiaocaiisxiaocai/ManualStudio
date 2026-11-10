using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ManualStudio.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Translation;

/// <summary>
/// Settings for the free web channel: the endpoint translate.google.com's own page calls
/// (<c>translate_a/single?client=gtx</c>). No service account and no API key — only a network path to Google,
/// which on mainland networks means an HTTP proxy.
/// </summary>
public sealed class GoogleWebOptions
{
    public const string DefaultEndpoint = "https://translate.googleapis.com/translate_a/single";

    /// <summary>HTTP proxy such as <c>http://127.0.0.1:7890</c>; empty means system proxy, then direct.</summary>
    public string Proxy { get; init; } = "";

    /// <summary>
    /// Sentences translated at once. Measured at sixteen before a 429 appeared, but the window is shared with every
    /// other request from the same IP, so four keeps a batch inside the limit.
    /// </summary>
    public int Concurrency { get; init; } = 4;

    /// <summary>
    /// First pause after a 429; it doubles on every further attempt, which reaches several minutes in total. Short
    /// values exist for tests — a real run needs seconds, because the rate window does not clear instantly.
    /// </summary>
    public TimeSpan RateLimitDelay { get; init; } = TimeSpan.FromSeconds(10);

    public string Endpoint { get; init; } = DefaultEndpoint;

    /// <summary>
    /// The batch route: the same host with the sentence route's last segment <c>single</c> replaced by <c>t</c>. That
    /// route takes many <c>q</c> fields in one form POST and answers one string per field, in order, so a manual costs
    /// a handful of requests instead of one per sentence. Measured 2026-11-06: 300 sentences in one request (34 KB
    /// form, 0.9 s), and it answered 200 while the sentence route was being redirected to the CAPTCHA page for the same
    /// exit IP. Null when the configured endpoint is not the standard sentence route (a gateway or mirror that only
    /// implements it), in which case every sentence is asked for on its own.
    /// </summary>
    public string? BatchEndpoint => BatchEndpointOf(Endpoint);

    /// <summary>Batch route for <paramref name="endpoint"/>, or null when it is not the standard sentence route.</summary>
    public static string? BatchEndpointOf(string endpoint)
    {
        const string sentenceRoute = "/single";
        return endpoint.EndsWith(sentenceRoute, StringComparison.OrdinalIgnoreCase)
            ? endpoint[..^sentenceRoute.Length] + "/t"
            : null;
    }

    /// <summary>Overall request timeout. A proxy that accepts the connection but never answers must not hang a batch.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Null when the settings can be used. An empty proxy is not a problem: it means "use the Windows system proxy,
    /// then go direct", which is the normal setup outside mainland networks.
    /// </summary>
    public string? Problem
    {
        get
        {
            if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
                return $"接口地址「{Endpoint}」无效，应为 http:// 或 https:// 开头的完整地址。";
            if (Proxy.Length == 0)
                return null;
            if (!Uri.TryCreate(Proxy, UriKind.Absolute, out var uri))
                return $"代理地址「{Proxy}」无法识别，应形如 http://127.0.0.1:7890。";
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                return $"代理地址「{Proxy}」不是 HTTP 代理。本通道只认 http://（Clash 等客户端的混合端口即可），socks5:// 请填它的 HTTP 端口。";
            return null;
        }
    }
}

/// <summary>
/// Machine translation through the free Google web channel, so no Cloud project, service account or glossary is needed.
///
/// What it costs: there is no glossary, so fixed term translations are not enforced server-side. Terms marked
/// 不要翻译 are still protected here: <see cref="HtmlProtection"/> marks them and this provider replaces those spans
/// with checked ASCII tokens before sending. Every result is stored as a draft and
/// goes through the usual term check on render, so an inconsistent term still shows up as a <c>translation.term</c> issue.
///
/// Requests are batched: up to <see cref="MaxBatchSentences"/> sentences travel as repeated <c>q</c> fields in one
/// form POST to <c>translate_a/t</c>, which answers one string per field in order. This replaced one GET per sentence
/// for three reasons: a manual then costs a couple of dozen requests instead of several hundred (the 429 window is per
/// IP and per route), the whole route survives when Google starts redirecting the sentence route to its CAPTCHA page,
/// and a hundred sentences at once still comes back in about a second. A paragraph too long for a GET URL still fits a
/// form field, so it travels as a field of its own; only a text beyond that budget keeps the sentence route, where it is
/// split until every piece fits.
/// </summary>
public sealed partial class GoogleWebTranslationProvider : ITranslationProvider, IDisposable
{
    /// <summary>Beyond this the GET URL gets close to what Google accepts; the text is split at tag boundaries instead.</summary>
    private const int MaxQueryLength = 6000;

    /// <summary>
    /// Sentences per batch request. Measured: 300 fields in one request still answered 200 in under a second, but a
    /// smaller batch keeps a single failure from discarding a whole manual's worth of translation and matches what
    /// <c>BatchTranslator</c> already sends per request.
    /// </summary>
    private const int MaxBatchSentences = 100;

    /// <summary>Escaped form body budget per batch request; the measured 34 KB request was far from any limit.</summary>
    private const int MaxBatchBodyCharacters = 24_000;

    /// <summary>
    /// A paragraph too long for a GET URL still fits a form field: measured 2026-11-06 with a 4800-character Chinese
    /// paragraph (a 39 KB form body) answered in under a second. Up to this escaped length it travels as a batch field
    /// of its own, so nothing depends on the sentence route that Google was intercepting.
    /// </summary>
    private const int MaxBatchFieldCharacters = 45_000;

    /// <summary>
    /// A 429 from this endpoint is a rate window rather than a per-request fault: the same request that answers 429
    /// once can answer 200 minutes later. Measured, the window can stay shut for several minutes, and a shared proxy
    /// exit can be throttled by other users of the same IP, so retrying patiently is right: a batch that fails has to
    /// be redone by hand.
    /// </summary>
    private const int MaxAttempts = 6;

    /// <summary>
    /// Minimum spacing between requests. Batches already cut a manual down to a couple of dozen requests, so this mostly
    /// protects a list of long paragraphs that fall back to the sentence route: several hundred requests in a row from
    /// one IP start returning 429.
    /// </summary>
    private const int MinRequestGapMs = 250;

    private static readonly ILogger Log = AppLog.For("GoogleWeb");

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly GoogleWebOptions _options;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate;

    /// <summary>Timestamp (Stopwatch ticks) before which no request may be sent; shared by every concurrent sentence.</summary>
    private long _cooldownUntil;

    /// <param name="handler">Test seam; a supplied handler is not disposed by this class.</param>
    public GoogleWebTranslationProvider(GoogleWebOptions options, HttpMessageHandler? handler = null)
    {
        if (options.Problem is { } problem)
            throw new InvalidOperationException(problem);
        _options = options;
        // Never open an unbounded number of parallel requests, whatever the settings say.
        _gate = new SemaphoreSlim(Math.Clamp(options.Concurrency, 1, 8));

        var ownsHandler = handler is null;
        _http = new HttpClient(handler ?? BuildHandler(options.Proxy), disposeHandler: ownsHandler)
        {
            Timeout = options.Timeout,
        };
        // Without a browser user agent this endpoint answers 429; a bare HttpClient default looks like a bot.
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
    }

    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36";

    public string Name => "Google（网页通道）";

    /// <summary>What the UI shows next to the test result, describing the limitation honestly.</summary>
    public static string Limitation =>
        "网页通道不需要任何密钥，但无法套用术语表（术语一致性靠事后的术语检查）。";

    private static HttpMessageHandler BuildHandler(string proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            // Cookies are not needed; keeping them off matches what the page's own fetch does.
            UseCookies = false,
        };
        if (proxy.Length > 0)
        {
            // A proxy from settings wins over the system one, so a wrong value fails loudly instead of silently going direct.
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }
        return handler;
    }

    public async Task<IReadOnlyList<string>> TranslateAsync(IReadOnlyList<string> html, string sourceLanguage, string targetLanguage,
        CancellationToken cancellationToken = default)
    {
        if (html.Count == 0)
            return [];

        var started = Stopwatch.GetTimestamp();
        var results = new string[html.Count];
        var failures = new List<(int Index, Exception Error)>();
        var lockObj = new object();
        var pending = new List<Prepared>();

        // Texts that need no request are answered here: blank text stays as it is, and text without a letter (digits,
        // punctuation, protected tokens only) would only come back reshaped.
        for (var index = 0; index < html.Count; index++)
        {
            var text = html[index];
            if (string.IsNullOrWhiteSpace(text))
            {
                results[index] = text;
                continue;
            }
            var (tokenized, keep) = Tokenize(text);
            if (!NeedsTranslation(tokenized))
            {
                results[index] = text;
                continue;
            }
            pending.Add(new Prepared(index, tokenized, keep));
        }

        void RecordFailure(int index, Exception error)
        {
            lock (lockObj)
                failures.Add((index, error));
        }

        // Only a caller cancellation may escape; a request timeout is a failure of what it carried, so it is reported
        // with the others instead of surfacing as TaskCanceledException (which the UI does not expect).
        async Task RunSingleAsync(Prepared item)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                results[item.Index] = await TranslateOneAsync(html[item.Index], sourceLanguage, targetLanguage, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordFailure(item.Index, ex);
            }
            finally
            {
                _gate.Release();
            }
        }

        async Task RunBatchAsync(List<Prepared> batch)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var translated = await RequestBatchAsync(batch, sourceLanguage, targetLanguage, cancellationToken);
                for (var i = 0; i < batch.Count; i++)
                {
                    // A lost protection token or an empty answer is a fault of that one sentence; the rest of the batch
                    // stays usable. Every sentence sent needed translation, so an empty answer (ParseBatch keeps a JSON
                    // null as "" only to preserve the order) must not be stored as its translation.
                    try
                    {
                        if (string.IsNullOrWhiteSpace(translated[i]))
                            throw new InvalidOperationException("Google 没有返回这一句的译文。");
                        results[batch[i].Index] = Detokenize(translated[i], batch[i].Keep);
                    }
                    catch (Exception ex)
                    {
                        RecordFailure(batch[i].Index, ex);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                foreach (var item in batch)
                    RecordFailure(item.Index, ex);
            }
            finally
            {
                _gate.Release();
            }
        }

        var tasks = new List<Task>();
        if (_options.BatchEndpoint is null)
        {
            // A mirror or gateway that only implements the sentence route: one request per sentence, as before.
            foreach (var item in pending)
                tasks.Add(RunSingleAsync(item));
        }
        else
        {
            var batched = new List<Prepared>();
            var singles = new List<Prepared>();
            foreach (var item in pending)
                (FitsOneRequest(item.Text, sourceLanguage, targetLanguage) || FitsOneField(item.Text)
                    ? batched
                    : singles).Add(item);

            foreach (var batch in PlanBatches(batched))
                tasks.Add(RunBatchAsync(batch));
            foreach (var item in singles)
                tasks.Add(RunSingleAsync(item));
        }
        await Task.WhenAll(tasks);

        if (failures.Count > 0)
        {
            var first = failures[0].Error;
            Log.LogError(first, "网页通道翻译失败：{From}→{To}，{Failed}/{Total} 句失败", sourceLanguage, targetLanguage,
                failures.Count, html.Count);
            var sample = failures[0].Index < html.Count ? Describe(html[failures[0].Index]) : "";
            var reason = first is OperationCanceledException
                ? $"请求超时（{_options.Timeout.TotalSeconds:0} 秒内没有完成），请检查代理是否可用"
                : first.Message;
            // The sentences that did come back travel with the error, so a translation memory can keep them; a failed
            // sentence stays null there.
            var partial = results.Select((text, index) => failures.Any(f => f.Index == index) ? null : text).ToList();
            throw new PartialTranslationException(
                $"{failures.Count} / {html.Count} 句翻译失败：{reason}"
                + (sample.Length > 0 ? $"\n失败的句子：{sample}" : ""), partial, first);
        }

        Log.LogInformation("网页通道翻译：{From}→{To}，{Count} 句 {Characters} 字符，{Requests} 个请求，{Ms} ms",
            sourceLanguage, targetLanguage, html.Count, html.Sum(h => h.Length), pending.Count == 0 ? 0 : tasks.Count,
            AppLog.Since(started));
        return results;
    }

    /// <summary>One text prepared for sending: its index in the caller's list, the tokenized form, and the kept spans.</summary>
    private sealed record Prepared(int Index, string Text, List<string> Keep);

    /// <summary>True when this text still fits the sentence route's GET budget, so it can ride in a batch request.</summary>
    private bool FitsOneRequest(string text, string sourceLanguage, string targetLanguage) =>
        UrlFor(text, sourceLanguage, targetLanguage).Length <= MaxQueryLength;

    /// <summary>True when the text fits a single form field, so a long paragraph can be posted instead of GET-split.</summary>
    private static bool FitsOneField(string text) =>
        Uri.EscapeDataString(text).Length <= MaxBatchFieldCharacters;

    /// <summary>
    /// Greedy batches by sentence count and escaped body size. Nothing here maps a result back to a sentence: the batch
    /// route answers one string per <c>q</c> field, in the order they were posted.
    /// </summary>
    private static List<List<Prepared>> PlanBatches(List<Prepared> items)
    {
        var batches = new List<List<Prepared>>();
        var current = new List<Prepared>();
        var size = 0;
        foreach (var item in items)
        {
            var cost = Uri.EscapeDataString(item.Text).Length + 3;
            if (current.Count > 0 && (current.Count >= MaxBatchSentences || size + cost > MaxBatchBodyCharacters))
            {
                batches.Add(current);
                current = [];
                size = 0;
            }
            current.Add(item);
            size += cost;
        }
        if (current.Count > 0)
            batches.Add(current);
        return batches;
    }

    /// <summary>Posts one batch and returns its translations in the order the sentences were sent.</summary>
    private async Task<List<string>> RequestBatchAsync(List<Prepared> batch, string sourceLanguage, string targetLanguage,
        CancellationToken cancellationToken)
    {
        var form = new StringBuilder();
        foreach (var item in batch)
        {
            if (form.Length > 0)
                form.Append('&');
            form.Append("q=").Append(Uri.EscapeDataString(item.Text));
        }
        var body = form.ToString();
        var url = BatchUrlFor(sourceLanguage, targetLanguage);
        var json = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded"),
        }, cancellationToken);

        var translated = ParseBatch(json);
        if (translated.Count != batch.Count)
            throw new InvalidOperationException(
                $"批量请求送出 {batch.Count} 句，Google 返回 {translated.Count} 条译文，本批没有采用。");
        return translated;
    }

    private string BatchUrlFor(string sourceLanguage, string targetLanguage) =>
        $"{_options.BatchEndpoint}?client=gtx&sl={Uri.EscapeDataString(sourceLanguage)}&tl={Uri.EscapeDataString(targetLanguage)}";

    /// <summary>Translates one text, splitting only when the GET URL would get too long.</summary>
    private async Task<string> TranslateOneAsync(string text, string sourceLanguage, string targetLanguage,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;

        // Protected spans become ASCII tokens first; the markup itself cannot carry the protection through this
        // channel (see Tokenize).
        var (tokenized, keep) = Tokenize(text);

        // Judged on the tokenized text: what is left after removing tokens is the part that would actually be sent,
        // and checking the raw HTML would always find letters inside the markup itself.
        if (!NeedsTranslation(tokenized))
            return text;

        string translated;
        if (UrlFor(tokenized, sourceLanguage, targetLanguage).Length <= MaxQueryLength)
        {
            translated = Parse(await RequestAsync(tokenized, sourceLanguage, targetLanguage, cancellationToken));
        }
        else
        {
            // Long paragraphs are split until each piece's escaped URL fits; the old raw-character budget ignored the
            // nine-fold expansion of Chinese characters and produced URLs twice the limit.
            var parts = FitParts(tokenized, sourceLanguage, targetLanguage);
            var built = new StringBuilder();
            foreach (var part in parts)
                built.Append(Parse(await RequestAsync(part, sourceLanguage, targetLanguage, cancellationToken)));
            Log.LogDebug("段落超过 GET 长度上限，已拆成 {Parts} 段分别翻译", parts.Count);
            translated = built.ToString();
        }
        return Detokenize(translated, keep);
    }

    /// <summary>
    /// Splits text at tag/sentence boundaries until every piece's escaped URL fits <see cref="MaxQueryLength"/>.
    /// </summary>
    private List<string> FitParts(string text, string sourceLanguage, string targetLanguage)
    {
        var parts = new List<string>();
        void Add(string piece)
        {
            if (UrlFor(piece, sourceLanguage, targetLanguage).Length <= MaxQueryLength)
            {
                parts.Add(piece);
                return;
            }
            var halves = SplitOutsideTags(piece, Math.Max(1, piece.Length / 2));
            if (halves.Count <= 1)
            {
                parts.AddRange(SplitHard(piece, sourceLanguage, targetLanguage));
                return;
            }
            foreach (var half in halves)
                Add(half);
        }
        Add(text);
        return parts;
    }

    /// <summary>
    /// Last-resort split for a long run with no whitespace or punctuation. Every returned URL is within the limit; cuts
    /// never land inside an HTML tag, a protection token or a UTF-16 surrogate pair.
    /// </summary>
    private List<string> SplitHard(string text, string sourceLanguage, string targetLanguage)
    {
        var parts = new List<string>();
        var remaining = text;
        while (remaining.Length > 0)
        {
            if (UrlFor(remaining, sourceLanguage, targetLanguage).Length <= MaxQueryLength)
            {
                parts.Add(remaining);
                break;
            }

            var low = 1;
            var high = remaining.Length - 1;
            var fit = 0;
            while (low <= high)
            {
                var rawMiddle = low + (high - low) / 2;
                var middle = rawMiddle;
                if (middle < remaining.Length && char.IsLowSurrogate(remaining[middle]))
                    middle--;
                if (middle <= 0)
                {
                    low = rawMiddle + 1;
                    continue;
                }
                if (UrlFor(remaining[..middle], sourceLanguage, targetLanguage).Length <= MaxQueryLength)
                {
                    fit = middle;
                    low = rawMiddle + 1;
                }
                else
                {
                    high = rawMiddle - 1;
                }
            }

            fit = SafeCut(remaining, fit);
            if (fit <= 0)
                throw new InvalidOperationException("待翻译文字中有一个无法安全拆分、且会使 Google 请求网址超过长度上限的片段。");
            parts.Add(remaining[..fit]);
            remaining = remaining[fit..];
        }
        return parts;
    }

    private static int SafeCut(string text, int cut)
    {
        if (cut <= 0 || cut >= text.Length)
            return cut;
        if (char.IsLowSurrogate(text[cut]))
            cut--;
        if (cut <= 0)
            return cut;

        var openTag = text.LastIndexOf('<', cut - 1, cut);
        var closeTag = text.LastIndexOf('>', cut - 1, cut);
        if (openTag > closeTag)
            cut = openTag;

        foreach (Match token in ProtectedText.Token().Matches(text))
            if (token.Index < cut && cut < token.Index + token.Length)
                cut = token.Index;
        return cut;
    }

    [GeneratedRegex(@"\p{L}")]
    private static partial Regex Letter();

    /// <summary>
    /// Replaces every <c>&lt;span translate="no"&gt;…&lt;/span&gt;</c> with an ASCII token.
    ///
    /// This channel does not honour the attribute when the source is Chinese: it translated the placeholder inside the
    /// span anyway ({軸} came back as {axis}), and for Thai and Vietnamese it rewrote the attribute itself
    /// (<c>&lt;span translation="no"&gt;</c>, <c>&lt;span dịch="no"&gt;</c>). A plain token is what survives: measured
    /// intact in all three target languages.
    /// </summary>
    public static (string Text, List<string> Keep) Tokenize(string html) => ProtectedText.TokenizeSpans(html);

    /// <summary>Puts the protected content back where its token ended up in the translation.</summary>
    public static string Detokenize(string translated, List<string> keep) =>
        ProtectedText.Restore(translated, keep, "Google");

    /// <summary>
    /// Text with no letter at all (only digits, punctuation or protected tokens) needs no request. Letters rather than
    /// CJK on purpose: the English pivot route sends English, which must still be translated into Thai and Vietnamese.
    /// </summary>
    private static bool NeedsTranslation(string text) =>
        Letter().IsMatch(ProtectedText.Token().Replace(text, ""));

    private string UrlFor(string text, string sourceLanguage, string targetLanguage) =>
        $"{_options.Endpoint}?client=gtx&sl={Uri.EscapeDataString(sourceLanguage)}&tl={Uri.EscapeDataString(targetLanguage)}"
        + $"&dt=t&dj=1&q={Uri.EscapeDataString(text)}";

    private async Task<string> RequestAsync(string text, string sourceLanguage, string targetLanguage,
        CancellationToken cancellationToken)
    {
        var url = UrlFor(text, sourceLanguage, targetLanguage);
        return await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
    }

    /// <summary>
    /// Sends one request, retrying what is worth retrying: a 429 rate window and transient 5xx/network faults. The
    /// request is built per attempt, because an <see cref="HttpRequestMessage"/> cannot be sent twice.
    /// </summary>
    private async Task<string> SendAsync(Func<HttpRequestMessage> build, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await WaitForTurnAsync(cancellationToken);
            try
            {
                using var request = build();
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    // A redirect to the CAPTCHA page ends in 429 too, but it is an IP verdict, not a rate window:
                    // backing off for eighty seconds and trying again only delays an inevitable failure.
                    if (IsVerificationIntercept(response))
                        throw new InvalidOperationException(
                            "Google 把这次请求判成异常流量：先跳转到验证码页面（www.google.com/sorry），再返回 429。"
                            + "这是出口 IP 被拦截，重试不会恢复。请换一个代理出口，或在浏览器打开 translate.google.com 通过验证后再试。");
                    if (attempt >= MaxAttempts)
                        throw new InvalidOperationException(
                            $"Google 返回 429（请求过于频繁），已按 {MaxAttempts} 次退避重试仍未恢复。"
                            + "这是该出口 IP 的短时限额，请稍等几分钟再翻，或换一个代理出口。");
                    // The window belongs to the IP, so every concurrent request pauses, not just this one.
                    var wait = _options.RateLimitDelay * Math.Pow(2, attempt - 1);
                    Pause(wait);
                    Log.LogWarning("网页通道被限流（429），全局暂停 {Wait} 秒后第 {Next} 次重试", wait.TotalSeconds, attempt + 1);
                    continue;
                }
                if ((int)response.StatusCode is >= 500 and <= 599)
                {
                    // 502/503 are transient on Google's side; retrying here saves the whole batch.
                    if (attempt >= MaxAttempts)
                        throw new InvalidOperationException($"Google 返回 HTTP {(int)response.StatusCode}，已重试 {MaxAttempts} 次仍未恢复。请稍后再试。");
                    var wait = TimeSpan.FromMilliseconds(600 * Math.Pow(2, attempt - 1));
                    Log.LogWarning("网页通道返回 HTTP {Status}，{Wait} ms 后第 {Next} 次重试", (int)response.StatusCode,
                        (int)wait.TotalMilliseconds, attempt + 1);
                    await Task.Delay(wait, cancellationToken);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    throw new InvalidOperationException($"Google 返回 HTTP {(int)response.StatusCode}：{Trunc(body)}");
                }
                return await response.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsTransient(ex))
            {
                var wait = TimeSpan.FromMilliseconds(600 * Math.Pow(2, attempt - 1));
                Log.LogWarning("网页通道请求失败（{Type}），{Wait} ms 后第 {Next} 次重试：{Message}",
                    ex.GetType().Name, (int)wait.TotalMilliseconds, attempt + 1, ex.Message);
                await Task.Delay(wait, cancellationToken);
            }
        }
    }

    /// <summary>
    /// True when the final URL is Google's "unusual traffic" page rather than the translation route. Measured
    /// 2026-11-06 on a proxy exit: the sentence route answered 302 to <c>www.google.com/sorry/index</c>, then 429.
    /// </summary>
    private static bool IsVerificationIntercept(HttpResponseMessage response) =>
        response.RequestMessage?.RequestUri is { } uri
        && uri.Host.EndsWith("google.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith("/sorry", StringComparison.OrdinalIgnoreCase);

    /// <summary>Timestamps of the next free send slot; each request reserves its own, so requests overlap instead of queueing.</summary>
    private long _nextSlotAt;

    /// <summary>Waits out any shared 429 cooldown, then waits for the send slot reserved for this request.</summary>
    private async Task WaitForTurnAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = Stopwatch.GetTimestamp();
            var cooldown = Interlocked.Read(ref _cooldownUntil);
            if (now < cooldown)
            {
                await Task.Delay(ToTimeSpan(cooldown - now), cancellationToken);
                continue;
            }

            // Reserving the slot atomically spaces requests evenly without serialising them: each request waits only
            // for its own slot, then runs in parallel with the others.
            while (true)
            {
                var last = Interlocked.Read(ref _nextSlotAt);
                var slotAt = last == 0 ? now : Math.Max(last, now);
                if (Interlocked.CompareExchange(ref _nextSlotAt, slotAt + SlotTicks, last) != last)
                    continue;
                var wait = slotAt - now;
                if (wait > 0)
                    await Task.Delay(ToTimeSpan(wait), cancellationToken);
                // Another concurrent request may have hit a 429 while this one waited for its slot; re-check before sending.
                if (Stopwatch.GetTimestamp() < Interlocked.Read(ref _cooldownUntil))
                    break; // back to the outer loop, which waits out the shared pause
                return;
            }
        }
    }

    private static readonly long SlotTicks = (long)(MinRequestGapMs * (Stopwatch.Frequency / 1000.0));

    /// <summary>Holds every request back until <paramref name="duration"/> has passed; never shortens an existing pause.</summary>
    private void Pause(TimeSpan duration)
    {
        var until = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            var current = Interlocked.Read(ref _cooldownUntil);
            if (until <= current || Interlocked.CompareExchange(ref _cooldownUntil, until, current) == current)
                return;
        }
    }

    private static TimeSpan ToTimeSpan(long ticks) =>
        TimeSpan.FromMilliseconds(Math.Max(1, ticks * 1000.0 / Stopwatch.Frequency));

    /// <summary>
    /// Network hiccups are worth retrying; a wrong proxy configuration is not, and neither is our own timeout
    /// (retrying it would multiply the 60-second wait by the attempt count).
    /// </summary>
    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or IOException
        || ex is TaskCanceledException canceled && canceled.InnerException is not TimeoutException
        || ex.InnerException is HttpRequestException or IOException;

    /// <summary>
    /// Reads <c>{"sentences":[{"trans":…}]}</c> and joins every segment: one sentence comes back as several segments
    /// when a protected span splits it. A null <c>trans</c> (punctuation-only segment) contributes an empty string.
    /// </summary>
    public static string Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("Google 返回了空响应。");
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("sentences", out var sentences) || sentences.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Google 响应中没有 sentences 字段：" + Trunc(json));

            var built = new StringBuilder();
            foreach (var sentence in sentences.EnumerateArray())
            {
                if (!sentence.TryGetProperty("trans", out var trans) || trans.ValueKind != JsonValueKind.String)
                    continue;
                built.Append(trans.GetString());
            }
            if (built.Length == 0)
                throw new InvalidOperationException("Google 没有返回译文：" + Trunc(json));
            return built.ToString();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Google 返回的内容不是有效 JSON：" + Trunc(json), ex);
        }
    }

    /// <summary>
    /// Reads the batch route's reply — <c>["one translation per q, in order"]</c>. Some mirrors answer with one
    /// two-element array per sentence (<c>[["text","language"]]</c>) or with objects; both are accepted, because the
    /// answer's order is the only thing the caller relies on. A JSON null (empty input) becomes an empty string.
    /// </summary>
    public static List<string> ParseBatch(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("Google 返回了空响应。");
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("批量翻译的响应不是数组：" + Trunc(json));

            var translated = new List<string>(doc.RootElement.GetArrayLength());
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                switch (item.ValueKind)
                {
                    case JsonValueKind.String:
                        translated.Add(item.GetString() ?? "");
                        break;
                    case JsonValueKind.Array when item.GetArrayLength() > 0 && item[0].ValueKind == JsonValueKind.String:
                        translated.Add(item[0].GetString() ?? "");
                        break;
                    case JsonValueKind.Object when item.TryGetProperty("trans", out var trans)
                                                  && trans.ValueKind == JsonValueKind.String:
                        translated.Add(trans.GetString() ?? "");
                        break;
                    default:
                        translated.Add("");
                        break;
                }
            }
            if (translated.Count == 0)
                throw new InvalidOperationException("Google 没有返回译文：" + Trunc(json));
            return translated;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Google 返回的内容不是有效 JSON：" + Trunc(json), ex);
        }
    }

    /// <summary>
    /// Splits text into chunks no longer than <paramref name="max"/> characters, only at whitespace or CJK sentence
    /// punctuation outside an HTML tag, so a <c>&lt;span translate="no"&gt;</c> pair cannot be severed.
    /// </summary>
    public static List<string> SplitOutsideTags(string text, int max)
    {
        if (text.Length <= max)
            return [text];

        var parts = new List<string>();
        var start = 0;
        var lastBreak = -1;
        var inTag = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '<') inTag = true;
            else if (c == '>') inTag = false;
            else if (!inTag && IsBreak(c)) lastBreak = i;

            if (!inTag && i - start >= max && lastBreak > start)
            {
                parts.Add(text[start..(lastBreak + 1)]);
                start = lastBreak + 1;
                lastBreak = -1;
            }
        }
        if (start < text.Length)
            parts.Add(text[start..]);
        return parts;
    }

    private static bool IsBreak(char c) =>
        char.IsWhiteSpace(c) || c is '。' or '，' or '、' or '；' or '：' or '！' or '？' or '.' or ',' or ';' or ':';

    /// <summary>Translates one short sentence to prove the settings and the proxy work.</summary>
    public async Task<string> TestAsync(CancellationToken cancellationToken = default)
    {
        var result = await TranslateAsync(["按此鍵可使輸送馬達反轉。"], Core.Model.ManualLanguages.Source,
            Core.Model.ManualLanguages.English, cancellationToken);
        return result[0];
    }

    private static string Describe(string html) => Trunc(html.Length > 60 ? html[..60] + "…" : html);

    private static string Trunc(string value) => value.Length <= 300 ? value : value[..300] + "…";

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _http.Dispose();
        _gate.Dispose();
    }

    private bool _disposed;
}
