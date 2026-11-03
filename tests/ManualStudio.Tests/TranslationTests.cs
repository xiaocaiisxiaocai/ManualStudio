using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Google.Api.Gax.Grpc;
using TranslateTextRequest = Google.Cloud.Translate.V3.TranslateTextRequest;
using TranslateTextResponse = Google.Cloud.Translate.V3.TranslateTextResponse;
using TranslationServiceClient = Google.Cloud.Translate.V3.TranslationServiceClient;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using ManualStudio.Export;
using ManualStudio.Translation;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

/// <summary>Echoes the HTML back with a language tag, recording each request.</summary>
public sealed class FakeProvider : ITranslationProvider
{
    public List<(int Count, string From, string To)> Calls { get; } = [];
    public string Name => "Fake";

    public Task<IReadOnlyList<string>> TranslateAsync(IReadOnlyList<string> html, string sourceLanguage, string targetLanguage, CancellationToken cancellationToken = default)
    {
        Calls.Add((html.Count, sourceLanguage, targetLanguage));
        return Task.FromResult<IReadOnlyList<string>>(html.Select(h => $"[{targetLanguage}] {h}").ToList());
    }
}

public sealed class MemoryTm : ITranslationMemory
{
    public Dictionary<(string Source, string Language), TranslationEntry> Entries { get; } = [];

    public TranslationEntry? Get(string source, string language) => Entries.GetValueOrDefault((source, language));

    public void Put(string source, string language, string text, TranslationStatus status, string origin) =>
        Entries[(source, language)] = new TranslationEntry { Source = source, Language = language, Text = text, Status = status, Origin = origin };
}

public class TranslationUnitTests
{
    private static readonly Term Servo = new() { Source = "伺服", Translations = { ["en"] = "servo", ["th"] = "เซอร์โว" } };
    private static readonly Term Homing = new() { Source = "原點復歸", Aliases = ["原點複歸"], Translations = { ["en"] = "homing" } };
    private static readonly Term Origin = new() { Source = "原點", Translations = { ["en"] = "origin" } };
    private static readonly Term Jog = new() { Source = "JOG", DoNotTranslate = true };

    [Fact]
    public void Html_protection_round_trips_placeholders_markers_terms_bold_and_breaks()
    {
        const string text = "本設備使用 {電源} 電源，按 **JOG+** 鍵。【待確認】\n第二行 a<b & c";

        var html = HtmlProtection.ToHtml(text, ["JOG"]);

        Assert.Contains("<span translate=\"no\">{電源}</span>", html);
        Assert.Contains("<span translate=\"no\">【待確認】</span>", html);
        Assert.Contains("<b><span translate=\"no\">JOG</span>+</b>", html);
        Assert.Contains("<br>", html);
        Assert.Contains("a&lt;b &amp; c", html);
        Assert.Equal(text, HtmlProtection.FromHtml(html));
        Assert.Equal("Uses {電源} power.\nPress **JOG+**",
            HtmlProtection.FromHtml("Uses <span translate=\"no\">{電源}</span>  power. <br> Press <b><span translate=\"no\">JOG</span>+</b>"));
    }

    [Fact]
    public void Term_check_finds_missing_fixed_translations_and_skips_terms_inside_longer_ones()
    {
        Term[] terms = [Servo, Homing, Origin, Jog];
        Assert.Empty(TermTools.Mismatches("按此鍵可使伺服執行原點復歸。", "Makes the servo perform homing.", terms, "en"));
        Assert.Equal(["原點復歸"], TermTools.Mismatches("按此鍵可使伺服執行原點複歸。", "Makes the servo return.", terms, "en").Select(t => t.Source));
        Assert.Equal(["JOG"], TermTools.Mismatches("按住 JOG 鍵", "Hold the inching key", terms, "en").Select(t => t.Source));
        // No Thai translation for 原點復歸 yet: not counted as a mismatch.
        Assert.Empty(TermTools.Mismatches("原點復歸", "กลับ", terms, "th"));
        Assert.Equal(["JOG"], TermTools.DoNotTranslate(terms));
    }

