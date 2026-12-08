using System.Security.Cryptography;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Export;
using ManualStudio.Import;
using ManualStudio.Import.Word;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

internal static class Csu713ManualFiles
{
    public const string FileName = "2106802-1 CSC-1100A  操作說明書改机型CSU-713B.doc";

    public static string PathOrEmpty()
    {
        var fromEnv = Environment.GetEnvironmentVariable("MANUALSTUDIO_REAL_MANUALS");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            var envPath = Path.Combine(fromEnv, FileName);
            if (File.Exists(envPath)) return envPath;
        }
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads", "操作手册制作流程", "操作手册制作流程", FileName);
        return File.Exists(downloads) ? downloads : "";
    }
}

public sealed class Csu713ManualFactAttribute : FactAttribute
{
    public Csu713ManualFactAttribute()
    {
        if (string.IsNullOrEmpty(Csu713ManualFiles.PathOrEmpty()))
            Skip = "未设置 MANUALSTUDIO_REAL_MANUALS，且本机 Downloads 中缺少 2106802-1 真实手册样例。";
    }
}

public sealed class SixChapterWorkflowTests
{
    [Fact]
    public void Conflict_findings_require_existing_quote_and_parts_codes_are_excluded()
    {
        var manual = new RenderedManual { MachineCode = "CSU-713B", Sections = [
            new RenderedSection { NodeId = 11, Title = "安全", ModuleType = ModuleType.Text, Blocks = [new ParagraphBlock { Text = "使用AC220V电源。" }] },
            new RenderedSection { NodeId = 12, Title = "规格", ModuleType = ModuleType.Spec, Blocks = [new ParagraphBlock { Text = "三相380V电源。" }] },
            new RenderedSection { NodeId = 13, Title = "清单", ModuleType = ModuleType.Bom, Blocks = [new ParagraphBlock { Text = "ABC-1234 / 110V" }] }] };
        var checkedIssues = SixChapterConflictChecks.Check(manual);
        Assert.Single(checkedIssues);
        Assert.Equal(11, checkedIssues[0].NodeId);
        Assert.Contains("380", checkedIssues[0].Quote);
        var located = SixChapterConflictChecks.Locate(manual, [
            new ManualStudio.AI.AiFinding("安全", "AC220V", "核对电源用途", "", IssueSeverity.Warning, 11),
            new ManualStudio.AI.AiFinding("安全", "从未出现的内容", "假的原文", "", IssueSeverity.Warning, 11)]);
        Assert.Single(located);
        Assert.NotEqual(SixChapterConflictChecks.Fingerprint(manual), SixChapterConflictChecks.Fingerprint(new RenderedManual()));
    }
    [Fact]
    public void Printed_chapter_titles_and_default_manual_title_are_Traditional_Chinese()
    {
        // These strings end up in the zh-TW Word as headings and on the cover.
        var title = ManualTitles.Default(new Machine { Code = "CSZR-103C", Name = "TRAY式雙工位收放板機" });
        foreach (var text in SixChapterManualService.ChapterTitles.Append(title))
            Assert.Empty(ManualStudio.Language.ChineseConverter.Shared.SimplifiedCharacters(text));
        Assert.Equal(6, SixChapterManualService.ChapterTitles.Count);
    }

