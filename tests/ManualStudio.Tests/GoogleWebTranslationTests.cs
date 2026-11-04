using System.Net;
using System.Text;
using ManualStudio.Core.Model;
using ManualStudio.Translation;

namespace ManualStudio.Tests;

/// <summary>Answers each request with a canned reply and records what was asked for.</summary>
internal sealed class StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond, TimeSpan? delay = null)
    : HttpMessageHandler
{
    public List<string> Urls { get; } = [];

    /// <summary>Most requests that were in flight at the same time; proves whether a caller really overlapped them.</summary>
    public int MaxInFlight { get; private set; }

    private int _count;
    private int _inFlight;
    private readonly object _sync = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Urls)
            Urls.Add(request.RequestUri!.ToString());
        var index = Interlocked.Increment(ref _count) - 1;
        var now = Interlocked.Increment(ref _inFlight);
        lock (_sync)
            MaxInFlight = Math.Max(MaxInFlight, now);
        try
        {
            if (delay is { } wait)
                await Task.Delay(wait, cancellationToken);
            return respond(request, index);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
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
    public async Task Every_text_is_asked_for_on_its_own_and_answer_order_matches_input()
    {
        var replies = new Dictionary<string, string>
        {
            ["第一句"] = """{"sentences":[{"trans":"First."}]}""",
            ["第二句"] = """{"sentences":[{"trans":"Second."}]}""",
            ["第三句"] = """{"sentences":[{"trans":"Third."}]}""",
        };
        var handler = new StubHandler((request, _) =>
        {
            var text = Query(request.RequestUri!.ToString());
            return StubHandler.Json(replies[text]);
        });
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync(["第一句", "第二句", "第三句"], "zh-TW", "en");

        Assert.Equal(["First.", "Second.", "Third."], result);
        Assert.Equal(3, handler.Urls.Count);
        Assert.All(handler.Urls, url =>
        {
            Assert.Contains("client=gtx", url);
            Assert.Contains("sl=zh-TW", url);
            Assert.Contains("tl=en", url);
            Assert.Contains("dj=1", url);
        });
    }

    [Fact]
    public async Task Rate_limited_requests_are_retried_until_they_succeed()
    {
        var handler = new StubHandler((_, attempt) => attempt == 0
            ? StubHandler.Json("", HttpStatusCode.TooManyRequests)
            : StubHandler.Json("""{"sentences":[{"trans":"Second time lucky."}]}"""));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync(["一句"], "zh-TW", "en");

        Assert.Equal(["Second time lucky."], result);
        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public async Task A_failure_names_how_many_sentences_failed_and_shows_one_of_them()
    {
        const string failingText = "壞句";
        var failing = new StubHandler((request, _) => Query(request.RequestUri!.ToString()) == failingText
            ? StubHandler.Json("blocked", HttpStatusCode.InternalServerError)
            : StubHandler.Json("""{"sentences":[{"trans":"ok"}]}"""));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, failing);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.TranslateAsync(["好句", failingText], "zh-TW", "en"));

        Assert.Contains("1 / 2", error.Message);
        Assert.Contains(failingText, error.Message);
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
        var handler = new StubHandler((_, _) => StubHandler.Json("""{"sentences":[{"trans":"late"}]}"""),
            TimeSpan.FromSeconds(5));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions
        {
            Proxy = "",
            RateLimitDelay = TimeSpan.Zero,
            Timeout = TimeSpan.FromMilliseconds(200),
        }, handler);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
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
            new StubHandler((_, _) => StubHandler.Json("{}")));

        provider.Dispose();
        provider.Dispose();
    }

    [Fact]
    public async Task The_endpoint_can_be_overridden_for_a_mirror()
    {
        var handler = new StubHandler((_, _) => StubHandler.Json("""{"sentences":[{"trans":"ok"}]}"""));
        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions
        {
            Proxy = "",
            RateLimitDelay = TimeSpan.Zero,
            Endpoint = "https://mirror.example.com/translate_a/single",
        }, handler);

        await provider.TranslateAsync(["一句"], "zh-TW", "en");

        Assert.StartsWith("https://mirror.example.com/translate_a/single?", handler.Urls[0]);
    }

    [Fact]
    public async Task Blank_input_passes_through_without_a_request()
    {
        var handler = new StubHandler((_, _) => StubHandler.Json("""{"sentences":[{"trans":"unused"}]}"""));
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
        // but plain tokens came back intact in all three languages.
        const string source = "按 **JOG** 鍵使 {軸} 回到原點。";
        var html = HtmlProtection.ToHtml(source, ["JOG"]);

        string? asked = null;
        var handler = new StubHandler((request, _) =>
        {
            asked = Query(request.RequestUri!.ToString());
            return StubHandler.Json("""{"sentences":[{"trans":"Press **ZQX0XQZ** to return ZQX1XQZ to origin."}]}""");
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
        var handler = new StubHandler((_, _) =>
            StubHandler.Json("""{"sentences":[{"trans":"translated without the protected value"}]}"""));
        using var provider = new GoogleWebTranslationProvider(
            new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);
        var html = HtmlProtection.ToHtml("按 {軸} 鍵。", []);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.TranslateAsync([html], "zh-TW", "en"));

        Assert.Contains("未完整保留", error.Message);
    }

    [Fact]
    public async Task Concurrent_sentences_overlap_instead_of_queueing_behind_the_request_gap()
    {
        // The gap between requests (MinRequestGapMs, 250 ms) spaces them out; it must not serialise them. The stub's delay
        // therefore has to be clearly longer than that gap: with 250 ms the send of request N and the completion of N-1
        // fall on the same instant, so whether two requests are ever in flight is a scheduling coin flip and the test
        // flakes under load. With 500 ms, a queued (serialised) provider can never report MaxInFlight >= 2.
        var handler = new StubHandler(
            (_, _) => StubHandler.Json("""{"sentences":[{"trans":"ok"}]}"""), TimeSpan.FromMilliseconds(500));
        using var provider = new GoogleWebTranslationProvider(
            new GoogleWebOptions { Proxy = "", RateLimitDelay = TimeSpan.Zero }, handler);

        var result = await provider.TranslateAsync(["第一句", "第二句", "第三句", "第四句"], "zh-TW", "en");

        Assert.Equal(4, result.Count);
        Assert.True(handler.MaxInFlight >= 2,
            $"请求被串行化了：同时在飞行中的请求最多 {handler.MaxInFlight} 个，应至少 2 个。");
    }

    [Fact]
    public async Task A_long_chinese_paragraph_is_split_so_every_escaped_url_fits()
    {
        // One Chinese character becomes nine URL characters; the old raw-character budget therefore produced URLs far
        // beyond the endpoint's limit and a hard 4xx for a long paragraph.
        var paragraph = string.Concat(Enumerable.Repeat("馬達反轉確認。", 200));
        var handler = new StubHandler((_, _) => StubHandler.Json("""{"sentences":[{"trans":"ok"}]}"""));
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
        var paragraph = new string('馬', 2_000);
        var handler = new StubHandler((request, _) =>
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
        var paragraph = "😀" + string.Concat(Enumerable.Repeat("馬😀", 1_500));
        var handler = new StubHandler((request, _) =>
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

        // One language at a time, as BatchTranslator does; the gap keeps a live run inside the rate window.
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
}