    [Fact]
    public void Glossary_csv_lists_every_spelling_with_its_translations()
    {
        var csv = TermTools.GlossaryCsv([Homing, Jog, new Term { Source = "未翻譯" }, new Term { Source = "逗號", Translations = { ["en"] = "a, b" } }]);
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Assert.Equal("zh-TW,en,th,vi", lines[0]);
        Assert.Contains("原點復歸,homing,,", lines);
        Assert.Contains("原點複歸,homing,,", lines);
        Assert.Contains("JOG,JOG,JOG,JOG", lines);
        Assert.Contains("逗號,\"a, b\",,", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("未翻譯"));
    }

    [Fact]
    public async Task Batch_translation_skips_existing_entries_and_pivots_through_english()
    {
        var provider = new FakeProvider();
        var memory = new MemoryTm();
        memory.Put("已審核", "th", "ตรวจแล้ว", TranslationStatus.Reviewed, "人工");
        var sources = Enumerable.Range(0, 150).Select(i => $"第{i}句").Append("已審核").ToList();

        var result = await new BatchTranslator(provider, memory, []).TranslateMissingAsync(sources, ["th"], TranslationRoute.EnglishPivot);

        // English first (needed as the pivot), then Thai from English; 151 English sentences need two requests.
        Assert.Equal([(100, "zh-TW", "en"), (51, "zh-TW", "en"), (100, "en", "th"), (50, "en", "th")], provider.Calls);
        Assert.Equal(150, result.Translated["th"]);
        Assert.False(result.Translated.ContainsKey("en"));
        var thai = memory.Get("第3句", "th")!;
        Assert.Equal(("[th] [en] 第3句", TranslationStatus.Draft, "Fake（經英文）"), (thai.Text, thai.Status, thai.Origin));
        Assert.Equal("ตรวจแล้ว", memory.Get("已審核", "th")!.Text);

        provider.Calls.Clear();
        await new BatchTranslator(provider, memory, []).TranslateMissingAsync(sources, ["th"], TranslationRoute.Direct);
        Assert.Empty(provider.Calls);
    }

    private sealed class FakeGoogleClient : TranslationServiceClient
    {
        public TranslateTextRequest? Request { get; private set; }
        public bool ReturnGlossaryResults { get; set; } = true;

        public override Task<TranslateTextResponse> TranslateTextAsync(TranslateTextRequest request, CallSettings? callSettings = null)
        {
            Request = request;
            var response = new TranslateTextResponse();
            foreach (var content in request.Contents)
            {
                response.Translations.Add(new Google.Cloud.Translate.V3.Translation { TranslatedText = "plain " + content });
                if (ReturnGlossaryResults)
                    response.GlossaryTranslations.Add(new Google.Cloud.Translate.V3.Translation { TranslatedText = "glossary " + content });
            }
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task Google_provider_sends_html_with_the_glossary_and_uses_glossary_results()
    {
        var client = new FakeGoogleClient();
        var options = new GoogleTranslationOptions { CredentialsPath = "unused.json", ProjectId = "p1", UseGlossary = true };

        var results = await new GoogleTranslationProvider(options, client).TranslateAsync(["<b>原點</b>"], "zh-TW", "th");

        Assert.Equal(["glossary <b>原點</b>"], results);
        var request = client.Request!;
        Assert.Equal(("projects/p1/locations/us-central1", "zh-TW", "th", "text/html"),
            (request.Parent, request.SourceLanguageCode, request.TargetLanguageCode, request.MimeType));
        Assert.Equal("projects/p1/locations/us-central1/models/general/nmt", request.Model);
        Assert.Equal("projects/p1/locations/us-central1/glossaries/manualstudio-terms", request.GlossaryConfig.Glossary);

        var plain = await new GoogleTranslationProvider(new GoogleTranslationOptions { CredentialsPath = "x", ProjectId = "p1" }, client).TranslateAsync(["a"], "zh-TW", "en");
        Assert.Equal(["plain a"], plain);
        Assert.Null(client.Request!.GlossaryConfig);
        Assert.Contains("密钥", new GoogleTranslationOptions().Problem);

        client.ReturnGlossaryResults = false;
        var incomplete = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new GoogleTranslationProvider(options, client).TranslateAsync(["a"], "zh-TW", "en"));
        Assert.Contains("术语表译文数量不完整", incomplete.Message);
    }

