using System.Net;
using System.Text;
using ManualStudio.Core.Model;
using ManualStudio.Translation;

namespace ManualStudio.Tests;

/// <summary>Answers each request with a canned reply and records what was asked for, including a form body.</summary>
internal sealed class StubHandler(Func<HttpRequestMessage, string?, int, HttpResponseMessage> respond, TimeSpan? delay = null)
    : HttpMessageHandler
{
    public List<string> Urls { get; } = [];

    /// <summary>Form bodies, one per request that carried one; the batch route sends the sentences here.</summary>
    public List<string> Bodies { get; } = [];

    /// <summary>Most requests that were in flight at the same time; proves whether a caller really overlapped them.</summary>
    public int MaxInFlight { get; private set; }

    private int _count;
    private int _inFlight;
    private readonly object _sync = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Urls)
        {
            Urls.Add(request.RequestUri!.ToString());
            if (body is not null)
                Bodies.Add(body);
        }
        var index = Interlocked.Increment(ref _count) - 1;
        var now = Interlocked.Increment(ref _inFlight);
        lock (_sync)
            MaxInFlight = Math.Max(MaxInFlight, now);
        try
        {
            if (delay is { } wait)
                await Task.Delay(wait, cancellationToken);
            return respond(request, body, index);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>The sentences a batch request carried, in the order they were posted.</summary>
    public static List<string> Fields(string? body) =>
        (body ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair => pair.StartsWith("q=", StringComparison.Ordinal))
            .Select(pair => Uri.UnescapeDataString(pair[2..]))
            .ToList();

    /// <summary>A batch reply that answers every sentence with <paramref name="translation"/>.</summary>
    public static HttpResponseMessage BatchReply(string? body, string translation = "ok") =>
        Json("[" + string.Join(",", Fields(body).Select(_ => "\"" + translation + "\"")) + "]");
}

/// <summary>
/// A live Google integration test is discovered as skipped unless its proxy was explicitly supplied. If the environment
/// changes after discovery, the test body still validates it and fails rather than reporting a false pass.
/// </summary>
public sealed class GoogleIntegrationFactAttribute : FactAttribute
{
    public GoogleIntegrationFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MANUALSTUDIO_GT_PROXY")))
            Skip = "未设置 MANUALSTUDIO_GT_PROXY，未执行真实 Google 网页通道测试。";
    }
}

public class GoogleWebTranslationTests
{
    private static string Query(string url) =>
        Uri.UnescapeDataString(url[(url.IndexOf("&q=", StringComparison.Ordinal) + 3)..]);

    [Fact]
    public void Web_response_segments_are_joined_because_a_protected_span_splits_one_sentence()
    {
        // Real shape: Google answers one input sentence with two segments once a <span> splits it, and the
        // second language re-cases the attribute to Translate="no"; null trans belongs to punctuation-only segments.
        const string json = """
            {"sentences":[
              {"trans":"輸入 <b>JOG</b> 鍵 "},
              {"trans":null},
              {"trans":"<span Translate=\"no\">PLC</span> 的狀態"}
            ],"src":"zh-TW"}
            """;

        Assert.Equal("輸入 <b>JOG</b> 鍵 <span Translate=\"no\">PLC</span> 的狀態",
            GoogleWebTranslationProvider.Parse(json));
    }

