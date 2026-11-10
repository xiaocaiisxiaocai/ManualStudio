using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using ManualStudio.Core.Model;
using ManualStudio.Translation;
using V = DocumentFormat.OpenXml.Vml;

namespace ManualStudio.Tests;

public class WordTranslatorTests
{
    private static readonly Term MachineName = new() { Source = "機型" };

    /// <summary>Echoes what it was sent and records it, so the test can see the text that reached the engine.</summary>
    private sealed class CapturingProvider : ITranslationProvider
    {
        public List<string> Texts { get; } = [];
        public string Name => "Capture";

        public Task<IReadOnlyList<string>> TranslateAsync(IReadOnlyList<string> html, string sourceLanguage, string targetLanguage,
            CancellationToken cancellationToken = default)
        {
            Texts.AddRange(html);
            return Task.FromResult<IReadOnlyList<string>>(html.Select(h => $"[{targetLanguage}] {h}").ToList());
        }
    }

    private sealed class FailingProvider(Exception error) : ITranslationProvider
    {
        public string Name => "Failing";

        public Task<IReadOnlyList<string>> TranslateAsync(IReadOnlyList<string> html, string sourceLanguage, string targetLanguage,
            CancellationToken cancellationToken = default) => Task.FromException<IReadOnlyList<string>>(error);
    }

    private sealed class DroppingTokenProvider : ITranslationProvider
    {
        public string Name => "DropsTokens";

        public Task<IReadOnlyList<string>> TranslateAsync(IReadOnlyList<string> html, string sourceLanguage, string targetLanguage,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(html.Select(_ => "translated without the protected value").ToList());
    }

    /// <summary>A .docx with bold text, a placeholder, an empty paragraph and, unless asked otherwise, a table and a header.</summary>
    private static string MakeDocx(string path, bool withExtras, params string[] body)
    {
        using var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();

        var paragraphs = new List<OpenXmlElement>();
        foreach (var text in body)
        {
            var run = new Run();
            run.Append(new RunProperties(new Bold()));
            run.Append(new Text(text));
            paragraphs.Add(new Paragraph(run));
        }
        paragraphs.Add(new Paragraph()); // empty paragraph must be left alone
        if (withExtras)
            paragraphs.Add(new Table(
                new TableRow(
                    new TableCell(new Paragraph(new Run(new Text("緊急停止按鈕")))))));

        main.Document = new Document(new Body(paragraphs));
        if (withExtras)
        {
            var headerPart = main.AddNewPart<HeaderPart>()
                ?? throw new InvalidOperationException("无法创建页眉部件。");
            headerPart.Header = new Header(new Paragraph(new Run(new Text("頁眉文字"))));
        }
        main.Document!.Save();
        return path;
    }

    private static List<string> BodyTexts(string path)
    {
        using var document = WordprocessingDocument.Open(path, false);
        return document.MainDocumentPart!.Document!.Body!
            .Descendants<Paragraph>()
            .Select(p => string.Concat(p.Descendants<Text>().Select(t => t.Text)))
            .ToList();
    }

    [Fact]
    public async Task Whole_document_translation_replaces_text_and_keeps_formatting()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ms-wordtl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var input = MakeDocx(Path.Combine(dir, "說明書.docx"), true,
            "按此鍵可使輸送馬達反轉。", "{機型} 操作說明書", "按此鍵可使輸送馬達反轉。");
        var provider = new FakeProvider();
        var translator = new WordTranslator(provider);

        var result = await translator.TranslateAsync(input, ManualLanguages.English);

        Assert.True(File.Exists(result.OutputPath));
        Assert.Equal(Path.Combine(dir, "說明書.en.docx"), result.OutputPath);
        // Three distinct sentences in the body plus the table cell and the header; the repeated sentence counts once.
        Assert.Equal(4, result.Sentences);
        Assert.Equal(4, provider.Calls.Sum(c => c.Count));

        var texts = BodyTexts(result.OutputPath);
        Assert.Contains("[en] 按此鍵可使輸送馬達反轉。", texts);
        // The placeholder came back, not its translation.
        Assert.Contains("[en] {機型} 操作說明書", texts);
        Assert.Contains("[en] 緊急停止按鈕", texts);
        Assert.Contains("", texts); // the empty paragraph stayed empty

        using var check = WordprocessingDocument.Open(result.OutputPath, false);
        var runs = check.MainDocumentPart!.Document!.Body!.Descendants<Run>().ToList();
        // Bold formatting of the first run survived the text replacement.
        Assert.Contains(runs, r => r.RunProperties?.Bold is not null);
        // The header was translated too.
        var header = check.MainDocumentPart!.HeaderParts.First().Header!;
        Assert.Contains("[en] 頁眉文字", header.Descendants<Text>().Select(t => t.Text));
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task A_nested_text_box_is_not_merged_into_or_translated_with_its_body_paragraph()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ms-wordtl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var input = Path.Combine(dir, "textbox.docx");
            using (var document = WordprocessingDocument.Create(input, WordprocessingDocumentType.Document))
            {
                var main = document.AddMainDocumentPart();
                var textBox = new V.TextBox(new TextBoxContent(
                    new Paragraph(new Run(new Text("文本框文字")))))
                {
                    Style = "mso-fit-shape-to-text:t",
                };
                var shape = new V.Shape(textBox)
                {
                    Id = "TextBox1",
                    Style = "width:120pt;height:30pt",
                };
                var bodyParagraph = new Paragraph(
                    new Run(new Text("正文文字")),
                    new Run(new Picture(shape)));
                main.Document = new Document(new Body(bodyParagraph));
                main.Document.Save();
            }

