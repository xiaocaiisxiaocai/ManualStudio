using System.Buffers.Binary;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DocumentFormat.OpenXml.Packaging;
using ManualStudio.AI;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using ManualStudio.Export;
using ManualStudio.Import;
using ManualStudio.Ocr;
using ManualStudio.Review;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using SkiaSharp;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class Release110RegressionTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("ms-110-reg-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public void Exif_orientation_is_auto_rotated_and_metadata_stripped_for_jpeg_and_png()
    {
        // Create an asymmetric 40x20 JPEG (left half red, right half blue) and inject EXIF Orientation=6 (90° CW) + GPS marker.
        byte[] rawJpeg;
        using (var bmp = new SKBitmap(40, 20, SKColorType.Bgra8888, SKAlphaType.Premul))
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Blue);
            using var red = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(0, 0, 20, 20, red);
            using var img = SKImage.FromBitmap(bmp);
            using var encoded = img.Encode(SKEncodedImageFormat.Jpeg, 95);
            rawJpeg = encoded.ToArray();
        }
        var exifJpeg = InjectJpegExifOrientation6WithGpsNote(rawJpeg);
        var legacyPath = Path.Combine(_temp, "legacy-rot6.jpg");
        File.WriteAllBytes(legacyPath, exifJpeg);

        // 1. ImageInfo reads upright dimensions (20x40 instead of 40x20) from both span and file path.
        Assert.Equal((20, 40), ImageInfo.TryRead(exifJpeg));
        Assert.Equal((20, 40), ImageInfo.TryRead(legacyPath));

        // 2. CalloutRenderer renders upright annotated PNG for legacy un-normalized Orientation=6 JPEG.
        var annotatedPath = Path.Combine(_temp, "legacy-annotated.png");
        CalloutRenderer.Render(legacyPath, [(1, new PixelBox(2, 2, 10, 10))], annotatedPath);
        Assert.True(File.Exists(annotatedPath));
        Assert.Equal((20, 40), ImageInfo.TryRead(annotatedPath));

        // 3. AssetStore.ImportBytes normalizes Orientation=6 JPEG to upright pixel data and strips EXIF/GPS metadata.
        var paths = new AppPaths(Path.Combine(_temp, "store"));
        paths.EnsureCreated();
        var assets = new AssetStore(paths);
        var storedName = assets.ImportBytes(exifJpeg, ".jpg");
        var storedBytes = File.ReadAllBytes(assets.GetPath(storedName));
        Assert.Equal((20, 40), ImageInfo.TryRead(storedBytes));
        Assert.DoesNotContain("Exif", Encoding.ASCII.GetString(storedBytes), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-GPS-TAG", Encoding.ASCII.GetString(storedBytes), StringComparison.Ordinal);
        using (var decoded = SKBitmap.Decode(storedBytes))
        {
            Assert.NotNull(decoded);
            Assert.Equal(20, decoded!.Width);
            Assert.Equal(40, decoded.Height);
            // After 90° CW rotation, original left half (red) becomes top half.
            var topPixel = decoded.GetPixel(10, 5);
            var bottomPixel = decoded.GetPixel(10, 35);
            Assert.True(topPixel.Red > 180 && topPixel.Blue < 80, $"Expected top pixel to be red, got {topPixel}.");
            Assert.True(bottomPixel.Blue > 180 && bottomPixel.Red < 80, $"Expected bottom pixel to be blue, got {bottomPixel}.");
        }

        // 4. Upright JPEG with EXIF/COM has APP1 & COM stripped losslessly.
        var uprightWithExif = InjectJpegExifOrientation1AndCom(rawJpeg);
        var normalizedUpright = ImageNormalizer.NormalizeForStorage(uprightWithExif, ".jpg");
        Assert.DoesNotContain("Exif", Encoding.ASCII.GetString(normalizedUpright), StringComparison.Ordinal);
        Assert.DoesNotContain("CAMERA-SECRET", Encoding.ASCII.GetString(normalizedUpright), StringComparison.Ordinal);
        Assert.Equal((40, 20), ImageInfo.TryRead(normalizedUpright));

        // 5. PNG eXIf chunk is stripped losslessly while keeping valid PNG dimensions.
        byte[] rawPng;
        using (var bmp = new SKBitmap(16, 12))
        using (var img = SKImage.FromBitmap(bmp))
        using (var encoded = img.Encode(SKEncodedImageFormat.Png, 100))
            rawPng = encoded.ToArray();
        var pngWithExif = InjectPngExifChunk(rawPng, "PNG-EXIF-SECRET"u8.ToArray());
        var strippedPng = ImageNormalizer.NormalizeForStorage(pngWithExif, ".png");
        Assert.DoesNotContain("PNG-EXIF-SECRET", Encoding.ASCII.GetString(strippedPng), StringComparison.Ordinal);
        Assert.Equal((16, 12), ImageInfo.TryRead(strippedPng));
    }

    [Fact]
    public void Rotated_jpeg_keeps_its_colour_profile_when_normalized_for_storage()
    {
        // A Display P3 photo re-encoded without its ICC profile would be read as sRGB and shift colour.
        using var p3 = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        byte[] rawJpeg;
        using (var bmp = new SKBitmap(new SKImageInfo(40, 20, SKColorType.Bgra8888, SKAlphaType.Premul, p3)))
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Green);
            using var img = SKImage.FromBitmap(bmp);
            using var encoded = img.Encode(SKEncodedImageFormat.Jpeg, 95);
            rawJpeg = encoded.ToArray();
        }
        using (var source = SKCodec.Create(SKData.CreateCopy(rawJpeg)))
            Assert.False(source.Info.ColorSpace?.IsSrgb ?? true, "Fixture JPEG must carry a non-sRGB profile.");

        var normalized = ImageNormalizer.NormalizeForStorage(InjectJpegExifOrientation6WithGpsNote(rawJpeg), ".jpg");

        Assert.Equal((20, 40), ImageInfo.TryRead(normalized));
        Assert.DoesNotContain("SECRET-GPS-TAG", Encoding.ASCII.GetString(normalized), StringComparison.Ordinal);
        using var codec = SKCodec.Create(SKData.CreateCopy(normalized));
        Assert.NotNull(codec.Info.ColorSpace);
        Assert.False(codec.Info.ColorSpace!.IsSrgb);
    }

    [Fact]
    public void Markdown_keys_block_markdown_inline_text_and_redaction_edges_behave_cleanly()
    {
        // Whitespace-only braces are not treated as field tokens.
        Assert.Empty(InlineText.FindVariables("空 {   }"));
        Assert.Equal(["型號"], InlineText.FindVariables("空 {   } 正常 {型號}").ToList());
        Assert.DoesNotContain(MarkdownSyntax.OfLine("空 {   }", 0), m => m.Kind == MarkdownSyntax.MarkKind.Field);

        // HasMeaningfulText strips pending markers so pure 【待確認】 lines are not counted as real text.
        Assert.False(InlineText.HasMeaningfulText("【待確認】"));
        Assert.False(InlineText.HasMeaningfulText("【待確認：待補】"));
        Assert.True(InlineText.HasMeaningfulText("馬達過載【待確認】"));

        // Backspace at start of bold text inside a bullet ("- **|a**") removes the bullet prefix cleanly.
        var backPrefixStart = MarkdownKeys.Backspace("- **a**", 4);
        Assert.NotNull(backPrefixStart);
        Assert.Equal("**a**", backPrefixStart.Value.Text);
        Assert.Equal(0, backPrefixStart.Value.Caret);

        // Backspace at end of "- **a**|" deletes 'a' and empty '**', leaving "- "; another Backspace clears the bullet.
        var backBoldEnd = MarkdownKeys.Backspace("- **a**", 7);
        Assert.NotNull(backBoldEnd);
        Assert.Equal("- ", backBoldEnd.Value.Text);
        Assert.Equal(2, backBoldEnd.Value.Caret);
        var backBulletOnly = MarkdownKeys.Backspace(backBoldEnd.Value.Text, backBoldEnd.Value.Caret);
        Assert.NotNull(backBulletOnly);
        Assert.Equal("", backBulletOnly.Value.Text);
        Assert.Equal(0, backBulletOnly.Value.Caret);

        // Move across CRLF empty prefix line "- \r\nb" does not get trapped between \r and \n.
        Assert.Equal(4, MarkdownKeys.Move("- \r\nb", 2, +1));
        Assert.Equal(2, MarkdownKeys.Move("- \r\nb", 4, -1));

        // MarkdownEditing CRLF List never splits \r\n, and negative numbers like -30°C are not treated as bullet markers.
        var toggledCrlf = MarkdownEditing.List("第一行\r\n第二行", 0, 8);
        Assert.Equal("- 第一行\r\n- 第二行", toggledCrlf.Text);
        Assert.DoesNotContain("\r-", toggledCrlf.Text, StringComparison.Ordinal);

        var negativeTemp = MarkdownEditing.List("-30°C", 0, 5);
        Assert.Equal("- -30°C", negativeTemp.Text);
        var unToggledTemp = MarkdownEditing.List(negativeTemp.Text, 0, negativeTemp.Text.Length);
        Assert.Equal("-30°C", unToggledTemp.Text);

        // Empty notice and empty numbered item are ignored cleanly.
        var parsed = BlockMarkdown.Parse("> 注意：\n1. \n有效段落");
        var only = Assert.Single(parsed);
        Assert.Equal("有效段落", Assert.IsType<ParagraphBlock>(only).Text);

        // AppLog.SafeText stops URL matching before Chinese punctuation and redacts Basic credentials.
        var redacted = AppLog.SafeText("訪問 https://api.example.test/v1/chat?key=secret，並帶 Authorization: Basic dXNlcjpwYXNz");
        Assert.Contains("，並帶", redacted);
        Assert.DoesNotContain("key=secret", redacted);
        Assert.DoesNotContain("dXNlcjpwYXNz", redacted);
    }

    [Fact]
    public void Renderer_proofreader_variable_detector_and_docx_exporter_handle_edge_cases()
    {
        // VariableDetector handles decimal pressure range vs spurious integer prefix, and ignores NEMA/NFPA/MODBUS.
        Assert.Equal(["0.4-0.6 MPa"], VariableDetector.FindValues(VariableDetector.Kind.Air, "0.4-0.6 MPa").ToList());
        Assert.Equal(VariableDetector.KeyOf(VariableDetector.Kind.Air, "0.4-0.6 MPa"),
            VariableDetector.KeyOf(VariableDetector.Kind.Air, "0.4~0.6 MPa"));
        Assert.Equal(["0.5 MPa"], VariableDetector.FindValues(VariableDetector.Kind.Air, "管徑 2-0.5 MPa").ToList());
        Assert.Empty(VariableDetector.FindModels("符合 NEMA-4X、NFPA-79、MODBUS-RTU 標準。"));

        // ManualRenderer lead title matches variable-resolved chapter title & does not duplicate parent pending issue.
        var machine = new Machine { Id = 1, Code = "CSZR-103C", Name = "測試機" };
        var lineage = MachineLineage.Build(machine, _ => null);
        var leadMod = new Module
        {
            Id = 1,
            Key = "action.lead",
            Title = "{型號} 動作概述",
            Type = ModuleType.Text,
            Blocks = [new ParagraphBlock { Text = "本機 CSZR-103C 與另款 CSZR-103C(TH) 差異說明。" }],
        };
        var bomMod = new Module
        {
            Id = 2,
            Key = "bom.lit",
            Title = "清單",
            Type = ModuleType.Bom,
            Blocks =
            [
                new TableBlock { Header = [], Rows = [] }, // empty table must be skipped in Word
                new TableBlock { Header = ["料號", "品名"], Rows = [["P-1", "皮帶 **A** 型"]] },
            ],
        };
        var screenMod = new Module
        {
            Id = 3,
            Key = "hmi.opp",
            Title = "畫面",
            Type = ModuleType.Screen,
            Blocks = [new ScreenBlock { Elements = [new ScreenElement { Label = "置载", Description = "按此鍵使空載軌道動作。" }] }],
        };
        var manual = new Manual { Id = 1, MachineId = 1, Title = "手冊", ManualNo = "M-1", Version = "1.0" };
        var ch1 = new ManualNode { Id = 10, Kind = NodeKind.Chapter, Title = "CSZR-103C 動作概述【待確認】", SortOrder = 0 };
        var leadNode = new ManualNode { Id = 11, Kind = NodeKind.Module, ModuleId = 1, Parent = ch1, ParentId = 10, SortOrder = 0 };
        ch1.Children.Add(leadNode);
        var ch2 = new ManualNode { Id = 20, Kind = NodeKind.Chapter, Title = "畫面與清單", SortOrder = 1 };
        var bomNode = new ManualNode { Id = 21, Kind = NodeKind.Module, ModuleId = 2, Parent = ch2, ParentId = 20, SortOrder = 0 };
        var screenNode = new ManualNode { Id = 22, Kind = NodeKind.Module, ModuleId = 3, Parent = ch2, ParentId = 20, SortOrder = 1 };
        ch2.Children.Add(bomNode);
        ch2.Children.Add(screenNode);
        manual.Nodes.AddRange([ch1, leadNode, ch2, bomNode, screenNode]);

        var rendered = new ManualRenderer(new SimpleModuleSource(leadMod, bomMod, screenMod)).Render(manual, lineage);
        // Only one pending issue (on chapter 10), not duplicated on lead child 11.
        Assert.Equal(1, rendered.Issues.Count(i => i.Code == "content.pending"));
        Assert.Equal(10, rendered.Issues.Single(i => i.Code == "content.pending").NodeId);

        // Proofreader flags CSZR-103C(TH) against CSZR-103C and catches Simplified HMI label "置载" vs "空載".
        var review = Proofreader.Check(rendered.Manual, lineage, new ProofreadOptions());
        Assert.Contains(review, i => i.Code == "review.model-residue" && i.Message.Contains("CSZR-103C(TH)"));
        Assert.Contains(review, i => i.Code == "review.opposite" && i.Message.Contains("置载"));

        // Boundary-aware KnownMachineCodes: base code "CSZR-103C" must NOT false-positive inside "CSZR-103C(TH)".
        var thMachine = new Machine { Id = 2, Code = "CSZR-103C(TH)", Name = "泰國版" };
        var thLineage = MachineLineage.Build(thMachine, _ => null);
        var thRendered = new RenderedManual
        {
            Title = "手冊",
            MachineCode = thMachine.Code,
            Sections = [new RenderedSection { NodeId = 1, Level = 1, Title = "概述", Blocks = [new ParagraphBlock { Text = "本機為 CSZR-103C(TH)。" }] }],
        };
        var thReview = Proofreader.Check(thRendered, thLineage, new ProofreadOptions { KnownMachineCodes = ["CSZR-103C", "CSZR-103C(TH)"] });
        Assert.DoesNotContain(thReview, i => i.Code == "review.model-residue");

        // DocxExporter skips empty TableBlock and preserves literal ** in BOM cells.
        var docx = Path.Combine(_temp, "bom-literal.docx");
        DocxExporter.Export(rendered.Manual, docx, new ExportOptions { Draft = true });
        using var doc = WordprocessingDocument.Open(docx, false);
        var tables = doc.MainDocumentPart!.Document!.Body!.Descendants<W.Table>().ToList();
        Assert.All(tables, t => Assert.True(t.Descendants<W.TableRow>().Any(), "Empty <w:tbl> must never be emitted."));
        Assert.Contains("皮帶 **A** 型", doc.MainDocumentPart.Document.Body.InnerText);
    }

    [Fact]
    public void Migration_sanitizes_dangling_base_machine_scope_and_orphans_with_clean_fk_check()
    {
        var dir = Path.Combine(_temp, "mig-clean");
        var paths = new AppPaths(dir);
        paths.EnsureCreated();
        var factory = new DataContextFactory(paths);

        // Apply all migrations prior to AddForeignKeysAndIndexes, then inject dirty historical records.
        using (var db = factory.Create())
        {
            db.Database.Migrate("20261111072121_RemoveTermBase");
            using var conn = db.Database.GetDbConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO Machines (Id, Code, Name, SeriesId, BaseMachineId, Variables, Features, Mechanisms, CreatedAt, UpdatedAt)
                VALUES (1, 'M-OLD', '舊機', NULL, 999, '{}', '[]', '[]', '2026-01-01', '2026-01-01');
                INSERT INTO Modules (Id, "Key", Title, Type, Scope, SeriesId, MachineId, BaseModuleId, BaseVersion, Version, SortOrder, Blocks, UpdatedAt)
                VALUES (10, 'k.dangling', '壞系列模組', 'Text', 'Series', 888, NULL, 777, 1, 1, 0, '[]', '2026-01-01');
                INSERT INTO Manuals (Id, MachineId, Title, ManualNo, Version, CreatedAt, UpdatedAt)
                VALUES (20, 1, '合法手冊', 'NO-1', '1.0', '2026-01-01', '2026-01-01');
                INSERT INTO ManualNodes (Id, ManualId, ParentId, SortOrder, Kind, Title, Numbered, Mode)
                VALUES (30, 20, 30, 0, 'Chapter', '自環章', 1, 'Reference');
                INSERT INTO Snapshots (Id, ManualId, Version, CreatedAt, Content)
                VALUES (40, 9999, '1.0', '2026-01-01', '{}');
                """;
            cmd.ExecuteNonQuery();
        }

        // Now run the latest migration (AddForeignKeysAndIndexes).
        using (var db = factory.Create())
        {
            db.Database.Migrate();
            var machine = db.Machines.Single(m => m.Id == 1);
            Assert.Null(machine.BaseMachineId);

            var mod = db.Modules.Single(m => m.Id == 10);
            Assert.Equal(ModuleScope.Builtin, mod.Scope);
            Assert.Null(mod.SeriesId);
            Assert.Null(mod.BaseModuleId);
            Assert.Null(mod.BaseVersion);

            var node = db.ManualNodes.Single(n => n.Id == 30);
            Assert.Null(node.ParentId);

            Assert.Empty(db.Snapshots.ToList());

            using var conn = db.Database.GetDbConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_key_check;";
            using var reader = cmd.ExecuteReader();
            Assert.False(reader.Read(), "PRAGMA foreign_key_check must report zero violations after migration.");
        }
    }

    [Fact]
    public async Task Shared_field_pill_removal_prompts_confirmation_in_library_and_workbench_and_build_title_normalizes_markers()
    {
        var data = Path.Combine(_temp, "ui-shared-confirm");
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                using var services = AppServices.Create(_ => new FakeChatClient("{}"));
                var window = new MainWindow();
                var dialogs = new AutoDialogs(new DialogService(window));
                services.Dialogs = dialogs;
                var main = new MainViewModel(services);
                var machine = services.Machines.List().Single();
                machine.Variables["電源"] = "AC 380V";
                services.Machines.Save(machine);

                var shared = services.Library.Create(new Module
                {
                    Key = "action.shared.confirm",
                    Title = "共用確認測試",
                    Scope = ModuleScope.Builtin,
                    Blocks = [new ParagraphBlock { Text = "本機電源為 {電源}，請核對。" }],
                }, "test");
                services.ChapterCatalog.SetChapter(shared.Id, ManualChapter.Action);

                // 1. LibraryViewModel: deleting {電源} triggers confirmation; Cancel preserves DB, Confirm saves.
                var library = new LibraryViewModel(services);
                library.Activate();
                library.ChapterFilter = library.ChapterFilters.Single(c => (ManualChapter)c.Value == ManualChapter.Action);
                await Task.Yield();
                library.SelectedItem = library.Items.Single(i => i.Module.Id == shared.Id);
                library.EditContentCommand.Execute(null);
                var libRun = library.Editor!.DisplayBlocks.OfType<TextRunBlockViewModel>().Single();
                libRun.Markdown = "本機電源已固定，請核對。";

                dialogs.NextConfirm = false;
                await library.SaveCommand.ExecuteAsync(null);
                Assert.Contains("{電源}", services.Library.Get(shared.Id)!.Blocks.OfType<ParagraphBlock>().Single().Text);
                Assert.True(library.Editor.IsDirty);

                dialogs.NextConfirm = true;
                await library.SaveCommand.ExecuteAsync(null);
                Assert.DoesNotContain("{電源}", services.Library.Get(shared.Id)!.Blocks.OfType<ParagraphBlock>().Single().Text);

                // 2. WorkbenchViewModel: inline edit on shared section also confirms before removing {型號}.
                var shared2 = services.Library.Create(new Module
                {
                    Key = "action.shared.wb",
                    Title = "工作台確認測試",
                    Scope = ModuleScope.Builtin,
                    Blocks = [new ParagraphBlock { Text = "設備型號：{型號}。" }],
                }, "test");
                var manual = services.SixChapterManuals.Create(machine.Id, "確認測試手冊", "C-1").Manual;
                var loaded = services.Manuals.Load(manual.Id)!;
                var ch2 = loaded.Roots.OrderBy(r => r.SortOrder).ElementAt(1);
                var addedNode = services.Manuals.AddLibraryModule(loaded, ch2, ch2.Children.Count, shared2.Id);
                main.OpenWorkbench(manual.Id);
                var wb = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
                var section = wb.ManualPreview.Single(s => s.Section.NodeId == addedNode.Id);
                Assert.True(section.IsShared);
                await section.AdjustCommand.ExecuteAsync(null);
                var wbRun = Assert.IsType<ModuleEditorViewModel>(section.Editor).DisplayBlocks.OfType<TextRunBlockViewModel>().Single();
                wbRun.Markdown = "設備型號已移除。";

                dialogs.NextConfirm = false;
                await section.SaveCommand.ExecuteAsync(null);
                Assert.Contains("{型號}", services.Library.Get(shared2.Id)!.Blocks.OfType<ParagraphBlock>().Single().Text);

                dialogs.NextConfirm = true;
                await section.SaveCommand.ExecuteAsync(null);
                Assert.DoesNotContain("{型號}", services.Library.Get(shared2.Id)!.Blocks.OfType<ParagraphBlock>().Single().Text);

                // 3. Non-shared BuildTitle converts literal 【待填：氣壓】 back into {氣壓}.
                var localEditor = new ModuleEditorViewModel(services, ModuleType.Text, "初始標題", [], null, "",
                    preserveAutomaticFields: false);
                localEditor.Title = "工作氣壓【待填：氣壓】說明";
                Assert.Equal("工作氣壓{氣壓}說明", localEditor.BuildTitle());
                localEditor.Dispose();

                // 4. TableCellEditorView and TablePreviewView rebind cleanly when DataGrid recycles a cell to another row.
                var tableBlock = new TableBlock
                {
                    Header = ["項目", "數值"],
                    Rows = [["行一", "值一"], ["行二", "值二"]],
                };
                var tableOwner = new ModuleEditorViewModel(services, ModuleType.Text, "表", [tableBlock], null, "");
                var tableVm = Assert.IsType<TableBlockViewModel>(Assert.Single(tableOwner.Blocks));
                var editView = new TableCellEditorView { DataContext = tableVm };
                var previewView = new TablePreviewView { DataContext = tableBlock };
                var tableWin = new Window { Width = 600, Height = 300, Content = new StackPanel { Children = { editView, previewView } } };
                tableWin.Show();
                Dispatcher.UIThread.RunJobs();

                var editGrid = Assert.IsType<DataGrid>(((StackPanel)editView.Content!).Children.OfType<DataGrid>().Single());
                var col0 = Assert.IsType<DataGridTemplateColumn>(editGrid.Columns[0]);
                var rowList = editGrid.ItemsSource.Cast<TableCellEditorView.CellRow>().ToList();
                var cellControl = Assert.IsType<TextBox>(col0.CellTemplate.Build(rowList[0]));
                cellControl.DataContext = rowList[0];
                cellControl.DataContext = rowList[1];
                cellControl.Text = "改後行二";
                Assert.Equal("行一", rowList[0].Cells[0].Text);
                Assert.Equal("改後行二", rowList[1].Cells[0].Text);

                var previewGrid = previewView.GetVisualDescendants().OfType<DataGrid>().Single();
                var pCol0 = Assert.IsType<DataGridTemplateColumn>(previewGrid.Columns[0]);
                var pRows = previewGrid.ItemsSource.Cast<object>().ToList();
                static string InlineOf(TextBlock tb) =>
                    string.Concat(tb.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));
                var pCell = Assert.IsType<TextBlock>(pCol0.CellTemplate.Build(pRows[0]));
                pCell.DataContext = pRows[0];
                Assert.Equal("行一", InlineOf(pCell));
                pCell.DataContext = pRows[1];
                Assert.Equal("行二", InlineOf(pCell));

                tableWin.Close();
                tableOwner.Dispose();

                window.Close();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
        }
    }

    [Fact]
    public async Task Sqlite_immediate_transactions_wait_on_busy_timeout_under_concurrent_writers()
    {
        var dir = Path.Combine(_temp, "sqlite-immediate");
        var paths = new AppPaths(dir);
        paths.EnsureCreated();
        var factory = new DataContextFactory(paths);
        DataBootstrap.Initialize(paths, factory, new AssetStore(paths), seedDirectory: null);

        var writerAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerA = Task.Run(() =>
        {
            using var db = factory.Create();
            using var tx = db.Database.BeginTransaction();
            _ = db.Settings.Count();
            db.Settings.Add(new AppSetting { Key = "test.concurrent.a", Value = "A" });
            db.SaveChanges();
            writerAStarted.TrySetResult();
            Thread.Sleep(250);
            tx.Commit();
        });

        await writerAStarted.Task;
        // Concurrent read-then-write transaction would immediately throw SQLITE_BUSY under BEGIN DEFERRED;
        // BEGIN IMMEDIATE waits cleanly via PRAGMA busy_timeout and commits both writers.
        var writerB = Task.Run(() =>
        {
            using var db = factory.Create();
            using var tx = db.Database.BeginTransaction();
            _ = db.Settings.Count();
            db.Settings.Add(new AppSetting { Key = "test.concurrent.b", Value = "B" });
            db.SaveChanges();
            tx.Commit();
        });

        await Task.WhenAll(writerA, writerB);
        using (var verify = factory.Create())
        {
            Assert.Equal("A", verify.Settings.Single(s => s.Key == "test.concurrent.a").Value);
            Assert.Equal("B", verify.Settings.Single(s => s.Key == "test.concurrent.b").Value);
        }
    }

    [Fact]
    public async Task Table_editor_coalesces_keystrokes_and_flushes_on_build_and_flyout_auto_closes()
    {
        var data = Path.Combine(_temp, "ui-111-perf");
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                using var services = AppServices.Create(_ => new FakeChatClient("{}"));
                var rows = Enumerable.Range(0, 60).Select(i => (IReadOnlyList<string>)[$"P-{i:D3}", $"料件 {i}"]).ToList();
                var table = new TableBlock { Header = ["料號", "品名"], Rows = rows.Select(r => r.ToList()).ToList() };
                var owner = new ModuleEditorViewModel(services, ModuleType.Bom, "清單", [table], null, "");
                var tableVm = Assert.IsType<TableBlockViewModel>(Assert.Single(owner.Blocks));
                var view = new TableCellEditorView { DataContext = tableVm };
                var win = new Window { Width = 640, Height = 400, Content = view };
                win.Show();
                Dispatcher.UIThread.RunJobs();

                var grid = view.GetVisualDescendants().OfType<DataGrid>().Single();
                var firstRow = grid.ItemsSource.Cast<TableCellEditorView.CellRow>().First();
                Assert.False(owner.IsDirty);
                Assert.Equal(0, view.CommitCount);

                // Rapid typing marks dirty immediately without running full-table SetCells on every keystroke.
                for (var step = 1; step <= 20; step++)
                    firstRow.Cells[1].Text = $"更新料件-{step}";
                Assert.True(owner.IsDirty);
                Assert.Equal(0, view.CommitCount);

                // Building/saving flushes pending cell edits synchronously with a single commit.
                var built = Assert.IsType<TableBlock>(tableVm.ToBlock());
                Assert.Equal(1, view.CommitCount);
                Assert.Equal("更新料件-20", built.Rows[0][1]);

                // FlyoutBehavior keeps KeepOpen buttons open and auto-closes regular action buttons.
                var keepOpenBtn = new Button { Content = "上移" };
                FlyoutBehavior.SetKeepOpen(keepOpenBtn, true);
                var actionBtn = new Button { Content = "新增" };
                var flyout = new Flyout { Content = new StackPanel { Children = { keepOpenBtn, actionBtn } } };
                var menuOwner = new Button { Content = "菜单", Flyout = flyout };
                FlyoutBehavior.SetAutoClose(menuOwner, true);
                win.Content = menuOwner;
                Dispatcher.UIThread.RunJobs();

                flyout.ShowAt(menuOwner);
                Dispatcher.UIThread.RunJobs();
                Assert.True(flyout.IsOpen);

                keepOpenBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.True(flyout.IsOpen);

                actionBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.False(flyout.IsOpen);

                win.Close();
                owner.Dispose();
                await Task.CompletedTask;
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
        }
    }

    [Fact]
    public async Task Long_running_audit_document_ocr_and_calibration_ocr_support_real_cancellation()
    {
        var data = Path.Combine(_temp, "ui-111-cancel");
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var auditStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var services = AppServices.Create(_ => new CancellableChatClient(auditStarted));
                var window = new MainWindow();
                var dialogs = new AutoDialogs(new DialogService(window));
                services.Dialogs = dialogs;
                services.Ai.SaveOptions(new AiOptions { Endpoint = "https://example.test/v1", Model = "cancel-test" });

                // 1. LabelsViewModel AI audit cancellation
                var labelsVm = new LabelsViewModel(services);
                labelsVm.Activate();
                var auditTask = labelsVm.AuditCommand.ExecuteAsync(null);
                await auditStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(labelsVm.IsAuditing);
                labelsVm.CancelAuditCommand.Execute(null);
                await auditTask;
                Assert.False(labelsVm.IsAuditing);
                Assert.Equal("已取消 AI 巡检。", labelsVm.AuditStatus);

                // 2. OcrAccuracyViewModel cancellation
                var ocrStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                services.OcrOverride = new CancellableOcrEngine(ocrStarted);
                var imgPath = Path.Combine(_temp, "cancel-ocr.png");
                File.WriteAllBytes(imgPath, [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
                var ocrVm = new OcrAccuracyViewModel(services);
                ocrVm.ImagePath = imgPath;
                var ocrTask = ocrVm.RunOcrCommand.ExecuteAsync(null);
                await ocrStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(ocrVm.IsBusy);
                ocrVm.CancelOcrCommand.Execute(null);
                await ocrTask;
                Assert.False(ocrVm.IsBusy);
                Assert.Equal("已取消识别。", ocrVm.Status);

                // 3. MachinesViewModel document OCR cancellation
                var docOcrStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                services.OcrOverride = new CancellableOcrEngine(docOcrStarted);
                var machinesVm = new MachinesViewModel(services);
                machinesVm.Activate();
                dialogs.NextFiles = [imgPath];
                var docTask = machinesVm.AddDocumentsCommand.ExecuteAsync(null);
                await docOcrStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(machinesVm.IsReading);
                machinesVm.CancelReadCommand.Execute(null);
                await docTask;
                Assert.False(machinesVm.IsReading);
                Assert.Contains("已取消读取", machinesVm.DocumentStatus);

                window.Close();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
        }
    }

    private sealed class CancellableChatClient(TaskCompletionSource started) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "{}"));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CancellableOcrEngine(TaskCompletionSource started) : IOcrEngine
    {
        public async Task<IReadOnlyList<OcrText>> RecognizeAsync(string imagePath, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return [];
        }
    }

    private static byte[] InjectJpegExifOrientation6WithGpsNote(byte[] jpeg)
    {
        // Minimal TIFF (little-endian) IFD0 with 1 entry: Tag 0x0112 (Orientation), Type 3 (SHORT), Count 1, Value 6.
        // Append an ASCII marker string after IFD0 to prove APP1 metadata is stripped.
        using var app1 = new MemoryStream();
        app1.Write("Exif\0\0"u8);
        app1.Write("II"u8);
        app1.Write([0x2A, 0x00, 0x08, 0x00, 0x00, 0x00]); // TIFF magic + IFD0 offset=8
        app1.Write([0x01, 0x00]); // 1 entry
        app1.Write([0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00]); // Orientation=6
        app1.Write([0x00, 0x00, 0x00, 0x00]); // next IFD = 0
        app1.Write("SECRET-GPS-TAG"u8);
        var payload = app1.ToArray();

        using var outMs = new MemoryStream();
        outMs.Write(jpeg, 0, 2); // SOI
        outMs.Write([0xFF, 0xE1]);
        Span<byte> len = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)(payload.Length + 2));
        outMs.Write(len);
        outMs.Write(payload);
        outMs.Write(jpeg, 2, jpeg.Length - 2);
        return outMs.ToArray();
    }

    private static byte[] InjectJpegExifOrientation1AndCom(byte[] jpeg)
    {
        using var app1 = new MemoryStream();
        app1.Write("Exif\0\0"u8);
        app1.Write("II"u8);
        app1.Write([0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, 0x01, 0x00]);
        app1.Write([0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00]);
        app1.Write([0x00, 0x00, 0x00, 0x00]);
        var app1Bytes = app1.ToArray();
        var comBytes = "CAMERA-SECRET"u8.ToArray();

        using var outMs = new MemoryStream();
        outMs.Write(jpeg, 0, 2);
        Span<byte> len = stackalloc byte[2];
        outMs.Write([0xFF, 0xE1]);
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)(app1Bytes.Length + 2));
        outMs.Write(len);
        outMs.Write(app1Bytes);

        outMs.Write([0xFF, 0xFE]);
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)(comBytes.Length + 2));
        outMs.Write(len);
        outMs.Write(comBytes);

        outMs.Write(jpeg, 2, jpeg.Length - 2);
        return outMs.ToArray();
    }

    private static byte[] InjectPngExifChunk(byte[] png, byte[] payload)
    {
        // Insert eXIf chunk right after IHDR (offset = 8 signature + 25 IHDR chunk = 33).
        using var ms = new MemoryStream();
        ms.Write(png, 0, 33);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
        ms.Write(len);
        ms.Write("eXIf"u8);
        ms.Write(payload);
        ms.Write([0x00, 0x00, 0x00, 0x00]); // placeholder CRC (normalizer removes chunk cleanly)
        ms.Write(png, 33, png.Length - 33);
        return ms.ToArray();
    }

    private sealed class SimpleModuleSource(params Module[] modules) : IModuleSource
    {
        private readonly Dictionary<int, Module> _byId = modules.ToDictionary(m => m.Id);
        public Module? GetModule(int id) => _byId.GetValueOrDefault(id);
        public ModuleRevision? GetRevision(int moduleId, int version) => null;
        public IReadOnlyList<Module> FindByKey(string key) => modules.Where(m => m.Key == key).ToList();
        public IReadOnlyList<Module> FindByType(ModuleType type) => modules.Where(m => m.Type == type).ToList();
    }
}
