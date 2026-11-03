using System.Security.Cryptography;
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
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

internal static class RealManualFiles
{
    public const string CombinedName = "2106683-1 CSL(U)F-2200HD操作說明書改機型CSLF-200HC+CSUF-200HC.doc";
    public const string SingleName = "2106697-1 CSLR-6606（TH）操作說明書改機型CSLR-605C.doc";
    public const string CombinedHash = "4F1B3334AF8F15EE356C59ACCFFC20F51FF0EF368976E635C26FA9D2A6A48535";
    public const string SingleHash = "E91EBC350D7AA509911E1C411A469F7829B54D0BBB9A3561E4F2FF4F6CBDD827";

    public static string DirectoryPath() => Environment.GetEnvironmentVariable("MANUALSTUDIO_REAL_MANUALS") ?? "";
    public static string CombinedPath() => Path.Combine(DirectoryPath(), CombinedName);
    public static string SinglePath() => Path.Combine(DirectoryPath(), SingleName);
}

public sealed class RealManualsFactAttribute : FactAttribute
{
    public RealManualsFactAttribute()
    {
        var directory = RealManualFiles.DirectoryPath();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)
            || !File.Exists(Path.Combine(directory, RealManualFiles.CombinedName))
            || !File.Exists(Path.Combine(directory, RealManualFiles.SingleName)))
            Skip = "未设置 MANUALSTUDIO_REAL_MANUALS，或目录中缺少两份指定真实旧手册。";
    }
}

public sealed class ReferenceRetargetingUnitTests
{
    [Fact]
    public void One_full_model_including_th_becomes_the_machine_variable_in_title_and_body()
    {
        var document = StructureBuilder.Build(
        [
            new DocParagraph("1 CSLR-6606(TH) 操作手冊"),
            new DocParagraph("本設備型號為 CSLR-6606(TH)。"),
        ], "single.doc", new ImportOptions { ConvertToTaiwan = false });

        var model = Assert.Single(document.Models);
        Assert.Equal(("CSLR-6606(TH)", "型號"), (model.Original, model.Variable));
        var section = Assert.Single(document.Sections);
        Assert.Equal("{型號} 操作手冊", section.Title);
        Assert.Contains("本設備型號為 {型號}。", section.PlainText);
        Assert.DoesNotContain("(TH)", section.Title + section.PlainText);
    }

    [Theory]
    [InlineData("CSLR-6606 (TH)")]
    [InlineData("CSLR-6606（TH）")]
    [InlineData("CSLR-6606\t（TH）")]
    public void Spaced_or_full_width_th_suffix_is_part_of_the_model_without_swallowing_chinese_parentheses(string sourceModel)
    {
        var document = StructureBuilder.Build(
        [
            new DocParagraph($"1 {sourceModel} 操作說明（中文版）"),
            new DocParagraph($"設備 {sourceModel} 的參數。"),
        ], "th-variants.doc", new ImportOptions { ConvertToTaiwan = false });

        var model = Assert.Single(document.Models);
        Assert.Equal(sourceModel, model.Original);
        var section = Assert.Single(document.Sections);
        Assert.Equal("{型號} 操作說明（中文版）", section.Title);
        Assert.Contains("設備 {型號} 的參數。", section.PlainText);
    }

    [Fact]
    public void Combined_model_spellings_receive_independent_reference_variables_across_title_and_body()
    {
        var document = StructureBuilder.Build(
        [
            new DocParagraph("1 CSL/UF-2200HD 操作手冊"),
            new DocParagraph("CSLF-200HD 與 CSUF-200HD 使用不同設定。"),
            new DocParagraph("CSL(U)F-2200HD 為另一種標點寫法。"),
        ], "combined.doc", new ImportOptions { ConvertToTaiwan = false });

        Assert.Contains(document.Models, model => model.Original == "CSL/UF-2200HD");
        Assert.Contains(document.Models, model => model.Original == "CSLF-200HD");
        Assert.Contains(document.Models, model => model.Original == "CSUF-200HD");
        Assert.Contains(document.Models, model => model.Original == "CSL(U)F-2200HD");
        Assert.Equal(document.Models.Count, document.Models.Select(model => model.Variable).Distinct().Count());
        Assert.All(document.Models, model => Assert.StartsWith("參照型號", model.Variable));
        var text = string.Join("\n", document.AllSections().Select(section => section.Title + "\n" + section.PlainText));
        Assert.All(document.Models, model =>
        {
            Assert.Contains("{" + model.Variable + "}", text);
            Assert.DoesNotContain(model.Original, text);
        });
    }