            using (var fixture = WordprocessingDocument.Open(input, false))
            {
                Assert.Single(fixture.MainDocumentPart!.Document!.Descendants<TextBoxContent>());
                var errors = new OpenXmlValidator().Validate(fixture).Take(3).Select(error => error.Description).ToList();
                Assert.True(errors.Count == 0, string.Join("\n", errors));
            }
            var provider = new CapturingProvider();

            var result = await new WordTranslator(provider).TranslateAsync(input, ManualLanguages.English);

            Assert.Equal(["正文文字"], provider.Texts);
            using var translated = WordprocessingDocument.Open(result.OutputPath, false);
            var outer = translated.MainDocumentPart!.Document!.Body!.Elements<Paragraph>().Single();
            var bodyText = string.Concat(outer.Descendants<Text>()
                .Where(text => ReferenceEquals(text.Ancestors<Paragraph>().FirstOrDefault(), outer))
                .Select(text => text.Text));
            var textBoxText = string.Concat(outer.Descendants<TextBoxContent>().Single().Descendants<Text>().Select(text => text.Text));
            Assert.Equal("[en] 正文文字", bodyText);
            Assert.Equal("文本框文字", textBoxText);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task The_input_file_is_never_touched()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ms-wordtl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var input = MakeDocx(Path.Combine(dir, "a.docx"), false, "按下啟動按鈕。");
        var before = File.ReadAllBytes(input);

        await new WordTranslator(new FakeProvider()).TranslateAsync(input, ManualLanguages.Thai);

        Assert.Equal(before, await File.ReadAllBytesAsync(input));
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Writing_over_the_input_file_is_refused()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ms-wordtl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var input = MakeDocx(Path.Combine(dir, "b.docx"), false, "按下啟動按鈕。");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new WordTranslator(new FakeProvider()).TranslateAsync(input, ManualLanguages.English, input));

        Assert.Contains("不能覆盖原文件", error.Message);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Placeholders_are_hidden_from_the_engine_and_put_back()
    {
        var (text, keep) = WordTranslator.Protect("{機型} 的手冊編號 {手冊編號} 已經發行。【待確認】");

        Assert.Equal("ZQX0XQZ 的手冊編號 ZQX1XQZ 已經發行。ZQX2XQZ", text);
        Assert.Equal(["{機型}", "{手冊編號}", "【待確認】"], keep);
        Assert.Equal("{機型} 的手冊編號 {手冊編號} 已經發行。【待確認】",
            WordTranslator.Unprotect(text, keep));
        // A translator may change case or spacing around the token.
        Assert.Equal("{機型} 已發行", WordTranslator.Unprotect("zqx 0 xqz 已發行", keep[..1]));
        Assert.Throws<InvalidOperationException>(() => WordTranslator.Unprotect("没有保护标记", keep));
        Assert.Throws<InvalidOperationException>(() => WordTranslator.Unprotect("ZQX0XQZ ZQX0XQZ ZQX1XQZ ZQX2XQZ", keep));
        Assert.Throws<InvalidOperationException>(() => WordTranslator.Unprotect("ZQX0XQZ ZQX1XQZ ZQX9XQZ", keep));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_or_cancellation_preserves_existing_output_and_removes_staging_file(bool cancelled)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ms-wordtl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var input = MakeDocx(Path.Combine(dir, "source.docx"), false, "按下啟動按鈕。");
        var output = Path.Combine(dir, "translated.docx");
        var oldOutput = Encoding.UTF8.GetBytes("existing reviewed output");
        await File.WriteAllBytesAsync(output, oldOutput);
        Exception error = cancelled ? new OperationCanceledException("cancelled") : new IOException("provider failed");

        var failure = await Record.ExceptionAsync(() =>
            new WordTranslator(new FailingProvider(error)).TranslateAsync(input, ManualLanguages.English, output));

        Assert.NotNull(failure);
        Assert.Equal(cancelled, failure is OperationCanceledException);
        Assert.Equal(oldOutput, await File.ReadAllBytesAsync(output));
        Assert.DoesNotContain(Directory.EnumerateFiles(dir), path => Path.GetFileName(path).StartsWith(".translated.docx.", StringComparison.Ordinal));
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Successful_translation_atomically_replaces_an_existing_output()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ms-wordtl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var input = MakeDocx(Path.Combine(dir, "source.docx"), false, "按下啟動按鈕。");
        var output = Path.Combine(dir, "translated.docx");
        await File.WriteAllTextAsync(output, "old");

        var result = await new WordTranslator(new FakeProvider()).TranslateAsync(input, ManualLanguages.English, output);

        Assert.Equal(output, result.OutputPath);
        Assert.Contains("[en] 按下啟動按鈕。", BodyTexts(output));
        Assert.DoesNotContain(Directory.EnumerateFiles(dir), path => Path.GetFileName(path).StartsWith(".translated.docx.", StringComparison.Ordinal));
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task A_provider_that_drops_a_protected_value_cannot_replace_the_output()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ms-wordtl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var input = MakeDocx(Path.Combine(dir, "source.docx"), false, "{機型} 操作說明書");
        var output = Path.Combine(dir, "translated.docx");
        var oldOutput = Encoding.UTF8.GetBytes("existing output");
        await File.WriteAllBytesAsync(output, oldOutput);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new WordTranslator(new DroppingTokenProvider()).TranslateAsync(input, ManualLanguages.English, output));