    private sealed class DictionaryLookup(string language, Dictionary<string, TranslationHit> hits) : ITranslationLookup
    {
        public string Language => language;
        public TranslationHit? Find(string source, SegmentKind kind) => hits.GetValueOrDefault(source);
    }

    [Fact]
    public void Renderer_shows_translations_keeps_screen_text_and_reports_gaps()
    {
        var store = new InMemoryModuleStore();
        var machine = TestData.Machine(1, "CSZR-103C");
        machine.Variables["電源"] = "3相 380V";
        var text = store.Add(TestData.Text("safety", "安全", ModuleScope.Builtin, "本設備使用 {電源} 電源。", "未翻譯的句子。", "Model {型號}"));
        var screen = store.Add(new Module
        {
            Key = "hmi", Title = "自動畫面", Type = ModuleType.Screen, Scope = ModuleScope.Machine, MachineId = 1,
            Blocks = [new ScreenBlock { Asset = "a.jpg", Elements = [new ScreenElement { Label = "原點複歸", LabelEn = "HOME", Description = "回原點。" }, new ScreenElement { Label = "JOG+", Description = "前進。" }] }],
        });
        var bom = store.Add(new Module
        {
            Key = "bom", Title = "電料清單", Type = ModuleType.Bom, Scope = ModuleScope.Machine, MachineId = 1,
            Blocks = [new TableBlock { Header = ["元件編碼", "物件說明"], Rows = [["C-1", "電磁閥"]] }],
        });
        var manual = new Manual { Title = "{型號} 說明書", ManualNo = "X" };
        var chapter = ManualTree.AddChapter(manual, null, "安全與預防");
        ManualTree.AddModule(manual, chapter, text);
        ManualTree.AddModule(manual, null, screen);
        ManualTree.AddModule(manual, null, bom);
        var hits = new Dictionary<string, TranslationHit>
        {
            ["{型號} 說明書"] = new("{型號} Manual", true, 0),
            ["安全與預防"] = new("Safety", true, 0),
            ["安全"] = new("Basics", true, 0),
            ["本設備使用 {電源} 電源。"] = new("This machine uses {電源} power.", false, 1),
            ["3相 380V"] = new("3-phase 380V", true, 0),
            ["測試機"] = new("Test machine", true, 0),
            ["自動畫面"] = new("Auto screen", true, 0),
            ["原點複歸"] = new("Homing", true, 0),
            ["回原點。"] = new("Returns to origin.", true, 0),
            ["前進。"] = new("Forward.", true, 0),
            ["電料清單"] = new("Electrical parts", true, 0),
            ["元件編碼"] = new("Part No.", true, 0),
            ["物件說明"] = new("Description", true, 0),
        };

        var result = new ManualRenderer(store).Render(manual, TestData.Lineage(machine),
            new RenderOptions { Translations = new DictionaryLookup("en", hits) });
        var sections = result.Manual.AllSections().ToList();

        Assert.Equal(("en", "CSZR-103C Manual"), (result.Manual.Language, result.Manual.Title));
        Assert.Equal(["Safety", "Basics", "Auto screen", "Electrical parts"], sections.Select(s => s.Title));
        Assert.Equal(["This machine uses 3-phase 380V power.", "未翻譯的句子。", "Model CSZR-103C"],
            sections[1].Blocks.OfType<ParagraphBlock>().Select(p => p.Text));
        var element = sections[2].Blocks.OfType<ScreenBlock>().Single().Elements[0];
        Assert.Equal(("原點複歸", "Homing", "Returns to origin."), (element.Label, element.TranslatedLabel, element.Description));
        var table = sections[3].Blocks.OfType<TableBlock>().Single();
        Assert.Equal(["Part No.", "Description"], table.Header);
        Assert.Equal("電磁閥", table.Rows[0][1]);

        Assert.Contains(result.Issues, i => i.Code == "translation.missing" && i.Message.Contains("「安全」有 1 句"));
        Assert.Contains(result.Issues, i => i.Code == "translation.term" && i.Message.Contains("「安全」有 1 處"));
        Assert.Contains(result.Issues, i => i.Code == "translation.draft" && i.Message.Contains("「安全」有 1 句"));
        Assert.DoesNotContain(result.Issues, i => i.Code == "translation.missing" && i.Message.Contains("電料清單"));
        Assert.DoesNotContain(result.Issues, i => i.Code == "translation.variable");
    }
}

/// <summary>Translating the seeded sample manual end to end with a fake provider.</summary>
public sealed class TranslationIntegrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-tr-").FullName;
    private readonly ManualService _manuals;
    private readonly TranslationService _translation;
    private readonly TermService _terms;
    private readonly AssetStore _assets;
    private readonly Manual _manual;

