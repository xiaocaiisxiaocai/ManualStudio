using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using ManualStudio.AI;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Model;
using ManualStudio.Export;
using ManualStudio.Import;
using ManualStudio.Import.Word;
using ManualStudio.Ocr;
using Microsoft.Extensions.AI;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace ManualStudio.Tests;

public sealed class EngineRegressionTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("ms-engine-reg-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public void Word_binary_reader_preserves_inline_images_inside_table_cells()
    {
        // Craft a minimal valid Data-stream PNG blip record for ReadPicture(data, offset: 0).
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
        var recordLength = 16 + 1 + png.Length;
        var data = new byte[4 + 8 + recordLength];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), 0x0000); // ver/inst => 1 UID
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), 0xF01E); // PNG blip
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), (uint)recordLength);
        png.CopyTo(data, 4 + 8 + 16 + 1);

        // Two cells in one table row: cell 1 has text + inline picture (\u0001), cell 2 has text, then row-end (\u0007), then paragraph.
        const string text = "A\u0001\u0007B\u0007\u0007後文\r";
        var fcs = Enumerable.Range(0, text.Length).Select(i => (uint)i).ToArray();

        // Character run pointing \x01 (fc = 1) at picture offset 0.
        List<WordBinaryReader.Run> charRuns = [new(1u, 2u, null, 0u)];

        // Paragraph runs: cell 1 & cell 2 (fc=0..5, inTable=true, rowEnd=false), row end (fc=5..6, rowEnd=true).
        List<WordBinaryReader.Run> paraRuns =
        [
            new(0u, 5u, new WordBinaryReader.ParagraphProps(0, true, false, null, false), null),
            new(5u, 6u, new WordBinaryReader.ParagraphProps(0, true, true, null, false), null),
        ];

        var styles = new Dictionary<int, WordBinaryReader.Style>();
        var elements = WordBinaryReader.BuildElements(text, fcs, paraRuns, charRuns, styles, data);

        Assert.Equal(3, elements.Count);
        var table = Assert.IsType<DocTable>(elements[0]);
        Assert.Equal([["A", "B"]], table.Rows);
        var image = Assert.IsType<DocImage>(elements[1]);
        Assert.Equal(".png", image.Extension);
        Assert.Equal(png, image.Data);
        var after = Assert.IsType<DocParagraph>(elements[2]);
        Assert.Equal("後文", after.Text);
    }

    [Fact]
    public void Package_validation_blocks_oversized_expansion_and_excessive_entries_for_docx_and_xlsx()
    {
        var expandedZip = Path.Combine(_temp, "oversized.docx");
        using (var archive = ZipFile.Open(expandedZip, ZipArchiveMode.Create))
        {
            using var stream = archive.CreateEntry("word/document.xml", CompressionLevel.SmallestSize).Open();
            stream.Write(new byte[4096]);
        }
        // Within limit passes; over limit fails.
        WordDocumentReader.ValidatePackage(expandedZip, maxExpandedBytes: 8192);
        Assert.Throws<InvalidDataException>(() => WordDocumentReader.ValidatePackage(expandedZip, maxExpandedBytes: 1024));

        // Too many entries fails.
        var manyEntries = Path.Combine(_temp, "many.xlsx");
        using (var archive = ZipFile.Open(manyEntries, ZipArchiveMode.Create))
        {
            for (var i = 0; i < 6; i++)
                archive.CreateEntry($"xl/e{i}.xml");
        }
        Assert.Throws<InvalidDataException>(() => WordDocumentReader.ValidatePackage(manyEntries, maxPackageEntries: 5));

        // Corrupt ZIP masquerading as .xlsx fails cleanly in BomImporter.
        var fakeXlsx = Path.Combine(_temp, "corrupt.xlsx");
        File.WriteAllText(fakeXlsx, "not a zip archive");
        Assert.Throws<InvalidDataException>(() => BomImporter.ReadWorkbookWithSummary(fakeXlsx));
    }

    [Fact]
    public void Docx_exporter_force_bold_keeps_bold_headers_and_image_info_handles_bmp_edges()
    {
        // Header containing **bold** markdown must stay bold and clean (not inverted to unbold).
        var manual = new RenderedManual
        {
            Title = "表頭加粗測試",
            MachineCode = "TEST-B1",
            Sections =
            [
                new RenderedSection
                {
                    NodeId = 1,
                    Level = 1,
                    Number = "1",
                    Title = "規格",
                    Blocks = [new TableBlock { Header = ["**項目**", "內容"], Rows = [["電源", "AC220V"]] }],
                },
            ],
        };
        var docx = Path.Combine(_temp, "bold-header.docx");
        DocxExporter.Export(manual, docx, new ExportOptions { Draft = true });
        using (var doc = WordprocessingDocument.Open(docx, false))
        {
            var headerCell = doc.MainDocumentPart!.Document!.Body!.Descendants<W.TableCell>().First();
            var runs = headerCell.Descendants<W.Run>().ToList();
            Assert.NotEmpty(runs);
            Assert.Equal("項目", string.Concat(runs.Select(r => r.InnerText)));
            Assert.All(runs, r => Assert.NotNull(r.RunProperties?.Bold));
        }

        // OS/2 BMP (dibSize == 12): 16-bit width & height
        var os2Bmp = new byte[26];
        os2Bmp[0] = (byte)'B';
        os2Bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(os2Bmp.AsSpan(14), 12);
        BinaryPrimitives.WriteUInt16LittleEndian(os2Bmp.AsSpan(18), 320);
        BinaryPrimitives.WriteUInt16LittleEndian(os2Bmp.AsSpan(20), 240);
        Assert.Equal((320, 240), ImageInfo.TryRead(os2Bmp));

        // Corrupt Windows BMP with height = int.MinValue must return null instead of throwing OverflowException.
        var minHeightBmp = new byte[26];
        minHeightBmp[0] = (byte)'B';
        minHeightBmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(minHeightBmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(minHeightBmp.AsSpan(18), 100);
        BinaryPrimitives.WriteInt32LittleEndian(minHeightBmp.AsSpan(22), int.MinValue);
        Assert.Null(ImageInfo.TryRead(minHeightBmp));

        // Zero or negative width must return null.
        BinaryPrimitives.WriteInt32LittleEndian(minHeightBmp.AsSpan(18), -10);
        BinaryPrimitives.WriteInt32LittleEndian(minHeightBmp.AsSpan(22), 100);
        Assert.Null(ImageInfo.TryRead(minHeightBmp));
    }

    [Fact]
    public async Task Ai_review_batches_dynamically_reuses_cached_client_and_skips_alarm_headings()
    {
        // AiClientFactory reuses IChatClient for identical options and differentiates by model.
        var optsA = new AiOptions { Endpoint = "https://example.invalid/v1", ApiKey = "k1", Model = "m1" };
        var optsASame = new AiOptions { Endpoint = "https://example.invalid/v1 ", ApiKey = " k1", Model = "m1 " };
        var optsB = new AiOptions { Endpoint = "https://example.invalid/v1", ApiKey = "k1", Model = "m2" };
        Assert.Same(AiClientFactory.Create(optsA), AiClientFactory.Create(optsASame));
        Assert.NotSame(AiClientFactory.Create(optsA), AiClientFactory.Create(optsB));

        // ManualAssistant.ReviewAsync respects small MaxInputCharacters by splitting into multiple batches.
        var reviewCalls = 0;
        var maxPromptSeen = 0;
        var reviewClient = new FakeChatClient((msgs, _) =>
        {
            reviewCalls++;
            maxPromptSeen = Math.Max(maxPromptSeen, msgs[^1].Text.Length);
            return """{"findings":[]}""";
        });
        var tightOptions = new AiOptions { Endpoint = "https://example.invalid/v1", Model = "m1", MaxInputCharacters = 3_500 };
        var assistant = new ManualAssistant(reviewClient, tightOptions);
        var machine = new MachineContext("M-1", "測試機", [], [], new Dictionary<string, string>());
        var sections = Enumerable.Range(1, 5)
            .Select(i => new SectionText($"{i} 動作章節", new string('動', 700)))
            .ToList();
        await assistant.ReviewAsync(machine, sections);
        Assert.True(reviewCalls >= 2, $"Expected multiple review batches under tight budget, got {reviewCalls}.");
        Assert.True(maxPromptSeen <= tightOptions.MaxInputCharacters, $"Prompt length {maxPromptSeen} exceeded budget {tightOptions.MaxInputCharacters}.");

        // DraftFaultTableAsync ignores '#' sheet heading lines when counting expected alarms.
        var faultClient = new FakeChatClient("""{"rows":[{"message":"馬達過載","actions":["復歸馬達"],"source":"M100"}],"uncovered":[]}""");
        var faultAssistant = new ManualAssistant(faultClient, new AiOptions { Endpoint = "https://example.invalid/v1", Model = "m1" });
        var alarms = new SourceDocument("報警.xlsx", nameof(DocumentKind.Alarms), "## 報警清單工作表\n馬達過載");
        var draft = await faultAssistant.DraftFaultTableAsync(machine, [alarms], []);
        Assert.DoesNotContain(draft.Warnings, w => w.Contains("遺漏"));
    }

    [Fact]
    public void Log_redaction_ignores_short_secrets_and_redacts_real_secrets_and_urls()
    {
        var ex = new InvalidOperationException("failed on table with secret123 at https://api.example.test/v1/chat?key=abc");
        AppLog.ProtectException(ex, "ab", "secret123");
        var safe = AppLog.SafeText(ex.Message, ex);

        // Short 2-char secret "ab" must not corrupt normal word "table".
        Assert.Contains("table", safe);
        // Real secret and URL query string must be redacted.
        Assert.DoesNotContain("secret123", safe);
        Assert.DoesNotContain("key=abc", safe);
        Assert.Contains("[已隐藏]", safe);
        Assert.Contains("https://api.example.test", safe);
    }

    [Fact]
    public async Task Paddle_ocr_engine_dispose_is_idempotent_and_rejects_post_dispose_recognition()
    {
        var engine = new PaddleOcrEngine();
        engine.Dispose();
        engine.Dispose(); // Idempotent double-dispose must not throw.

        await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.RecognizeAsync("nonexistent.png"));
    }
}
