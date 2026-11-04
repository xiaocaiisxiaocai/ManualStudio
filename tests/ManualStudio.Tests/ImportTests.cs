using ClosedXML.Excel;
using System.Reflection;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using ManualStudio.Export;
using ManualStudio.Import;
using ManualStudio.Import.Word;
using ManualStudio.Review;
using Microsoft.Data.Sqlite;
using V = DocumentFormat.OpenXml.Vml;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace ManualStudio.Tests;

/// <summary>Reference import of the real sample manual, BOM import from Excel, label seed and screenshot callouts.</summary>
public sealed class ImportTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-import-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly AssetStore _assets;
    private readonly ManualService _manuals;
    private readonly MachineService _machines;
    private readonly LibraryService _library;
    private readonly LabelService _labels;
    private readonly ImportService _import;
    private readonly SettingsService _settings;

    public ImportTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        _assets = new AssetStore(_paths);
        _settings = new SettingsService(_factory);
        _manuals = new ManualService(_factory, _settings, _assets);
        _machines = new MachineService(_factory);
        _library = new LibraryService(_factory);
        _labels = new LabelService(_factory);
        _import = new ImportService(_factory, _assets, _library);
        DataBootstrap.Initialize(_paths, _factory, _assets, SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private static string SamplePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ManualStudio.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "samples", "CSZR-103C-sample.doc");
    }

    [Fact]
    public void Native_doc_reader_extracts_headings_tables_and_pictures()
    {
        var elements = WordDocumentReader.Read(SamplePath());

        var paragraphs = elements.OfType<DocParagraph>().ToList();
        Assert.Equal(32, paragraphs.Count(p => p.IsToc));
        Assert.Contains(paragraphs, p => p.HeadingLevel == 2 && p.Text.StartsWith("3.1.4"));
        Assert.Equal(29, elements.OfType<DocImage>().Count());
        Assert.All(elements.OfType<DocImage>(), i => Assert.True(i.Data.Length > 1000));
        var bom = elements.OfType<DocTable>().Single(t => t.Rows.Count > 600);
        Assert.Equal(["元件編碼", "物件說明", "Un"], bom.Rows[0]);
        Assert.Equal(663, bom.Rows.Count);
    }

    [Fact]
    public void Compressed_doc_text_uses_windows_1252_punctuation()
    {
        var decode = typeof(WordBinaryReader).GetMethod("Cp1252", BindingFlags.Static | BindingFlags.NonPublic)!;
        char Decode(byte value) => (char)decode.Invoke(null, [value])!;

        Assert.Equal('€', Decode(0x80));
        Assert.Equal('‘', Decode(0x91));
        Assert.Equal('’', Decode(0x92));
    }

    [Fact]
    public void Recoverable_doc_parser_failures_are_eligible_for_libreoffice_fallback()
    {
        var recoverable = typeof(WordDocumentReader).GetMethod("IsRecoverableParseFailure", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool IsRecoverable(Exception exception) => (bool)recoverable.Invoke(null, [exception])!;

        Assert.True(IsRecoverable(new EndOfStreamException()));
        Assert.True(IsRecoverable(new OverflowException()));
        Assert.False(IsRecoverable(new IOException()));
        Assert.False(IsRecoverable(new OperationCanceledException()));
    }

    [Fact]
    public void Adjacent_tables_stay_separate_even_when_their_headers_match()
    {
        var independent = StructureBuilder.Build(
        [
            new DocTable([["項目", "內容"], ["A", "1"]]),
            new DocTable([["名稱", "說明"], ["B", "2"]]),
        ], "tables.docx");
        Assert.Equal(2, independent.Sections.Single().Blocks.OfType<TableBlock>().Count());

        var sameHeaders = StructureBuilder.Build(
        [
            new DocTable([["項目", "內容"], ["A", "1"]]),
            new DocTable([["項目", "內容"], ["B", "2"]]),
        ], "tables.docx");
        var tables = sameHeaders.Sections.Single().Blocks.OfType<TableBlock>().ToList();
        Assert.Equal(2, tables.Count);
        Assert.Equal([["A", "1"]], tables[0].Rows);
        Assert.Equal([["B", "2"]], tables[1].Rows);
    }

    [Fact]
    public void Sequential_numbered_table_pages_are_rejoined()
    {
        var document = StructureBuilder.Build(
        [
            new DocTable([["項目", "故障", "處理"], ["1", "A", "a"], ["2", "B", "b"]]),
            new DocTable([["3", "C", "c"], ["4", "D", "d"]]),
        ], "table-pages.doc");

        var table = Assert.Single(document.Sections.Single().Blocks.OfType<TableBlock>());
        Assert.Equal(["項目", "故障", "處理"], table.Header);
        Assert.Equal(4, table.Rows.Count);
        Assert.Equal("4", table.Rows[^1][0]);
    }

    [Fact]
    public void Docx_reader_preserves_pictures_placed_inside_table_cells()
    {
        var path = Path.Combine(_root, "table-picture.docx");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAC0lEQVR42mNgQAcAAAkAAX8vBzIAAAAASUVORK5CYII=");
        using (var document = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            var image = main.AddImagePart(ImagePartType.Png);
            using (var stream = new MemoryStream(png))
                image.FeedData(stream);
            var id = main.GetIdOfPart(image);
            var picture = new W.Picture(new V.Shape(new V.ImageData { RelationshipId = id }));
            main.Document = new W.Document(new W.Body(new W.Table(new W.TableRow(new W.TableCell(
                new W.Paragraph(new W.Run(new W.Text("图示"), picture)))))));
        }

        var elements = DocxReader.Read(path);

        Assert.Single(elements.OfType<DocTable>());
        var extracted = Assert.Single(elements.OfType<DocImage>());
        Assert.Equal(".png", extracted.Extension);
        Assert.Equal(png, extracted.Data);
    }

    [Fact]
    public void Structure_builder_rebuilds_sections_screens_and_variables()
    {
        var document = StructureBuilder.Build(WordDocumentReader.Read(SamplePath()), "sample.doc");
        var sections = document.AllSections().ToList();

        Assert.Equal(["前言", "安全與預防", "動作概述", "人機介面操作說明", "故障訊息及排除方法", "維護與保養", "耗材清單"],
            document.Sections.Select(s => s.Title));
        // 3.1.3–3.1.10, 3.1.12, 3.1.13; the others have no "名稱：說明" lines.
        Assert.Equal(10, sections.Count(s => s.Type == ModuleType.Screen));
        Assert.Equal(2, sections.Single(s => s.Title == "手動畫面六").Blocks.OfType<ScreenBlock>().Single().Elements.Count);
        Assert.Contains(sections, s => s.Title == "規格參數");
        Assert.Contains(sections, s => s.Title == "螢幕的切換");

        var manualTwo = sections.Single(s => s.Title == "手動畫面二").Blocks.OfType<ScreenBlock>().Single();
        Assert.Equal(13, manualTwo.Elements.Count);
        Assert.Equal(["橫移伺服", "升降伺服"], manualTwo.Elements.Select(e => e.Group).Distinct());
        Assert.Equal(ElementKind.Display, sections.Single(s => s.Title == "自動畫面").Blocks.OfType<ScreenBlock>().Single().Elements[0].Kind);

        var faults = sections.Single(s => s.Title == "故障訊息原因及處理方法");
        Assert.Equal(ModuleType.FaultTable, faults.Type);
        Assert.Equal(9, faults.Blocks.OfType<TableBlock>().Single().Rows.Count);
        Assert.Equal(ModuleType.SignalLight, sections.Single(s => s.Title == "三色燈訊號").Type);
        var parts = sections.Single(s => s.Title == "機構件清單").Blocks.OfType<TableBlock>().Single();
        Assert.Equal(["元件編碼", "物件說明"], parts.Header);
        Assert.Equal(662, parts.Rows.Count);

        Assert.Contains(document.Replacements, r => r.Original == "CSZR-1102L" && r.Variable == "型號");
        Assert.Contains(document.Models, model => model.Original == "CSZR-1102L" && model.Variable == "型號");
        Assert.Equal(["AC220V", "3相 380V 50HZ"], document.DetectedValues["電源"]);
        Assert.Equal(["0.6 MPa"], document.DetectedValues["氣壓"]);
        var powerFindingSections = document.Findings.Where(finding => finding.Code == "variable.power.multiple")
            .Select(finding => finding.Section).ToHashSet();
        var powerSections = sections.Where(section => powerFindingSections.Contains(section.Title)).ToList();
        Assert.NotEmpty(powerSections);
        Assert.All(powerSections, section =>
            Assert.Contains(section.Blocks.OfType<NoticeBlock>(), notice => notice.Text.StartsWith("【待確認】")));
        var retainedPowerText = string.Join("\n", powerSections.Select(section => section.PlainText));
        Assert.Contains("AC220V", retainedPowerText);
        Assert.Contains("3相 380V 50HZ", retainedPowerText);
        Assert.DoesNotContain(powerSections.SelectMany(section => section.Blocks).SelectMany(block => block.Texts()),
            text => text.Contains("{電源}"));
        Assert.Contains(document.Findings, finding => finding.Code == "variable.power.multiple");
        Assert.DoesNotContain(document.Replacements, replacement => replacement.Variable == "電源");
    }

    [Fact]
    public void Proofreading_the_unmodified_sample_finds_its_known_errors()
    {
        var lineage = _machines.Lineage(_machines.List().Single().Id);
        var document = StructureBuilder.Build(WordDocumentReader.Read(SamplePath()), "sample.doc",
            new ImportOptions { ConvertToTaiwan = false, DetectVariables = false });
        var rendered = new RenderedManual
        {
            Sections = document.AllSections().Select(s => new RenderedSection { Title = s.Title, Blocks = s.Blocks, ModuleType = s.Type }).ToList(),
        };

        var issues = Proofreader.Check(rendered, lineage, new ProofreadOptions());
        string All(string code) => string.Join("\n", issues.Where(i => i.Code == code).Select(i => i.Message));

        Assert.Contains("CSZR-1102L", All("review.model-residue"));
        Assert.Contains("「單位產量」「NG產量」", All("review.duplicate-description"));
        Assert.Contains("放Tray位", All("review.other-label") + All("review.opposite"));
        Assert.Contains("「置載強制滿tray」的說明寫的是「空載」", All("review.opposite"));
        Assert.NotEmpty(All("review.simplified"));
    }

    [Fact]
    public void Reference_import_creates_a_manual_reusing_library_modules()
    {
        var machine = _machines.List().Single();
        var lineage = _machines.Lineage(machine.Id);
        var assetsBeforeRead = AssetFiles();
        var document = _import.ReadDocument(SamplePath());
        Assert.True(assetsBeforeRead.SetEquals(AssetFiles()));
        Assert.NotEmpty(document.Images);
        Assert.All(document.AllSections().SelectMany(s => s.Blocks).SelectMany(block => block switch
        {
            ImageBlock image => new[] { image.Asset },
            ScreenBlock { Asset: not null } screen => new[] { screen.Asset },
            _ => [],
        }), asset => Assert.True(document.Images.ContainsKey(asset)));

        var decisions = document.AllSections().Select(section =>
        {
            var best = _import.Candidates(section, lineage).FirstOrDefault();
            return new ImportDecision(section, ReferenceMatcher.DefaultAction(section, best), best?.Module.Id);
        }).ToList();
        var basic = decisions.Single(d => d.Section.Title == "基本安全知識");
        Assert.Equal(ImportAction.UseLibrary, basic.Action);
        Assert.Equal("safety.basic", _library.Get(basic.ModuleId!.Value)!.Key);
        var autoScreen = decisions.Single(d => d.Section.Title == "自動畫面");
        Assert.Equal("hmi.auto", _library.Get(autoScreen.ModuleId!.Value)!.Key);

        var result = _import.CreateManual(document, machine.Id, "{型號} 參照匯入", "IMP-1", decisions, fillVariables: true, "tester");
        Assert.Contains(result.Notes, n => n.Contains("「電源」有多個不同的值"));
        Assert.Contains(result.Notes, n => n.Contains("CSZR-1102L"));

        var manual = _manuals.Load(result.Manual.Id)!;
        var render = _manuals.Render(manual);
        Assert.Contains(render.Issues, issue => issue.Code == "content.pending" && ReleaseRules.Blocks(issue));
        Assert.DoesNotContain(render.Issues, issue => issue.Code == "asset.missing");
        Assert.Equal("CSZR-103C 參照匯入", render.Manual.Title);
        var titles = render.Manual.AllSections().Select(s => s.Heading).ToList();
        Assert.Contains("前言", titles);
        Assert.Contains("4.1 故障訊息及排除方法概述", titles);
        // The old model code only survives inside the seed's own 【待確認】 notes, never in imported text.
        Assert.DoesNotContain(render.Manual.AllSections().SelectMany(s => s.Blocks).SelectMany(b => b.Texts()),
            t => t.Contains("CSZR-1102L") && !t.Contains("【待確認】"));
    }

    private HashSet<string> AssetFiles() => Directory.Exists(_paths.AssetsDir)
        ? Directory.EnumerateFiles(_paths.AssetsDir).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
        : [];

    [Fact]
    public void Bom_is_read_from_excel_and_versioned_on_reimport()
    {
        var path = Path.Combine(_root, "bom.xlsx");
        using (var workbook = new XLWorkbook())
        {
            var sheet = workbook.AddWorksheet("BOM");
            sheet.Cell(1, 1).Value = "CSZR-103C 物料清單";
            sheet.Cell(3, 1).Value = "序號";
            sheet.Cell(3, 2).Value = "料號";
            sheet.Cell(3, 3).Value = "品名規格";
            sheet.Cell(3, 4).Value = "數量";
            sheet.Cell(4, 2).Value = "C-CSZR103C1BA1R";
            sheet.Cell(4, 3).Value = "TRAY收放板機-機架機構R";
            sheet.Cell(4, 4).Value = 1;
            sheet.Cell(5, 2).Value = "C-CSZR103C40A1";
            sheet.Cell(5, 3).Value = "TRAY式雙工位收機_組合輸送機構";
            sheet.Cell(5, 4).Value = 2;
            workbook.SaveAs(path);
        }

        var table = BomImporter.Read(path);
        Assert.Equal(["元件編碼", "物件說明", "數量"], table.Header);
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal(["機架機構R", "組合輸送機構"], BomImporter.Mechanisms(table));

        var machineId = _machines.List().Single().Id;
        var module = _import.ImportBom(machineId, table, "bom.mechanical", "機構件清單", "tester");
        Assert.Equal(2, module.Version);
        Assert.Equal(2, ((TableBlock)module.Blocks.Single()).Rows.Count);
        var created = _import.ImportBom(machineId, table, "bom.purchased", "外購件清單", "tester");
        Assert.Equal(1, created.Version);
        Assert.Equal(3, _import.MachineBomModules(machineId).Count);
        Assert.Throws<InvalidDataException>(() => BomImporter.Read(CreateWorkbookWithoutHeader()));
    }

    private string CreateWorkbookWithoutHeader()
    {
        var path = Path.Combine(_root, "empty.xlsx");
        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("S").Cell(1, 1).Value = "nothing";
        workbook.SaveAs(path);
        return path;
    }

    [Fact]
    public void Label_library_is_seeded_and_collected_entries_keep_history()
    {
        Assert.Equal(96, _labels.List().Count);
        Assert.Equal(25, _labels.Patterns().Count);
        Assert.Contains("English", _settings.OcrIgnore());

        var lookup = _labels.Lookup("原點復歸", null);
        Assert.Equal("原點複歸", lookup.Exact!.Label);
        var many = _labels.LookupMany(["原點復歸", "JOG+"], null);
        Assert.Equal(2, many.Count);
        Assert.NotNull(many["JOG+"].Exact);
        Assert.Equal(["放板時間", "積板時間"], _labels.Lookup("精板時間", null).Similar.Select(e => e.Label).Order());
        // Two equally close entries: the slip is ambiguous, so the sentence template is used instead.
        Assert.Equal(Language.LabelSource.Pattern, LabelSourceOf("精板時間"));
        Assert.Equal(Language.LabelSource.LibraryFuzzy, LabelSourceOf("料号號設定"));

        var entry = _labels.Save(new LabelEntry { Label = "空載收tray產量", Kind = ElementKind.Display, Description = "此處顯示空載收 tray 的數量。" }, "tester");
        entry.Description = "此處顯示空載平臺收取的 tray 數量。";
        var updated = _labels.Save(entry, "tester");
        Assert.Equal("此處顯示空載收 tray 的數量。", updated.History.Single().Description);
        _labels.AddAlias(entry.Id, "空載收Tray產量", "tester");
        Assert.Equal(LabelSourceOf("空載收Tray產量"), Language.LabelSource.Library);

        // A compatibility row projected from a knowledge release is read-only through the legacy label page.
        var projected = _labels.Save(new LabelEntry
        {
            Label = "知識投影測試", Description = "由知識發布維護", Notes = "知识发布投影 ctx:generic",
        }, "tester");
        projected.Description = "人工改寫";
        Assert.True(LabelService.IsProjected(projected));
        Assert.Throws<InvalidOperationException>(() => _labels.Save(projected, "tester"));

        // Databases created before the label library existed receive it on the next start.
        using (var db = _factory.Create())
        {
            db.LabelEntries.RemoveRange(db.LabelEntries);
            db.LabelPatterns.RemoveRange(db.LabelPatterns);
            db.SaveChanges();
        }
        DataBootstrap.Initialize(_paths, _factory, _assets, SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory));
        Assert.Equal(96, _labels.List().Count);
    }

    private Language.LabelSource? LabelSourceOf(string label) => _labels.Matcher().Suggest(label)?.Source;

    [Fact]
    public void Screens_with_located_elements_export_with_numbered_callouts()
    {
        var seed = SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory)!;
        var screen = new ScreenBlock
        {
            Asset = "cszr103c-auto.jpg",
            Elements =
            [
                new ScreenElement { Label = "設備狀態", Description = "狀態", Box = new PixelBox(10, 91, 72, 22) },
                new ScreenElement { Label = "總產量", Description = "產量" },
            ],
        };
        var manual = new RenderedManual { Title = "t", Sections = [new RenderedSection { Title = "自動畫面", Level = 1, Blocks = [screen] }] };
        var output = Path.Combine(_root, "callouts.docx");

        DocxExporter.Export(manual, output, new ExportOptions { ResolveAsset = name => Path.Combine(seed, "assets", name) });

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator().Validate(document));
        var image = document.MainDocumentPart!.ImageParts.Single();
        Assert.Equal("image/png", image.ContentType);
        using var stream = image.GetStream();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        Assert.Equal((800, 480), ImageInfo.TryRead(copy.ToArray()));
    }
}