    [Csu713ManualFact]
    public void Real_CSU713B_manual_produces_six_chapter_Chinese_word_and_preserves_Excel_rows()
    {
        var path = Csu713ManualFiles.PathOrEmpty();
        Assert.True(File.Exists(path), "实际验收需要用户提供的2106802-1手册。");
        var before = SHA256.HashData(File.ReadAllBytes(path));
        var parts = WordBinaryReader.Read(File.ReadAllBytes(path));
        var folder = Directory.CreateTempSubdirectory("six-chapter-test-").FullName;
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ManualStudio.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var output = Path.Combine(root.FullName, "out", "six-chapter-acceptance");
        Directory.CreateDirectory(output);
        var paths = new AppPaths(folder);
        paths.EnsureCreated();
        var factory = new DataContextFactory(paths);
        try
        {
            using (var db = factory.Create()) db.Database.Migrate();
            var library = new LibraryService(factory);
            var assets = new AssetStore(paths);
            var settings = new SettingsService(factory);
            var manuals = new ManualService(factory, settings, assets);
            var machine = new MachineService(factory).Save(new Machine { Code = "CSU-713B", Name = "板架收板机" });
            var chapterBlocks = new Dictionary<int, List<Block>>();
            var chapter = 0;
            foreach (var part in parts)
            {
                if (part is DocParagraph { HeadingLevel: 1, IsToc: false } heading
                    && int.TryParse(heading.Text[..1], out var n)) { chapter = n; chapterBlocks[n] = []; continue; }
                if (chapter is < 1 or > 6) continue;
                switch (part)
                {
                    case DocParagraph { IsToc: false } p when p.Text.Length > 0:
                        chapterBlocks[chapter].Add(new ParagraphBlock { Text = p.Text }); break;
                    case DocTable t when t.Rows.Count > 1:
                        chapterBlocks[chapter].Add(new TableBlock { Header = t.Rows[0].ToList(), Rows = t.Rows.Skip(1).Select(r => r.ToList()).ToList() }); break;
                    case DocImage image:
                        chapterBlocks[chapter].Add(new ImageBlock { Asset = assets.ImportBytes(image.Data, image.Extension) }); break;
                }
            }
            Module Store(string key, string title, ModuleType type, List<Block> blocks) => library.Create(new Module
                { Key = key, Title = title, Type = type, Scope = ModuleScope.Builtin, Blocks = blocks }, "验收");
            Store("safety.basic", "基本安全知识", ModuleType.Text, chapterBlocks[1]);
            Store("maintenance.general", "维护与保养", ModuleType.Maintenance, chapterBlocks[5]);
            var action = Store("action.csu713", "动作说明", ModuleType.Text, chapterBlocks[2]);
            var fault = Store("fault.csu713", "故障讯息", ModuleType.FaultTable, chapterBlocks[4]);
            var service = new SixChapterManualService(factory);
            service.SetBindings(machine.Id, [action.Id], [fault.Id]);
            var manual = service.Create(machine.Id, "CSU-713B 操作说明书", "CSU-713B-001").Manual;
            Assert.Equal(6, manual.Roots.Count());
            var second = service.Create(machine.Id, "复用验收", "002").Manual;
            Assert.Contains(second.Nodes, n => n.ModuleId == action.Id && n.PinnedVersion is null);

            var importer = new ManualChapterImportService(factory);
            var rootsBeforeRename = manual.Roots.ToList();
            rootsBeforeRename[2].Title = "操作画面指南";
            rootsBeforeRename[5].Title = "备件明细";
            manuals.SaveStructure(manual);
            var sourceTables = parts.OfType<DocTable>().Where(t => t.Rows.Count > 50).ToList();
            Assert.Equal(2, sourceTables.Count);
            for (var i = 0; i < 2; i++)
            {
                var excel = Path.Combine(output, i == 0 ? "mechanical.xlsx" : "electrical.xlsx");
                using (var book = new XLWorkbook())
                {
                    var sheet = book.AddWorksheet("清单");
                    var rows = sourceTables[i].Rows;
                    for (var r = 0; r < rows.Count; r++)
                        for (var c = 0; c < rows[r].Count; c++) sheet.Cell(r + 1, c + 1).Value = rows[r][c];
                    book.SaveAs(excel);
                }
                var table = BomImporter.Read(excel);
                Assert.Equal(sourceTables[i].Rows.Count - 1, table.Rows.Count);
                importer.ImportParts(manual.Id, i == 0 ? ManualPartsKind.Mechanical : ManualPartsKind.Electrical, table);
            }
            var hmiParts = parts.SkipWhile(p => p is not DocParagraph { HeadingLevel: 1 } h || !h.Text.StartsWith("3."))
                .Skip(1).TakeWhile(p => p is not DocParagraph { HeadingLevel: 1 }).ToList();
            var screens = new List<(string Asset, string Title, IReadOnlyList<ScreenElement> Elements)>();
            var screenTitle = "屏幕切换";
            for (var i = 0; i < hmiParts.Count; i++)
            {
                if (hmiParts[i] is DocParagraph { HeadingLevel: not null } heading) screenTitle = heading.Text;
                if (hmiParts[i] is not DocImage screen) continue;
                var elements = hmiParts.Skip(i + 1).TakeWhile(p => p is not DocImage && p is not DocParagraph { HeadingLevel: not null })
                    .OfType<DocParagraph>().Select(p => p.Text.Split(['：', ':'], 2)).Where(p => p.Length == 2)
                    .Select(p => new ScreenElement { Label = p[0], Description = p[1] }).ToList();
                screens.Add((assets.ImportBytes(screen.Data, screen.Extension), screenTitle + $"（图{screens.Count + 1}）", elements));
            }
            Assert.Equal(17, screens.Count);
            importer.AddScreens(manual.Id, screens);
            manual = manuals.Load(manual.Id)!;
            var roots = manual.Roots.ToList();
            Assert.Equal(17, manual.Nodes.Count(n => n.ParentId == roots[2].Id));
            Assert.Equal(2, manual.Nodes.Count(n => n.ParentId == roots[5].Id));
            // A single workbook replaces the prior two upload slots as one chapter content source.
            var workbookPath = Path.Combine(output, "parts-workbook.xlsx");
            using (var book = new XLWorkbook())
            {
                for (var sheetIndex = 0; sheetIndex < sourceTables.Count; sheetIndex++)
                {
                    var sheet = book.AddWorksheet($"原表{sheetIndex + 1}");
                    var rows = sourceTables[sheetIndex].Rows;
                    for (var row = 0; row < rows.Count; row++)
                        for (var column = 0; column < rows[row].Count; column++)
                            sheet.Cell(row + 1, column + 1).Value = rows[row][column];
                }
                book.SaveAs(workbookPath);
            }
            var workbookTables = BomImporter.ReadWorkbook(workbookPath);
            Assert.Equal(2, workbookTables.Count);
            importer.ImportWorkbook(manual.Id, workbookTables);
            importer.ImportWorkbook(manual.Id, workbookTables); // Reupload replaces, it does not append duplicates.
            manual = manuals.Load(manual.Id)!;
            roots = manual.Roots.ToList();
            var partsNode = Assert.Single(manual.Nodes, n => n.ParentId == roots[5].Id);
            var partsContent = manuals.LoadNodeContent(partsNode)!;
            Assert.Equal(2, partsContent.Blocks.OfType<TableBlock>().Count());
            Assert.Equal(477, partsContent.Blocks.OfType<TableBlock>().Sum(t => t.Rows.Count));
            Assert.Equal(17, manual.Nodes.Count(n => n.ParentId == roots[2].Id));
            roots[2].Title = "人機介面操作說明";
            roots[5].Title = "耗材與清單";
            manuals.SaveStructure(manual);
            var actionNode = manual.Nodes.Single(n => n.ModuleId == action.Id);
            var editedModule = manuals.SaveNodeContent(manual, actionNode, "仅本册修改", [new ParagraphBlock { Text = "只修改这一册" }], null, "测试");
            Assert.Equal(action.Id, manuals.Load(second.Id)!.Nodes.Single(n => n.ModuleId == action.Id).ModuleId);
            Assert.DoesNotContain("只修改这一册", string.Join(" ", manuals.Render(manuals.Load(second.Id)!).Manual.AllSections().SelectMany(s => s.Blocks).SelectMany(b => b.Texts())));
            // Restore action source in this fixture so the output shows the user's real chapter.
            var loaded = manuals.Load(manual.Id)!;
            var editedNode = loaded.Nodes.Single(n => n.ModuleId == editedModule.Id);
            manuals.SaveNodeContent(loaded, editedNode, action.Title, action.CloneBlocks(), null, "验收");
            var render = manuals.Render(manuals.Load(manual.Id)!);
            Assert.Contains(SixChapterConflictChecks.Check(render.Manual), f => f.Problem.Contains("220") && f.Problem.Contains("380"));
            var target = Path.Combine(output, "CSU-713B-六章实际样册.docx");
            DocxExporter.Export(render.Manual, target, new ExportOptions { Draft = true, ResolveAsset = assets.GetPath });
            using var doc = WordprocessingDocument.Open(target, false);
            var text = doc.MainDocumentPart!.Document!.Body!.InnerText;
            Assert.Contains("動作概述", text);
            Assert.Contains("缺板架", text);
            Assert.Contains("C-CSL713B1GA2", text);
            Assert.Contains("C-EC017000411", text);
            Assert.Contains("屏幕的切换", text);
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(path)));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(folder, true); }
    }

    [Fact]
    public void Spreadsheet_keeps_formatted_codes_duplicates_and_missing_code_rows()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".xlsx");
        try
        {
            using (var book = new XLWorkbook())
            {
                var sheet = book.AddWorksheet("机构");
                sheet.Cell(1,1).Value = "料号"; sheet.Cell(1,2).Value = "说明";
                sheet.Cell(2,1).Value = 12; sheet.Cell(2,1).Style.NumberFormat.Format = "00000"; sheet.Cell(2,2).Value = "A";
                sheet.Cell(3,1).Value = "00012"; sheet.Cell(3,2).Value = "B";
                sheet.Cell(4,2).Value = "缺料号的内容";
                sheet.Cell(210,1).Value = "TAIL"; sheet.Cell(210,2).Value = "空行后的内容";
                book.SaveAs(path);
            }
            var table = BomImporter.Read(path);
            Assert.Equal(4, table.Rows.Count);
            Assert.Equal("00012", table.Rows[0][0]);
            Assert.Equal("00012", table.Rows[1][0]);
            Assert.Single(table.Warnings);
            Assert.Equal("TAIL", table.Rows[^1][0]);
        }
        finally { File.Delete(path); }
    }
}