        Assert.Contains("未完整保留", error.Message);
        Assert.Equal(oldOutput, await File.ReadAllBytesAsync(output));
        Assert.DoesNotContain(Directory.EnumerateFiles(dir), path => Path.GetFileName(path).StartsWith(".translated.docx.", StringComparison.Ordinal));
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Text_without_letters_is_skipped()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ms-wordtl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var input = MakeDocx(Path.Combine(dir, "c.docx"), false, "12345", "——");
        var provider = new FakeProvider();

        var result = await new WordTranslator(provider).TranslateAsync(input, ManualLanguages.English);

        Assert.Equal(0, result.Sentences);
        Assert.Empty(provider.Calls);
        Assert.Equal(0, result.Paragraphs);
        Assert.True(result.Skipped > 0);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Do_not_translate_terms_are_hidden_from_the_engine_like_placeholders()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ms-wordtl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var input = MakeDocx(Path.Combine(dir, "jog.docx"), false, "按下 JOG 鍵，Tray 會前進，再按 JOG 停止。");
        var provider = new CapturingProvider();

        await new WordTranslator(provider,
                [new Term { Source = "JOG", DoNotTranslate = true }, new Term { Source = "Tray", DoNotTranslate = true }])
            .TranslateAsync(input, ManualLanguages.English);

        var sent = Assert.Single(provider.Texts);
        Assert.DoesNotContain("JOG", sent);
        Assert.DoesNotContain("Tray", sent);
        Assert.Contains("ZQX", sent);
        Assert.Equal(3, sent.Split("ZQX", StringSplitOptions.None).Length - 1);
        Assert.Contains("[en] 按下 JOG 鍵，Tray 會前進，再按 JOG 停止。", BodyTexts(Path.Combine(dir, "jog.en.docx")));
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task A_file_that_is_not_docx_is_rejected_with_a_hint()
    {
        var path = Path.Combine(Path.GetTempPath(), "ms-wordtl-old.doc");
        await File.WriteAllTextAsync(path, "not a docx");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new WordTranslator(new FakeProvider()).TranslateAsync(path, ManualLanguages.English));

        Assert.Contains(".docx", error.Message);
        File.Delete(path);
    }

    /// <summary>
    /// The whole-document path against the live batch route: paragraphs, a placeholder and a do-not-translate term, with
    /// the real provider. Skipped without MANUALSTUDIO_GT_PROXY, like the other live Google tests.
    /// </summary>
    [GoogleIntegrationFact]
    [Trait("Category", "Slow")]
    [Trait("Category", "External")]
    public async Task Live_whole_word_translation_keeps_placeholders_and_terms()
    {
        var proxy = Environment.GetEnvironmentVariable("MANUALSTUDIO_GT_PROXY");
        if (string.IsNullOrWhiteSpace(proxy))
            throw new InvalidOperationException("测试发现后 MANUALSTUDIO_GT_PROXY 已被清除，无法执行真实整份翻译测试。");

        var dir = Path.Combine(Path.GetTempPath(), "ms-wordtl-live-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var input = MakeDocx(Path.Combine(dir, "live.docx"), false,
            "按 JOG 鍵可使輸送馬達反轉。", "機型：{型號}", "確認電源指示燈已亮起。");

        using var provider = new GoogleWebTranslationProvider(new GoogleWebOptions { Proxy = proxy });
        var result = await new WordTranslator(provider, [new Term { Source = "JOG", DoNotTranslate = true }])
            .TranslateAsync(input, ManualLanguages.English);

        Assert.Equal(3, result.Sentences);
        var paragraphs = BodyTexts(result.OutputPath);
        Assert.Equal(3, result.Paragraphs);
        Assert.Contains(paragraphs, text => text.Contains("{型號}", StringComparison.Ordinal));
        Assert.Contains(paragraphs, text => text.Contains("JOG", StringComparison.Ordinal));
        Assert.All(paragraphs, text => Assert.DoesNotContain("ZQX", text, StringComparison.Ordinal));
        // Real translation happened: the source sentence no longer appears verbatim.
        Assert.DoesNotContain(paragraphs, text => text == "按 JOG 鍵可使輸送馬達反轉。");
        Directory.Delete(dir, true);
    }
}