    [Fact]
    public void Bom_rows_and_hmi_labels_remain_literal_while_prose_uses_the_model_variable()
    {
        var document = StructureBuilder.Build(
        [
            new DocParagraph("1 CSL/UF-2200HD 操作手冊"),
            new DocParagraph("本設備為 CSL/UF-2200HD。"),
            new DocTable(
            [
                ["元件編碼", "物件說明"],
                ["P-1", "CSL/UF-2200HD 專用機架"],
            ]),
            new DocParagraph("2 人機畫面"),
            new DocImage([1, 2, 3], ".png"),
            new DocParagraph("CSL/UF-2200HD：按此鍵可顯示機型。"),
        ], "literal.doc", new ImportOptions { ConvertToTaiwan = false });

        Assert.Contains("本設備為 {型號}。", document.Sections[0].PlainText);
        var bom = Assert.Single(document.AllSections().SelectMany(section => section.Blocks).OfType<TableBlock>());
        Assert.Equal("CSL/UF-2200HD 專用機架", bom.Rows[0][1]);
        var screen = Assert.Single(document.AllSections().SelectMany(section => section.Blocks).OfType<ScreenBlock>());
        Assert.Equal("CSL/UF-2200HD", Assert.Single(screen.Elements).Label);
    }

    [Fact]
    public void Conflicting_power_and_air_values_stay_literal_and_mark_affected_sections_pending()
    {
        var document = StructureBuilder.Build(
        [
            new DocParagraph("1 安全"),
            new DocParagraph("請確認 AC220V 電源及 0.5 MPa 氣壓。"),
            new DocParagraph("2 規格"),
            new DocParagraph("使用 3相 380V 50Hz 電源及 0.6 MPa 氣壓。"),
        ], "conflicting.doc", new ImportOptions { ConvertToTaiwan = false });

        var allText = string.Join("\n", document.AllSections().Select(section => section.PlainText));
        Assert.Contains("AC220V", allText);
        Assert.Contains("3相 380V 50Hz", allText);
        Assert.Contains("0.5 MPa", allText);
        Assert.Contains("0.6 MPa", allText);
        Assert.DoesNotContain("{電源}", allText);
        Assert.DoesNotContain("{氣壓}", allText);
        Assert.Equal(["AC220V", "3相 380V 50Hz"], document.DetectedValues["電源"]);
        Assert.Equal(["0.5 MPa", "0.6 MPa"], document.DetectedValues["氣壓"]);
        Assert.All(document.Sections, section =>
            Assert.Contains(section.Blocks.OfType<NoticeBlock>(), notice => notice.Text.Contains("【待確認】")));
        Assert.Contains(document.Findings, finding => finding.Code == "variable.power.multiple"
            && finding.Section == "安全" && finding.Message.Contains("電源"));
        Assert.Contains(document.Findings, finding => finding.Code == "variable.air-pressure.multiple"
            && finding.Section == "規格" && finding.Message.Contains("氣壓"));
    }