    public TranslationIntegrationTests()
    {
        var paths = new AppPaths(_root);
        var factory = new DataContextFactory(paths);
        _assets = new AssetStore(paths);
        var settings = new SettingsService(factory);
        _manuals = new ManualService(factory, settings, _assets);
        _translation = new TranslationService(factory, settings);
        _terms = new TermService(factory);
        DataBootstrap.Initialize(paths, factory, _assets, SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory));
        var machine = new MachineService(factory).List().Single();
        var built = _manuals.Create(machine.Id, _manuals.Templates().Single().Id, "{機型名稱} {型號} 操作說明書", "SAA-103C-OM-001");
        _manual = _manuals.Load(built.Manual.Id)!;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Sample_manual_translates_renders_and_exports_in_every_language()
    {
        Assert.Equal(29, _terms.List().Count);
        var segments = _translation.Segments(_manual);
        Assert.True(segments.Count > 200, $"{segments.Count} segments");
        Assert.Contains(segments, s => s.Segment.Kind == SegmentKind.ScreenLabel && s.Segment.Text == "置載強制完tray");
        Assert.Contains(segments, s => s.Segment.Kind == SegmentKind.Variable && s.Segment.Text == "TRAY式雙工位收放板機");
        Assert.DoesNotContain(segments, s => s.Segment.Text.Contains("電磁閥座"));
        Assert.Contains(_manuals.Render(_manual, "en").Issues, i => i.Code == "translation.missing");

        var provider = new FakeProvider();
        var result = await _translation.TranslateMissingAsync(_manual, ManualLanguages.Targets, TranslationRoute.Direct, provider, "tester");
        Assert.Equal(segments.Count, result.Translated["vi"]);
        var again = await _translation.TranslateMissingAsync(_manual, ManualLanguages.Targets, TranslationRoute.Direct, provider, "tester");
        Assert.All(again.Translated.Values, n => Assert.Equal(0, n));

        var thai = _manuals.Render(_manual, "th");
        Assert.DoesNotContain(thai.Issues, i => i.Code is "translation.missing" or "translation.variable");
        Assert.Contains(thai.Issues, i => i.Code == "translation.draft");
        Assert.DoesNotContain(thai.Issues, i => i.Code.StartsWith("review."));
        Assert.StartsWith("[th]", thai.Manual.Title);
        Assert.Contains(thai.Manual.Glossary, g => g.Term == "伺服" && g.Translation == "เซอร์โว");
        Assert.Contains(_manuals.Render(_manual).Manual.Glossary, g => g.Term == "JOG" && g.Definition!.StartsWith("寸動"));

        var output = Path.Combine(_root, "th.docx");
        DocxExporter.Export(thai.Manual, output, new ExportOptions { ResolveAsset = name => _assets.Exists(name) ? _assets.GetPath(name) : null });
        using var document = WordprocessingDocument.Open(output, false);
        var errors = new OpenXmlValidator().Validate(document).Take(3).Select(e => e.Description).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        var body = document.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.Contains("ภาคผนวก: อภิธานศัพท์", body);
        Assert.Contains("ข้อความบนหน้าจอ", body);
        Assert.Contains("置載強制完tray", body);
    }