/// <summary>Failure and edge cases of the Word reader that used to lose content or surface raw exceptions.</summary>
public sealed class WordImportRobustnessTests
{
    [Fact]
    public void Text_in_a_table_nested_inside_a_cell_is_kept()
    {
        var path = Path.Combine(Path.GetTempPath(), "ms-nested-" + Guid.NewGuid().ToString("N")[..8] + ".docx");
        try
        {
            using (var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
            {
                var main = document.AddMainDocumentPart();
                main.Document = new W.Document(new W.Body(
                    new W.Table(
                        new W.TableRow(
                            new W.TableCell(
                                new W.Paragraph(new W.Run(new W.Text("外層"))),
                                new W.Table(
                                    new W.TableRow(
                                        new W.TableCell(new W.Paragraph(new W.Run(new W.Text("內層")))))))))));
            }

            var table = Assert.Single(WordDocumentReader.Read(path).OfType<DocTable>());

            Assert.Contains("外層", table.Rows[0][0]);
            Assert.Contains("內層", table.Rows[0][0]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_corrupt_docx_is_reported_with_a_readable_message()
    {
        var path = Path.Combine(Path.GetTempPath(), "ms-broken-" + Guid.NewGuid().ToString("N")[..8] + ".docx");
        try
        {
            File.WriteAllBytes(path, [0x50, 0x4B, 0x03, 0x04, 0x00, 0x01, 0x02]);

            var error = Assert.Throws<InvalidDataException>(() => WordDocumentReader.Read(path));

            Assert.Contains("docx", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("另存", error.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