    [Fact]
    public void A_batch_reply_is_read_in_order_including_the_mirror_shapes()
    {
        Assert.Equal(["First.", "Second."], GoogleWebTranslationProvider.ParseBatch("""["First.","Second."]"""));
        // A mirror may answer one array or one object per sentence; order is the only thing the caller relies on.
        Assert.Equal(["First.", "Second."], GoogleWebTranslationProvider.ParseBatch("""[["First.","zh-TW"],["Second.","zh-TW"]]"""));
        Assert.Equal(["First."], GoogleWebTranslationProvider.ParseBatch("""[{"trans":"First."}]"""));
        // A JSON null stands for an empty input; it must occupy its slot or every later sentence shifts.
        Assert.Equal(["", "Second."], GoogleWebTranslationProvider.ParseBatch("""[null,"Second."]"""));

        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.ParseBatch("""{"sentences":[]}"""));
        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.ParseBatch("[]"));
        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.ParseBatch("<html>blocked</html>"));
        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.ParseBatch(""));
    }

    [Fact]
    public void Re_cased_translate_no_is_still_stripped_to_its_text()
    {
        // Google re-cases the attribute for some languages; the protection must still unwind or the term text is
        // lost with the tag.
        Assert.Equal("請按 {電源} 鍵", HtmlProtection.FromHtml("請按 <span Translate=\"no\">{電源}</span> 鍵"));
        Assert.Equal("Open **valve**", HtmlProtection.FromHtml("Open <b>valve</b>"));
        Assert.Equal("Press JOG+ key", HtmlProtection.FromHtml("Press <SPAN TRANSLATE='no'>JOG</SPAN>+ key"));
    }

    [Fact]
    public void A_reply_without_sentences_is_reported_instead_of_returning_empty_text()
    {
        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.Parse("""{"src":"zh-TW"}"""));
        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.Parse("""{"sentences":[]}"""));
        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.Parse("<html>blocked</html>"));
        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.Parse(""));
    }

    [Fact]
    public void Long_paragraphs_split_only_outside_tags()
    {
        var text = "<span translate=\"no\">PLC</span> " + string.Concat(Enumerable.Repeat("馬達反轉。", 40));

        var parts = GoogleWebTranslationProvider.SplitOutsideTags(text, 50);

        Assert.True(parts.Count > 1);
        Assert.Equal(text, string.Concat(parts));
        Assert.All(parts, part => Assert.Equal(part.Count(c => c == '<'), part.Count(c => c == '>')));
    }

    [Fact]
    public async Task Several_sentences_travel_in_one_batch_request_and_keep_their_order()
    {
        var handler = new StubHandler((_, body, _) => StubHandler.Json("""["First.","Second.","Third."]"""));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync(["第一句", "第二句", "第三句"], "zh-TW", "en");

        Assert.Equal(["First.", "Second.", "Third."], result);
        // One request, not one per sentence: this is what keeps a manual inside the endpoint's rate window.
        Assert.Single(handler.Urls);
        Assert.Contains("/translate_a/t?", handler.Urls[0]);
        Assert.Contains("client=gtx", handler.Urls[0]);
        Assert.Contains("sl=zh-TW", handler.Urls[0]);
        Assert.Contains("tl=en", handler.Urls[0]);
        Assert.Equal(["第一句", "第二句", "第三句"], StubHandler.Fields(handler.Bodies[0]));
    }

    [Fact]
    public async Task A_hundred_sentences_are_one_request()
    {
        var handler = new StubHandler((_, body, _) => StubHandler.BatchReply(body));

        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);
        var sentences = Enumerable.Range(0, 120).Select(i => $"第{i}句").ToList();

        var result = await provider.TranslateAsync(sentences, "zh-TW", "en");

        Assert.Equal(120, result.Count);
        Assert.Equal(2, handler.Urls.Count);   // 100 per batch
        Assert.All(handler.Urls, url => Assert.Contains("/translate_a/t", url));
        Assert.Equal(120, handler.Bodies.Sum(body => StubHandler.Fields(body).Count));
    }

    [Fact]
    public async Task A_long_paragraph_travels_as_a_field_of_its_own_instead_of_the_sentence_route()
    {
        // 1400 Chinese characters: nine URL characters each, so a GET URL would be far past the limit — but a form field
        // takes it, and nothing then depends on the sentence route Google was intercepting.
        var paragraph = string.Concat(Enumerable.Repeat("馬達反轉確認。", 200));
        var handler = new StubHandler((_, body, _) => StubHandler.BatchReply(body));

        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync([paragraph], "zh-TW", "en");

        Assert.Equal(["ok"], result);
        Assert.Single(handler.Urls);
        Assert.Contains("/translate_a/t", handler.Urls[0]);
        Assert.Equal([paragraph], StubHandler.Fields(handler.Bodies[0]));
    }

    [Fact]
    public async Task A_partial_batch_reply_is_rejected_instead_of_shifting_sentences()
    {
        var handler = new StubHandler((_, _, _) => StubHandler.Json("""["only one answer"]"""));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var error = await Assert.ThrowsAsync<PartialTranslationException>(
            () => provider.TranslateAsync(["第一句", "第二句"], "zh-TW", "en"));

        Assert.Contains("2 句", error.Message);
        Assert.Contains("1 条", error.Message);
    }

    [Fact]
    public async Task An_empty_answer_in_a_batch_fails_that_sentence_instead_of_becoming_its_translation()
    {
        var handler = new StubHandler((_, _, _) => StubHandler.Json("""[null,"Second.","  "]"""));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var error = await Assert.ThrowsAsync<PartialTranslationException>(
            () => provider.TranslateAsync(["第一句", "第二句", "第三句"], "zh-TW", "en"));

        Assert.Contains("2 / 3", error.Message);
        Assert.Contains("第一句", error.Message);
        Assert.Equal([null, "Second.", null], error.Results);
    }

    [Fact]
    public async Task Rate_limited_requests_are_retried_until_they_succeed()
    {
        var handler = new StubHandler((_, body, attempt) => attempt == 0
            ? StubHandler.Json("", HttpStatusCode.TooManyRequests)
            : StubHandler.BatchReply(body, "Second time lucky."));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync(["一句"], "zh-TW", "en");

        Assert.Equal(["Second time lucky."], result);
        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public async Task A_captcha_redirect_is_reported_as_a_blocked_exit_ip_and_not_retried()
    {
        // Measured 2026-11-06 on a proxy exit: the sentence route answered 302 to www.google.com/sorry/index, then 429.
        // Backing off cannot clear that, so it must fail fast with an explanation the user can act on.
        var handler = new StubHandler((_, _, _) =>
        {
            var response = StubHandler.Json("unusual traffic", HttpStatusCode.TooManyRequests);
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://www.google.com/sorry/index?continue=x");
            return response;
        });
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var error = await Assert.ThrowsAsync<PartialTranslationException>(
            () => provider.TranslateAsync(["一句"], "zh-TW", "en"));

        Assert.Contains("验证码", error.Message);
        Assert.Contains("出口 IP", error.Message);
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task A_failed_batch_reports_every_sentence_it_carried()
    {
        var handler = new StubHandler((_, _, _) => StubHandler.Json("blocked", HttpStatusCode.BadRequest));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var error = await Assert.ThrowsAsync<PartialTranslationException>(
            () => provider.TranslateAsync(["好句", "壞句"], "zh-TW", "en"));

        Assert.Contains("2 / 2", error.Message);
        Assert.Contains("HTTP 400", error.Message);
    }

    [Fact]
    public void Proxy_settings_reject_what_the_handler_cannot_use()
    {
        Assert.Null(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }.Problem);
        Assert.Null(new GoogleWebOptions { Proxy = "http://127.0.0.1:7890" }.Problem);

        Assert.NotNull(new GoogleWebOptions { Proxy = "socks5://127.0.0.1:7890" }.Problem);
        Assert.NotNull(new GoogleWebOptions { Proxy = "127.0.0.1:7890" }.Problem);
        Assert.Contains("接口地址", new GoogleWebOptions { Endpoint = "not a url" }.Problem);
        Assert.Contains("接口地址", new GoogleWebOptions { Endpoint = "ftp://example.com/x" }.Problem);
        var error = Assert.Throws<InvalidOperationException>(
            () => new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "socks5://127.0.0.1:1080" }));
        Assert.Contains("HTTP 代理", error.Message);
    }

    [Fact]
    public void The_batch_route_is_derived_from_the_sentence_route_only()
    {
        Assert.Equal("https://translate.googleapis.com/translate_a/t",
            new GoogleWebOptions().BatchEndpoint);
        Assert.Equal("https://mirror.example.com/translate_a/t",
            new GoogleWebOptions { Endpoint = "https://mirror.example.com/translate_a/single" }.BatchEndpoint);
        // A gateway that does not speak the sentence route keeps the old one-request-per-sentence behaviour.
        Assert.Null(new GoogleWebOptions { Endpoint = "https://gateway.example.com/v1/translate" }.BatchEndpoint);
    }

    [Fact]
    public void Source_text_that_already_looks_like_a_token_is_rejected_with_an_explanation()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => ProtectedText.Tokenize("數值 ZQX0XQZ 與 {電源}", ProtectedText.Placeholder()));

        Assert.Contains("ZQX0XQZ", error.Message);
        Assert.Contains("改写", error.Message);
    }

    [Fact]
    public async Task A_request_timeout_is_reported_as_a_translation_failure_and_is_not_retried()
    {
        var handler = new StubHandler((_, body, _) => StubHandler.BatchReply(body, "late"),
            TimeSpan.FromSeconds(5));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions
        {
            Proxy = "",
            RateLimitDelay = TimeSpan.Zero,
            Timeout = TimeSpan.FromMilliseconds(200),
        }, handler);

        var error = await Assert.ThrowsAsync<PartialTranslationException>(
            () => provider.TranslateAsync(["一句"], "zh-TW", "en"));

        Assert.Contains("超时", error.Message);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Single(handler.Urls);
    }

    [Fact]
    public void Disposing_the_provider_twice_is_harmless()
    {
        var provider = new GoogleWebTranslationProvider(
            new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero },
            new StubHandler((_, _, _) => StubHandler.Json("{}")));

        provider.Dispose();
        provider.Dispose();
    }

    [Fact]
    public async Task The_endpoint_can_be_overridden_for_a_mirror()
    {
        var handler = new StubHandler((_, body, _) => StubHandler.BatchReply(body));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions
        {
            Proxy = "",
            RateLimitDelay = TimeSpan.Zero,
            Endpoint = "https://mirror.example.com/translate_a/single",
        }, handler);

        await provider.TranslateAsync(["一句", "兩句"], "zh-TW", "en");

        Assert.StartsWith("https://mirror.example.com/translate_a/t?", handler.Urls[0]);
    }

    [Fact]
    public async Task A_gateway_without_the_sentence_route_gets_one_sentence_per_request()
    {
        var handler = new StubHandler((_, _, _) => StubHandler.Json("""{"sentences":[{"trans":"ok"}]}"""));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions
        {
            Proxy = "",
            RateLimitDelay = TimeSpan.Zero,
            Endpoint = "https://gateway.example.com/v1/translate",
        }, handler);

        var result = await provider.TranslateAsync(["一句", "兩句"], "zh-TW", "en");

        Assert.Equal(["ok", "ok"], result);
        Assert.Equal(2, handler.Urls.Count);
        Assert.All(handler.Urls, url => Assert.StartsWith("https://gateway.example.com/v1/translate?", url));
    }

    [Fact]
    public async Task Blank_input_passes_through_without_a_request()
    {
        var handler = new StubHandler((_, body, _) => StubHandler.BatchReply(body, "unused"));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync(["", "   "], "zh-TW", "en");

        Assert.Equal(["", "   "], result);
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task Protection_survives_as_an_ascii_token_because_the_channel_ignores_the_attribute()
    {
        // Measured: with a Chinese source this channel translates the content inside translate="no" ({軸} → {axis}),
        // and for Thai and Vietnamese it rewrites the attribute itself. Markup therefore cannot carry the protection,
        // but plain tokens came back intact in all three target languages.
        const string source = "按 **JOG** 鍵使 {軸} 回到原點。";
        var html = HtmlProtection.ToHtml(source, ["JOG"]);

        string? asked = null;
        var handler = new StubHandler((_, body, _) =>
        {
            asked = StubHandler.Fields(body).Single();
            return StubHandler.Json("""["Press **ZQX0XQZ** to return ZQX1XQZ to origin."]""");
        });
        using var provider = new GoogleWebTranslationProvider(
            new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync([html], "zh-TW", "en");

        // Outgoing text carries tokens instead of the protected markup.
        Assert.DoesNotContain("translate", asked);
        Assert.Contains("ZQX0XQZ", asked);
        Assert.Contains("ZQX1XQZ", asked);
        // Bold markup is left alone: it survived intact in all three languages when measured.
        Assert.Contains("<b>", asked);

        // Returned text has the protected content back, so HtmlProtection.FromHtml finishes the job.
        Assert.Equal("Press **JOG** to return {軸} to origin.", HtmlProtection.FromHtml(result[0]));
    }

    [Fact]
    public void Protected_spans_become_tokens_and_come_back_even_if_the_translator_respaces_them()
    {
        var (text, keep) = GoogleWebTranslationProvider.Tokenize(
            "A <span translate=\"no\">{電源}</span> B <SPAN TRANSLATE='no'>JOG</SPAN>");

        Assert.Equal("A ZQX0XQZ B ZQX1XQZ", text);
        Assert.Equal(["{電源}", "JOG"], keep);

        Assert.Equal("A {電源} B JOG", GoogleWebTranslationProvider.Detokenize("A ZQX0XQZ B ZQX1XQZ", keep));
        // A machine translation may change case or introduce spacing around the token.
        Assert.Equal("A {電源} B JOG", GoogleWebTranslationProvider.Detokenize("A zqx 0 xqz B ZQX 1 XQZ", keep));
        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.Detokenize("A ZQX0XQZ", keep));
        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.Detokenize("A ZQX0XQZ ZQX0XQZ ZQX1XQZ", keep));
        Assert.Throws<InvalidOperationException>(() => GoogleWebTranslationProvider.Detokenize("A ZQX0XQZ ZQX9XQZ", keep));
    }

    [Fact]
    public async Task A_web_reply_that_drops_a_protected_token_is_rejected()
    {
        var handler = new StubHandler((_, _, _) =>
            StubHandler.Json("""["translated without the protected value"]"""));
        using var provider = new GoogleWebTranslationProvider(
            new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);
        var html = HtmlProtection.ToHtml("按 {軸} 鍵。", []);

        var error = await Assert.ThrowsAsync<PartialTranslationException>(() =>
            provider.TranslateAsync([html], "zh-TW", "en"));

        Assert.Contains("未完整保留", error.Message);
    }

    [Fact]
    public async Task A_lost_token_does_not_discard_the_rest_of_its_batch()
    {
        var handler = new StubHandler((_, body, _) =>
        {
            // The first sentence loses its protected token; the second comes back intact (tokens are numbered per text).
            var fields = StubHandler.Fields(body);
            return StubHandler.Json(fields.Count == 2
                ? """["no token here","kept ZQX0XQZ"]"""
                : """["ok"]""");
        });
        using var provider = new GoogleWebTranslationProvider(
            new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);
        var withToken = HtmlProtection.ToHtml("按 {軸} 鍵。", []);
        var plain = HtmlProtection.ToHtml("確認電源。", ["電源"]);

        var error = await Assert.ThrowsAsync<PartialTranslationException>(() =>
            provider.TranslateAsync([withToken, plain], "zh-TW", "en"));

        Assert.Contains("1 / 2", error.Message);
        // The intact sentence travels with the error, so the translation memory can keep it.
        Assert.Null(error.Results[0]);
        Assert.Equal("kept 電源", error.Results[1]);
    }

    [Fact]
    public async Task Concurrent_batches_overlap_instead_of_queueing_behind_the_request_gap()
    {
        // 250 sentences exceed one batch, so three requests are posted; the 250 ms gap spaces them out but must not
        // serialise them. The stub's 500 ms delay makes a serialised provider impossible to pass.
        var handler = new StubHandler((_, body, _) => StubHandler.BatchReply(body), TimeSpan.FromMilliseconds(500));
        using var provider = new GoogleWebTranslationProvider(
            new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var sources = Enumerable.Range(0, 250).Select(i => $"第{i}句").ToList();
        var result = await provider.TranslateAsync(sources, "zh-TW", "en");

        Assert.Equal(250, result.Count);
        Assert.Equal(3, handler.Urls.Count);
        Assert.True(handler.MaxInFlight >= 2,
            $"请求被串行化了：同时在飞行中的请求最多 {handler.MaxInFlight} 个，应至少 2 个。");
    }

    [Fact]
    public async Task A_text_beyond_one_form_field_is_split_so_every_escaped_url_fits()
    {
        // One Chinese character becomes nine URL characters; the old raw-character budget therefore produced URLs far
        // beyond the endpoint's limit and a hard 4xx for a long paragraph. This text is past the form-field budget too,
        // so it is the sentence route that splits it.
        var paragraph = string.Concat(Enumerable.Repeat("馬達反轉確認。", 1_200));
        var handler = new StubHandler((_, _, _) => StubHandler.Json("""{"sentences":[{"trans":"ok"}]}"""));
        using var provider = new GoogleWebTranslationProvider(
            new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync([paragraph], "zh-TW", "en");

        Assert.Single(result);
        Assert.True(handler.Urls.Count >= 2, "长中文段落应拆成多次请求。");
        Assert.All(handler.Urls, url => Assert.True(url.Length <= 6000, $"请求 URL 超过上限：{url.Length} 字符"));
    }

    [Fact]
    public async Task A_long_run_without_any_break_character_is_still_split_to_fitting_urls()
    {
        var paragraph = new string('馬', 12_000);
        var handler = new StubHandler((request, _, _) =>
            StubHandler.Json($$"""{"sentences":[{"trans":"{{Query(request.RequestUri!.ToString())}}"}]}"""));
        using var provider = new GoogleWebTranslationProvider(
            new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync([paragraph], "zh-TW", "en");

        Assert.Equal(paragraph, Assert.Single(result));
        Assert.True(handler.Urls.Count >= 2);
        Assert.All(handler.Urls, url => Assert.True(url.Length <= 6000, $"请求 URL 超过上限：{url.Length} 字符"));
    }

    [Fact]
    public async Task Hard_splitting_never_cuts_a_surrogate_pair()
    {
        var paragraph = "😀" + string.Concat(Enumerable.Repeat("馬😀", 8_000));
        var handler = new StubHandler((request, _, _) =>
            StubHandler.Json($$"""{"sentences":[{"trans":"{{Query(request.RequestUri!.ToString())}}"}]}"""));
        using var provider = new GoogleWebTranslationProvider(
            new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync([paragraph], "zh-TW", "en");

        Assert.Equal(paragraph, Assert.Single(result));
        Assert.True(handler.Urls.Count >= 2);
        Assert.All(handler.Urls, url => Assert.True(url.Length <= 6000));
    }

    /// <summary>
    /// The whole chain against the live endpoint: BatchTranslator builds the HTML, the provider translates it, and the
    /// result is unwound back into translation-memory text as a draft. This is what the 翻译 page does.
    /// </summary>
    [GoogleIntegrationFact]
    [Trait("Category", "Slow")]
    [Trait("Category", "External")]
    public async Task Live_batch_translation_writes_drafts_into_the_translation_memory()
    {
        var proxy = Environment.GetEnvironmentVariable("MANUALSTUDIO_GT_PROXY");
        if (string.IsNullOrWhiteSpace(proxy))
            throw new InvalidOperationException("测试发现后 MANUALSTUDIO_GT_PROXY 已被清除，无法执行真实 Google 网页通道测试。");

        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = proxy });
        var memory = new MemoryTm();
        Term[] terms = [new() { Source = "JOG", DoNotTranslate = true }];

        var result = await new BatchTranslator(provider, memory, terms).TranslateMissingAsync(
            ["按 JOG 鍵可使輸送馬達反轉。", "確認電源指示燈已亮起。"], ["en"], TranslationRoute.Direct);

        Assert.Equal(2, result.Translated["en"]);
        var first = memory.Get("按 JOG 鍵可使輸送馬達反轉。", "en")!;
        // The untranslated term came through the token round trip untouched, and no token leaked into the memory.
        Assert.Contains("JOG", first.Text);
        Assert.DoesNotContain("ZQX", first.Text);
        Assert.Equal(TranslationStatus.Draft, first.Status);
        Assert.Equal("Google（网页通道）", first.Origin);
        Assert.Contains("power", memory.Get("確認電源指示燈已亮起。", "en")!.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Hits the real endpoint. Skipped without MANUALSTUDIO_GT_PROXY, because Google is unreachable from a mainland
    /// network and the test must not fail on a machine that has no proxy.
    /// Run: $env:MANUALSTUDIO_GT_PROXY='http://127.0.0.1:7890'; dotnet test --filter Category=Slow
    /// </summary>
    [GoogleIntegrationFact]
    [Trait("Category", "Slow")]
    [Trait("Category", "External")]
    public async Task Live_channel_translates_a_manual_sentence_through_the_proxy()
    {
        var proxy = Environment.GetEnvironmentVariable("MANUALSTUDIO_GT_PROXY");
        if (string.IsNullOrWhiteSpace(proxy))
            throw new InvalidOperationException("测试发现后 MANUALSTUDIO_GT_PROXY 已被清除，无法执行真实 Google 网页通道测试。");

        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = proxy });

        // One language at a time, as BatchTranslator does.
        var english = await provider.TranslateAsync(
            [HtmlProtection.ToHtml("按 **JOG+** 鍵可使 {軸} 回到原點。", ["JOG"])], "zh-TW", "en");
        await Task.Delay(1500);
        var thai = await provider.TranslateAsync(["按下啟動按鈕。"], "zh-TW", "th");
        await Task.Delay(1500);
        var vietnamese = await provider.TranslateAsync(["確認電源指示燈已亮起。"], "zh-TW", "vi");

        // Placeholders must survive in all three languages, and every answer must be non-empty.
        Assert.Contains("{軸}", english[0]);
        Assert.Contains("JOG", english[0]);
        Assert.Contains("origin", english[0], StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(HtmlProtection.FromHtml(thai[0]));
        Assert.NotEmpty(HtmlProtection.FromHtml(vietnamese[0]));
    }

    /// <summary>The live batch route: many sentences in one request, as the translation page now sends them.</summary>
    [GoogleIntegrationFact]
    [Trait("Category", "Slow")]
    [Trait("Category", "External")]
    public async Task Live_batch_route_translates_many_sentences_in_one_request()
    {
        var proxy = Environment.GetEnvironmentVariable("MANUALSTUDIO_GT_PROXY");
        if (string.IsNullOrWhiteSpace(proxy))
            throw new InvalidOperationException("测试发现后 MANUALSTUDIO_GT_PROXY 已被清除，无法执行真实 Google 网页通道测试。");

        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = proxy });
        var sources = Enumerable.Range(1, 20).Select(i => $"第{i}步：確認電源已關閉。").ToList();

        var result = await provider.TranslateAsync(sources, "zh-TW", "en");

        Assert.Equal(sources.Count, result.Count);
        Assert.All(result, text => Assert.NotEmpty(text));
        Assert.Contains("power", result[0], StringComparison.OrdinalIgnoreCase);
    }
}