    [Fact]
    public async Task Review_workbook_round_trip_marks_edits_as_reviewed()
    {
        await _translation.TranslateMissingAsync(_manual, ["th"], TranslationRoute.Direct, new FakeProvider(), "tester");
        var path = Path.Combine(_root, "review-th.xlsx");
        var count = _translation.ExportReview(_manual, "th", path);
        Assert.True(count > 200);

        string editedSource, confirmedSource;
        using (var workbook = new XLWorkbook(path))
        {
            var sheet = workbook.Worksheets.First();
            editedSource = sheet.Cell(4, 3).GetString();
            sheet.Cell(4, 5).Value = "ฉบับแก้ไข";
            confirmedSource = sheet.Cell(5, 3).GetString();
            sheet.Cell(5, 6).Value = "已審核";
            sheet.Cell(6, 3).Value = "原文被改動";
            sheet.Cell(6, 5).Value = "x";
            workbook.Save();
        }

        var imported = _translation.ImportReview(path, "reviewer");
        Assert.Equal(("th", 1, 2, 1), (imported.Language, imported.Updated, imported.Reviewed, imported.Skipped));
        var rows = _translation.Segments(_manual).ToDictionary(r => r.Segment.Text);
        Assert.Equal(("ฉบับแก้ไข", TranslationStatus.Reviewed), (rows[editedSource].Translations["th"]!.Text, rows[editedSource].Translations["th"]!.Status));
        Assert.Equal(TranslationStatus.Reviewed, rows[confirmedSource].Translations["th"]!.Status);
        Assert.Throws<InvalidDataException>(() => _translation.ImportReview(CreateForeignWorkbook(), null));
    }

    private string CreateForeignWorkbook()
    {
        var path = Path.Combine(_root, "foreign.xlsx");
        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("x").Cell(1, 1).Value = "something else";
        workbook.SaveAs(path);
        return path;
    }

    [Fact]
    public void Term_base_round_trips_through_excel()
    {
        var path = Path.Combine(_root, "terms.xlsx");
        _terms.ExportWorkbook(path);
        using (var workbook = new XLWorkbook(path))
        {
            var sheet = workbook.Worksheets.First();
            var row = sheet.RowsUsed().First(r => r.Cell(1).GetString() == "拍板");
            row.Cell(4).Value = "การตบจัดแนว";
            sheet.Cell(sheet.LastRowUsed()!.RowNumber() + 1, 1).Value = "新術語";
            workbook.Save();
        }

        var (added, updated) = _terms.ImportWorkbook(path, "tester");

        Assert.Equal((1, 29), (added, updated));
        Assert.Equal("การตบจัดแนว", _terms.List("拍板").Single().Translations["th"]);
        Assert.Equal(["原點複歸"], _terms.List("原點復歸").Single().Aliases);
        Assert.Throws<InvalidOperationException>(() => _terms.Save(new Term { Source = "原點複歸" }, null));
    }