    [Fact]
    public void One_ac_value_is_variable_but_dc220v_is_not_misclassified_as_ac_power()
    {
        var document = StructureBuilder.Build(
        [
            new DocParagraph("1 電氣規格"),
            new DocParagraph("主電源為 AC220V，控制迴路另標示 DC220V、DC 220V、DC：220V、DC-220V。"),
        ], "one-power.doc", new ImportOptions { ConvertToTaiwan = false });

        var text = Assert.Single(document.Sections).PlainText;
        Assert.Contains("主電源為 {電源}", text);
        Assert.Contains("DC220V", text);
        Assert.Contains("DC 220V", text);
        Assert.Contains("DC：220V", text);
        Assert.Contains("DC-220V", text);
        Assert.DoesNotContain("DC{電源}", text);
        Assert.Equal(["AC220V"], document.DetectedValues["電源"]);
    }
}

public sealed class ReferenceRetargetingIntegrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-retarget-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly AssetStore _assets;
    private readonly SettingsService _settings;
    private readonly ManualService _manuals;
    private readonly MachineService _machines;
    private readonly LibraryService _library;
    private readonly ImportService _import;

    public ReferenceRetargetingIntegrationTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        _assets = new AssetStore(_paths);
        _settings = new SettingsService(_factory);
        _manuals = new ManualService(_factory, _settings, _assets);
        _machines = new MachineService(_factory);
        _library = new LibraryService(_factory);
        _import = new ImportService(_factory, _assets, _library);
        DataBootstrap.Initialize(_paths, _factory, _assets, SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private static List<ImportDecision> KeepAll(ImportedDocument document) =>
        document.AllSections().Select(section => new ImportDecision(section, ImportAction.ImportAsMachine, null)).ToList();

    [Fact]
    public void Multi_model_import_requires_explicit_mappings_and_renders_each_choice()
    {
        var document = StructureBuilder.Build(
        [
            new DocParagraph("1 CSL/UF-2200HD 操作手冊"),
            new DocParagraph("CSLF-200HD 與 CSUF-200HD 使用不同設定。"),
            new DocImage(Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAC0lEQVR42mNgQAcAAAkAAX8vBzIAAAAASUVORK5CYII="), ".png"),
        ], "mapped.doc", new ImportOptions { ConvertToTaiwan = false });
        var machine = _machines.Derive(_machines.List().Single().Id, "CSLF-200HC+CSUF-200HC", "映射測試機");
        var decisions = KeepAll(document);
        var assetsBefore = AssetFiles();
        int manualsBefore, modulesBefore;
        using (var db = _factory.Create())
            (manualsBefore, modulesBefore) = (db.Manuals.Count(), db.Modules.Count());

        var missing = Assert.Throws<InvalidOperationException>(() =>
            _import.CreateManual(document, machine.Id, "{型號} 映射測試", "MAP-MISSING", decisions, false, "tester"));
        Assert.Contains("請先指定舊型號", missing.Message);
        Assert.True(assetsBefore.SetEquals(AssetFiles()));
        using (var db = _factory.Create())
            Assert.Equal((manualsBefore, modulesBefore), (db.Manuals.Count(), db.Modules.Count()));

        var result = _import.CreateManual(document, machine.Id, "{型號} 映射測試", "MAP-1", decisions, false, "tester",
            new Dictionary<string, string>
            {
                ["CSL/UF-2200HD"] = "{型號}",
                ["CSLF-200HD"] = "CSLF-200HC",
                ["CSUF-200HD"] = "CSUF-200HC",
            });
        var render = _manuals.Render(_manuals.Load(result.Manual.Id)!);
        Assert.DoesNotContain(render.Issues, issue => issue.Code == "asset.missing");
        var rendered = render.Manual;
        var text = string.Join("\n", rendered.AllSections().Select(section => section.Title)
            .Concat(rendered.AllSections().SelectMany(section => section.Blocks).SelectMany(block => block.Texts())));
        Assert.Contains(machine.Code, text);
        Assert.Contains("CSLF-200HC", text);
        Assert.Contains("CSUF-200HC", text);
        Assert.DoesNotContain("CSL/UF-2200HD", text);
        Assert.DoesNotContain("CSLF-200HD", text);
        Assert.DoesNotContain("CSUF-200HD", text);

        var output = Path.Combine(_root, "mapped.docx");
        DocxExporter.Export(rendered, output, new ExportOptions { ResolveAsset = name => _assets.Exists(name) ? _assets.GetPath(name) : null });
        using var word = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(output, false);
        var body = word.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.Contains(machine.Code, body);
        Assert.Contains("CSLF-200HC", body);
        Assert.Contains("CSUF-200HC", body);
        Assert.NotEmpty(word.MainDocumentPart.ImageParts);
        Assert.Empty(new OpenXmlValidator().Validate(word));
    }

    [Fact]
    public void Existing_machine_power_does_not_collapse_conflicting_reference_values()
    {
        var document = StructureBuilder.Build(
        [
            new DocParagraph("1 安全"),
            new DocParagraph("設備一處標示 AC220V。"),
            new DocParagraph("2 規格"),
            new DocParagraph("另一處標示 3相 380V 50Hz。"),
        ], "power-conflict.doc", new ImportOptions { ConvertToTaiwan = false });
        var machine = _machines.Derive(_machines.List().Single().Id, "POWER-TEST", "電源測試機");
        machine.Variables["電源"] = "3相 380V 50Hz";
        _machines.Save(machine);

        var result = _import.CreateManual(document, machine.Id, "電源測試", "POWER-1", KeepAll(document), true, "tester");

        Assert.Equal("3相 380V 50Hz", _machines.Get(machine.Id)!.Variables["電源"]);
        var render = _manuals.Render(_manuals.Load(result.Manual.Id)!);
        var text = string.Join("\n", render.Manual.AllSections().SelectMany(section => section.Blocks).SelectMany(block => block.Texts()));
        Assert.Contains("AC220V", text);
        Assert.Contains("3相 380V 50Hz", text);
        Assert.DoesNotContain("{電源}", text);
        Assert.Contains("【待確認】", text);
        Assert.Contains(render.Issues, issue => issue.Code == "content.pending" && ReleaseRules.Blocks(issue));
    }

    [RealManualsFact]
    [Trait("Category", "Slow")]
    [Trait("Category", "RealSamples")]
    public void Two_real_manuals_keep_source_hashes_and_expected_structure()
    {
        var combined = RealManualFiles.CombinedPath();
        var single = RealManualFiles.SinglePath();
        if (!File.Exists(combined) || !File.Exists(single))
            throw new InvalidOperationException("测试发现后两份指定真实旧手册已不可用。");
        var combinedDocument = AssertRealManual(combined, RealManualFiles.CombinedHash, 219, 6, 32, 34, [400, 137], 35);
        Assert.Contains(combinedDocument.Models, model => model.Original == "CSL/UF-2200HD");
        Assert.Contains(combinedDocument.Models, model => model.Original == "CSLF-200HD");
        Assert.Contains(combinedDocument.Models, model => model.Original == "CSUF-200HD");
        ImportRenderAndExport(combinedDocument, "CSLF-200HC+CSUF-200HC",
            new Dictionary<string, string>
            {
                ["CSL/UF-2200HD"] = "{型號}",
                ["CSLF-200HD"] = "CSLF-200HC",
                ["CSUF-200HD"] = "CSUF-200HC",
            }, ["CSLF-200HC+CSUF-200HC", "CSLF-200HC", "CSUF-200HC"]);
        Assert.Equal(RealManualFiles.CombinedHash, Sha256(combined));

        var singleDocument = AssertRealManual(single, RealManualFiles.SingleHash, 206, 6, 24, 30, [270, 65], 46);
        var singleModel = Assert.Single(singleDocument.Models);
        Assert.Equal(("CSLR-6606(TH)", "型號"), (singleModel.Original, singleModel.Variable));
        ImportRenderAndExport(singleDocument, "CSLR-605C", null, ["CSLR-605C"]);
        Assert.Equal(RealManualFiles.SingleHash, Sha256(single));
    }

    private ImportedDocument AssertRealManual(string path, string expectedHash, int paragraphs, int tables, int images,
        int sections, int[] bomRows, int screenElements)
    {
        Assert.Equal(expectedHash, Sha256(path));
        var elements = WordDocumentReader.Read(path);
        Assert.Equal(paragraphs, elements.OfType<DocParagraph>().Count());
        Assert.Equal(tables, elements.OfType<DocTable>().Count());
        Assert.Equal(images, elements.OfType<DocImage>().Count());
        var document = _import.ReadDocument(path, new ImportOptions { ConvertToTaiwan = false });
        var allSections = document.AllSections().ToList();
        Assert.Equal(sections, allSections.Count);
        var screens = allSections.SelectMany(section => section.Blocks).OfType<ScreenBlock>().ToList();
        Assert.Equal(7, screens.Count);
        Assert.Equal(screenElements, screens.Sum(screen => screen.Elements.Count));
        var boms = allSections.Where(section => section.Type == ModuleType.Bom)
            .SelectMany(section => section.Blocks).OfType<TableBlock>().Select(table => table.Rows.Count).Order().ToList();
        Assert.Equal(bomRows.Order(), boms);
        var faults = Assert.Single(allSections, section => section.Type == ModuleType.FaultTable);
        Assert.Equal(25, Assert.Single(faults.Blocks.OfType<TableBlock>()).Rows.Count);
        Assert.Equal(12, Assert.Single(allSections, section => section.Type == ModuleType.SignalLight)
            .Blocks.OfType<TableBlock>().Single().Rows.Count);
        Assert.Equal(6, Assert.Single(allSections, section => section.Type == ModuleType.Maintenance)
            .Blocks.OfType<TableBlock>().Single().Rows.Count);
        var powerValues = document.DetectedValues["電源"];
        Assert.True(powerValues.Count > 1);
        var sourceText = string.Join("\n", allSections.Select(section => section.PlainText));
        Assert.All(powerValues, value => Assert.Contains(value, sourceText));
        Assert.Contains(allSections.SelectMany(section => section.Blocks).OfType<NoticeBlock>(),
            notice => notice.Text.Contains("【待確認】") && notice.Text.Contains("電源"));
        Assert.Equal(expectedHash, Sha256(path));
        return document;
    }

    private void ImportRenderAndExport(ImportedDocument document, string targetCode,
        IReadOnlyDictionary<string, string>? mappings, IReadOnlyList<string> expectedTexts)
    {
        var baseMachine = _machines.List().First(machine => machine.Code == "CSZR-103C");
        var machine = _machines.Derive(baseMachine.Id, targetCode, targetCode);
        var result = _import.CreateManual(document, machine.Id, "{型號} 操作說明書", "REAL-" + targetCode,
            KeepAll(document), false, "tester", mappings);
        var render = _manuals.Render(_manuals.Load(result.Manual.Id)!);
        Assert.Contains(render.Issues, issue => issue.Code == "content.pending" && ReleaseRules.Blocks(issue));
        Assert.DoesNotContain(render.Issues, issue => issue.Code == "asset.missing");
        var proseSections = render.Manual.AllSections()
            .Where(section => section.ModuleType is not ModuleType.Bom and not ModuleType.Screen).ToList();
        var prose = string.Join("\n", proseSections.Select(section => section.Title)
            .Concat(proseSections.SelectMany(section => section.Blocks).SelectMany(block => block.Texts())));
        Assert.All(expectedTexts, expected => Assert.Contains(expected, prose));

        var output = Path.Combine(_root, "real-" + targetCode.Replace('+', '-') + ".docx");
        DocxExporter.Export(render.Manual, output,
            new ExportOptions { ResolveAsset = name => _assets.Exists(name) ? _assets.GetPath(name) : null });
        using var word = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(output, false);
        var body = word.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.All(expectedTexts, expected => Assert.Contains(expected, body));
        Assert.Contains("【待確認】", body);
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private HashSet<string> AssetFiles() => Directory.Exists(_paths.AssetsDir)
        ? Directory.EnumerateFiles(_paths.AssetsDir).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
        : [];
}