    [Fact]
    public void Term_aliases_cannot_collide_and_a_failed_workbook_import_is_atomic()
    {
        Assert.Throws<InvalidOperationException>(() =>
            _terms.Save(new Term { Source = "测试术语", Aliases = ["伺服"] }, "tester"));

        var before = _terms.List().Count;
        var path = Path.Combine(_root, "terms-atomic.xlsx");
        _terms.ExportWorkbook(path);
        using (var workbook = new XLWorkbook(path))
        {
            var sheet = workbook.Worksheets.First();
            var row = sheet.LastRowUsed()!.RowNumber() + 1;
            sheet.Cell(row, 1).Value = "事务内新增";
            sheet.Cell(row + 1, 1).Value = "事务内冲突";
            sheet.Cell(row + 1, 2).Value = "伺服";
            workbook.Save();
        }

        Assert.Throws<InvalidOperationException>(() => _terms.ImportWorkbook(path, "tester"));
        Assert.Equal(before, _terms.List().Count);
        Assert.Empty(_terms.List("事务内新增"));
    }
}

public sealed class SimilarSentenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-similar-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private static TranslationEntry Entry(string source, string text, TranslationStatus status = TranslationStatus.Draft) =>
        new() { Source = source, Language = "en", Text = text, Status = status };

    [Fact]
    public void The_closest_translated_sentence_is_suggested()
    {
        var index = new SimilarSentences(
        [
            Entry("按此鍵可使輸送馬達正轉。", "Press to run the conveyor motor forward."),
            Entry("按此鍵可使輸送馬達正轉！", "Reviewed wording.", TranslationStatus.Reviewed),
            Entry("完全不同的另一個句子內容", "Something else."),
            Entry("按此鍵可使升降伺服回原點。", ""),
        ]);

        var suggestion = index.Find("按此鍵可使輸送馬達反轉。")!;

        Assert.True(suggestion.Similarity >= SimilarSentences.MinSimilarity);
        Assert.StartsWith("按此鍵可使輸送馬達正轉", suggestion.Source);
        Assert.Null(index.Find("溫度"));
        Assert.Null(index.Find("加熱器溫度上限設定值"));
        Assert.Null(index.Find("按此鍵可使升降伺服回原點。"));

        // Equally similar: the reviewed translation wins.
        var tie = new SimilarSentences([Entry("ABCDEFGH1", "draft"), Entry("ABCDEFGH2", "reviewed", TranslationStatus.Reviewed)]);
        Assert.Equal("reviewed", tie.Find("ABCDEFGH3")!.Text);
    }

    [Fact]
    public void Changed_sentences_of_a_manual_get_the_old_translation_as_a_suggestion()
    {
        var paths = new AppPaths(_root);
        var factory = new DataContextFactory(paths);
        var assets = new AssetStore(paths);
        var settings = new SettingsService(factory);
        var manuals = new ManualService(factory, settings, assets);
        var translation = new TranslationService(factory, settings);
        DataBootstrap.Initialize(paths, factory, assets, SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory));
        var machine = new MachineService(factory).List().Single();
        var manual = manuals.Load(manuals.Create(machine.Id, manuals.Templates().Single().Id, "M", "No").Manual.Id)!;
        var sentence = translation.Segments(manual).Select(r => r.Segment.Text).First(t => t.Length >= 16 && !t.Contains('{'));
        var oldWording = sentence[..^2] + "了" + sentence[^1];
        translation.Save(oldWording, "en", "OLD TRANSLATION", TranslationStatus.Reviewed, "人工", "tester");
        translation.Save(sentence, "th", "แปลแล้ว", TranslationStatus.Draft, "人工", "tester");

        var row = translation.Segments(manual).Single(r => r.Segment.Text == sentence);

        var suggestion = row.Suggestions["en"];
        Assert.Equal((oldWording, "OLD TRANSLATION", true), (suggestion.Source, suggestion.Text, suggestion.Reviewed));
        Assert.False(row.Suggestions.ContainsKey("th"));

        var cell = new ManualStudio.Desktop.ViewModels.TranslationCellViewModel("en", sentence, null, [], suggestion);
        Assert.True(cell.HasSuggestion);
        cell.UseSuggestion();
        Assert.Equal("OLD TRANSLATION", cell.Text);
        Assert.False(cell.Reviewed);
        Assert.True(cell.IsDirty);
        Assert.False(cell.HasSuggestion);
    }
}
