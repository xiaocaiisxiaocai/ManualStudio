using System.Buffers.Binary;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DocumentFormat.OpenXml.Packaging;
using ManualStudio.AI;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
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
using ManualStudio.Import.Word;
using ManualStudio.Language;
using ManualStudio.Review;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class OptimizationRegressionTests
{
    [Fact]
    public void Parameterized_pending_markers_are_detected_and_highlighted_in_word()
    {
        Assert.True(InlineText.HasPendingMarker("請核對數據【待確認：來自舊手冊】"));
        Assert.Equal("請核對數據", InlineText.RemovePendingMarkers("請核對數據【待確認：來自舊手冊】"));

        var machine = new Machine { Id = 1, Code = "TEST-100", Name = "測試機" };
        var lineage = MachineLineage.Build(machine, _ => null);
        var pendingMod = new Module
        {
            Id = 1,
            Key = "safety.pending",
            Title = "安全",
            Type = ModuleType.Text,
            Blocks = [new ParagraphBlock { Text = "檢查設定【待確認：請核對實際機台】。" }],
        };
        var rawManual = new Manual { Id = 1, MachineId = 1, Title = "測試手冊", ManualNo = "T-1", Version = "1.0" };
        rawManual.Nodes.Add(new ManualNode { Id = 1, Kind = NodeKind.Module, ModuleId = 1, SortOrder = 0 });
        var rendered = new ManualRenderer(new DictModuleSource(pendingMod)).Render(rawManual, lineage);
        Assert.Contains(rendered.Issues, i => i.Code == "content.pending" && ReleaseRules.Blocks(i));

        var path = Path.Combine(Path.GetTempPath(), $"ms-pending-{Guid.NewGuid():N}.docx");
        try
        {
            DocxExporter.Export(rendered.Manual, path, new ExportOptions { Draft = true });
            using var doc = WordprocessingDocument.Open(path, false);
            var highlighted = doc.MainDocumentPart!.Document!.Body!
                .Descendants<W.Run>()
                .Where(r => r.RunProperties?.Highlight?.Val?.Value == W.HighlightColorValues.Yellow)
                .Select(r => r.InnerText)
                .ToList();
            Assert.Contains("【待確認：請核對實際機台】", highlighted);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Non_bmp_characters_and_asterisk_labels_survive_word_export_and_markdown_keys()
    {
        // U+20000 (CJK Extension B) is a UTF-16 surrogate pair.
        const string nonBmp = "\U00020000";
        Assert.Equal("****", string.Concat(InlineText.Parse("****").Select(r => r.Text)));

        // Surrogate pair movement, backspace and delete must stay atomic (never leave lone surrogates).
        Assert.Equal(2, MarkdownKeys.Move($"{nonBmp}a", 0, 1));
        Assert.Equal(0, MarkdownKeys.Move($"{nonBmp}a", 2, -1));
        Assert.Equal(3, MarkdownKeys.Move($"## {nonBmp}", 5, -1));
        Assert.Equal("a", MarkdownKeys.Backspace($"{nonBmp}a", 2)?.Text);
        Assert.Equal("a", MarkdownKeys.Delete($"{nonBmp}a", 0)?.Text);
        // Oversized numbered prefix must not throw OverflowException.
        Assert.Null(MarkdownKeys.Enter("999999999999999999999. 條目", 25, "\n"));

        var manual = new RenderedManual
        {
            Title = "字元測試",
            MachineCode = "TEST-200",
            Sections =
            [
                new RenderedSection
                {
                    NodeId = 1,
                    Level = 1,
                    Number = "1",
                    Title = "畫面",
                    Blocks =
                    [
                        new ParagraphBlock { Text = $"擴充字：{nonBmp}，星號：****。" },
                        new ScreenBlock
                        {
                            Elements =
                            [
                                new ScreenElement { Label = "****", Description = "保留星號標籤" },
                                new ScreenElement { Label = "A**B**C", Description = "含雙星號的按鍵" },
                            ],
                        },
                    ],
                },
            ],
        };

        var path = Path.Combine(Path.GetTempPath(), $"ms-nonbmp-{Guid.NewGuid():N}.docx");
        try
        {
            DocxExporter.Export(manual, path, new ExportOptions { Draft = true });
            using var doc = WordprocessingDocument.Open(path, false);
            var text = doc.MainDocumentPart!.Document!.Body!.InnerText;
            Assert.Contains(nonBmp, text);
            Assert.Contains("****", text);
            Assert.Contains("A**B**C", text);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Missing_field_edit_handles_duplicate_markers_one_char_separators_and_conflicts()
    {
        var dup = MissingFieldEdit.Apply("主電源：【待填：電源】，備用：【待填：電源】", "主電源：380V，備用：380V");
        Assert.Equal("主電源：【待填：電源】，備用：【待填：電源】", dup.Text);
        Assert.Equal("380V", dup.Filled["電源"]);
        Assert.Equal("主電源：{電源}，備用：{電源}", AutomaticFieldText.Restore("主電源：{電源}，備用：{電源}", dup.Text, new Dictionary<string, string>()));

        var tight = MissingFieldEdit.Apply("【待填：電源】、【待填：氣壓】", "380V、0.5 MPa");
        Assert.Equal("【待填：電源】、【待填：氣壓】", tight.Text);
        Assert.Equal("380V", tight.Filled["電源"]);
        Assert.Equal("0.5 MPa", tight.Filled["氣壓"]);

        Assert.Throws<InvalidOperationException>(() =>
            MissingFieldEdit.Apply("【待填：電源】與【待填：電源】", "380V與220V"));
    }

    [Fact]
    public void Block_markdown_ignores_empty_heading_and_bullet_markers()
    {
        var blocks = BlockMarkdown.Parse("## \n- \n實際內容");
        var paragraph = Assert.Single(blocks.OfType<ParagraphBlock>());
        Assert.Equal("實際內容", paragraph.Text);
        Assert.Empty(blocks.OfType<SubheadingBlock>());
        Assert.Empty(blocks.OfType<ListBlock>());
    }

    [Fact]
    public void Jpeg_with_large_exif_segment_reads_dimensions_from_file()
    {
        // Build a valid JPEG header with an 80 KB APP1 segment before SOF0 (640x480).
        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]); // SOI
        // Two 45 KB APP1 segments (total > 64 KB)
        Span<byte> len = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(len, 45000);
        var padding = new byte[45000 - 2];
        for (var seg = 0; seg < 2; seg++)
        {
            ms.Write([0xFF, 0xE1]);
            ms.Write(len);
            ms.Write(padding);
        }
        // SOF0: length=11, precision=8, height=480, width=640, components=1
        ms.Write([0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x01, 0xE0, 0x02, 0x80, 0x01, 0x01, 0x11, 0x00]);
        ms.Write([0xFF, 0xD9]); // EOI

        var path = Path.Combine(Path.GetTempPath(), $"ms-large-exif-{Guid.NewGuid():N}.jpg");
        try
        {
            File.WriteAllBytes(path, ms.ToArray());
            var size = ImageInfo.TryRead(path);
            Assert.Equal((640, 480), size);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Bom_rows_keep_braces_literal_and_lead_sections_inherit_chapter_title()
    {
        var machine = new Machine { Id = 1, Code = "CSZR-103C(TH)", Name = "收放板機" };
        var lineage = MachineLineage.Build(machine, _ => null);
        var bomModule = new Module
        {
            Id = 1,
            Key = "bom.test",
            Title = "清單",
            Type = ModuleType.Bom,
            Blocks = [new TableBlock { Header = ["料號", "規格"], Rows = [["P-01", "規格 {100} mm"]] }],
        };
        var leadModule = new Module
        {
            Id = 2,
            Key = "safety.lead",
            Title = "安全章節",
            Type = ModuleType.Text,
            Blocks =
            [
                new ParagraphBlock { Text = "檢查項目【待確認：確認事項】。" },
                new ParagraphBlock { Text = "本機為 CSZR-103C(TH)，誤貼 CSZR-103C(EU)。" },
            ],
        };
        var manual = new Manual { Id = 1, MachineId = 1, Title = "測試", ManualNo = "M-1", Version = "1.0" };
        var ch1 = new ManualNode { Id = 10, Kind = NodeKind.Chapter, Title = "安全章節", SortOrder = 0 };
        var ch1Lead = new ManualNode { Id = 11, Kind = NodeKind.Module, ModuleId = 2, Parent = ch1, ParentId = 10, SortOrder = 0 };
        ch1.Children.Add(ch1Lead);
        var ch6 = new ManualNode { Id = 20, Kind = NodeKind.Chapter, Title = "耗材清單", SortOrder = 1 };
        var ch6Bom = new ManualNode { Id = 21, Kind = NodeKind.Module, ModuleId = 1, Parent = ch6, ParentId = 20, SortOrder = 0 };
        ch6.Children.Add(ch6Bom);
        manual.Nodes.AddRange([ch1, ch1Lead, ch6, ch6Bom]);

        var rendered = new ManualRenderer(new DictModuleSource(bomModule, leadModule)).Render(manual, lineage);

        var bomSection = rendered.Manual.AllSections().Single(s => s.NodeId == 21);
        Assert.Equal("規格 {100} mm", bomSection.Blocks.OfType<TableBlock>().Single().Rows[0][1]);
        Assert.DoesNotContain(rendered.Issues, i => i.Code == "variable.missing" && i.Missing.Contains("100"));

        var leadSection = rendered.Manual.AllSections().Single(s => s.NodeId == 11);
        Assert.True(leadSection.IsLead);
        Assert.Equal("安全章節", leadSection.DisplayTitle);
        var review = Proofreader.Check(rendered.Manual, lineage, new ProofreadOptions());
        Assert.DoesNotContain(rendered.Issues, i => i.Message.Contains("「」"));
        Assert.DoesNotContain(review, i => i.Message.Contains("「」"));
        Assert.Contains(review, i => i.Code == "review.model-residue" && i.Message.Contains("CSZR-103C(EU)"));
        Assert.DoesNotContain(review, i => i.Code == "review.model-residue" && i.Message.Contains("CSZR-103C(TH)"));
    }

    [Fact]
    public void Language_import_and_ai_json_edge_cases_work_reliably()
    {
        // ChineseConverter keeps variables and avoids over-converting 同步帶輪
        var tw = ChineseConverter.Shared.ToTaiwan("设备 {電源} 使用同步带轮驱动。");
        Assert.Contains("{電源}", tw);
        Assert.Contains("同步帶輪", tw);

        // LabelMatcher Series scope requires non-null SeriesId
        var machine = new Machine { Id = 1, Code = "M1", Name = "M1", SeriesId = null };
        var lineage = MachineLineage.Build(machine, _ => null);
        Assert.False(LabelMatcher.IsVisible(new LabelEntry { Label = "A", Scope = ModuleScope.Series, SeriesId = null }, lineage));

        // VariableDetector captures pressure ranges & AC voltages, ignores DC and standard codes
        Assert.Empty(VariableDetector.FindModels("符合 ISO-9001 與 IEC-61131 規範，警報碼 ALM-1001。"));
        Assert.Equal(["0.4~0.6 MPa"], VariableDetector.FindValues(VariableDetector.Kind.Air, "氣壓範圍 0.4~0.6 MPa").ToList());
        Assert.Equal(["220VAC 50/60Hz"], VariableDetector.FindValues(VariableDetector.Kind.Power, "主電源 220VAC 50/60Hz，控制 110VDC").ToList());

        // Corrupt .doc OLE header throws InvalidDataException cleanly
        var corruptDoc = new byte[512];
        BinaryPrimitives.WriteUInt16LittleEndian(corruptDoc.AsSpan(30), 99);
        Assert.Throws<InvalidDataException>(() => WordBinaryReader.Read(corruptDoc));

        // Reasoning model output with <think> brackets and fenced JSON parses cleanly
        var reply = "<think>檢查章節 [1.1] 與 {範例} 後輸出結果</think>\n```json\n{\"findings\":[{\"section\":\"1 安全\"}]}\n```";
        Assert.True(AiJson.TryParse(reply, out var json, out var lenient));
        Assert.True(lenient);
        Assert.Equal(1, json.GetProperty("findings").GetArrayLength());
    }

    [Fact]
    public void Data_layer_guards_deletes_orphans_and_duplicate_screen_titles()
    {
        var dir = Directory.CreateTempSubdirectory("ms-opt-data-").FullName;
        try
        {
            var paths = new AppPaths(dir);
            paths.EnsureCreated();
            var factory = new DataContextFactory(paths);
            using (var db = factory.Create()) db.Database.Migrate();

            var assets = new AssetStore(paths);
            var settings = new SettingsService(factory);
            var library = new LibraryService(factory);
            var machines = new MachineService(factory);
            var manuals = new ManualService(factory, settings, assets);
            var six = new SixChapterManualService(factory);
            var imports = new ManualChapterImportService(factory);

            var machine = machines.Save(new Machine { Code = "OPT-1", Name = "測試機" });
            var baseMod = library.Create(new Module { Key = "safety.opt", Title = "基礎安全", Scope = ModuleScope.Builtin }, "t");
            var derived = library.Create(new Module
            {
                Key = "safety.opt",
                Title = "機型覆蓋",
                Scope = ModuleScope.Machine,
                MachineId = machine.Id,
                BaseModuleId = baseMod.Id,
                BaseVersion = baseMod.Version,
            }, "t");
            Assert.NotNull(library.Delete(baseMod.Id)); // blocked by derived override

            // AddScreens with replaceSameTitle: false preserves existing same-title screen
            var manual = six.Create(machine.Id, "OPT-1 手冊", "OPT-001").Manual;
            imports.AddScreens(manual.Id, [("a.png", "手動畫面", [new ScreenElement { Label = "啟動", Description = "原有說明" }])], "t", replaceSameTitle: false);
            imports.AddScreens(manual.Id, [("b.png", "手動畫面", [new ScreenElement { Label = "停止", Description = "新增說明" }])], "t", replaceSameTitle: false);
            var loaded = manuals.Load(manual.Id)!;
            var hmiRoot = loaded.Roots.OrderBy(n => n.SortOrder).ElementAt(2);
            Assert.Equal(2, loaded.Nodes.Count(n => n.ParentId == hmiRoot.Id));

            // Deleting manual cleans up per-manual modules and chapter binding settings
            var perManualModuleIds = loaded.Nodes
                .Where(n => n.ParentId == hmiRoot.Id && n.ModuleId is not null)
                .Select(n => n.ModuleId!.Value)
                .ToList();
            Assert.Equal(2, perManualModuleIds.Count);
            manuals.Delete(manual.Id);
            using (var db = factory.Create())
            {
                Assert.Empty(db.Modules.Where(m => perManualModuleIds.Contains(m.Id)).ToList());
                Assert.Empty(db.Settings.Where(s => s.Key.StartsWith($"manual.chapter.{manual.Id}.")).ToList());
            }

            // Cleanup derived then base succeeds
            Assert.Null(library.Delete(derived.Id));
            Assert.Null(library.Delete(baseMod.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Desktop_preview_bold_ordered_lists_table_columns_and_library_missing_vars_work()
    {
        var data = Directory.CreateTempSubdirectory("ms-opt-ui-").FullName;
        var previous = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                // MarkedText renders **bold** without raw asterisks
                var tb = new TextBlock();
                MarkedText.SetText(tb, "請按 **啟動** 鍵【待確認：核對】");
                var runs = tb.Inlines!.OfType<Run>().ToList();
                Assert.Contains(runs, r => r.Text == "啟動" && r.FontWeight == FontWeight.Bold);
                Assert.DoesNotContain(runs, r => (r.Text ?? "").Contains("**"));

                // Converters.ListItems formats ordered lists with 1. 2. 3.
                var ordered = Assert.IsAssignableFrom<IEnumerable<string>>(
                    Converters.ListItems.Convert(new ListBlock { Ordered = true, Items = ["甲", "乙"] }, typeof(IEnumerable<string>), null, CultureInfo.InvariantCulture));
                Assert.Equal(["1. 甲", "2. 乙"], ordered.ToList());

                // TableBlockViewModel preserves pipe characters on initial load before any cell edit
                var table = new TableBlock { Header = ["項目", "說明"], Rows = [["開關", "A | B"]] };
                var editor = new ModuleEditorViewModel(null!, ModuleType.Text, "表", [table], null, "", null, "t");
                var tableVm = Assert.IsType<TableBlockViewModel>(editor.Blocks.Single());
                Assert.Equal("A | B", Assert.IsType<TableBlock>(tableVm.ToBlock()).Rows[0][1]);

                // TableCellEditorView can add and remove columns cleanly
                var view = new TableCellEditorView { DataContext = tableVm };
                var win = new Window { Content = view, Width = 700, Height = 400 };
                win.Show();
                Dispatcher.UIThread.RunJobs();
                var buttons = view.GetVisualDescendants().OfType<Button>().ToList();
                var addCol = buttons.Single(b => b.Content as string == "增加列");
                var removeCol = buttons.Single(b => b.Content as string == "删除末列");
                addCol.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(3, Assert.IsType<TableBlock>(tableVm.ToBlock()).Header.Count);
                removeCol.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(2, Assert.IsType<TableBlock>(tableVm.ToBlock()).Header.Count);
                win.Close();

                // LibraryViewModel can edit and save a shared module that has 2+ missing machine variables
                using var services = AppServices.Create(_ => new FakeChatClient("{}"));
                var host = new MainWindow();
                services.Dialogs = new AutoDialogs(new DialogService(host));
                var machine = services.Machines.List().Single();
                machine.Variables.Remove("電源");
                machine.Variables.Remove("氣壓");
                services.Machines.Save(machine);
                var shared = services.Library.Create(new Module
                {
                    Key = "action.two-missing",
                    Title = "雙缺變量測試",
                    Scope = ModuleScope.Builtin,
                    Blocks = [new ParagraphBlock { Text = "需要 {電源} 與 {氣壓} 才能運行。" }],
                }, "t");
                var library = new LibraryViewModel(services);
                library.Activate();
                library.ChapterFilter = library.ChapterFilters.Single(c => (ManualChapter)c.Value == ManualChapter.Action);
                await Task.Yield();
                library.SelectedItem = library.Items.Single(i => i.Module.Id == shared.Id);
                library.EditContentCommand.Execute(null);
                var run = library.Editor!.DisplayBlocks.OfType<TextRunBlockViewModel>().Single();
                run.Markdown += " 確認安全。";
                await library.SaveCommand.ExecuteAsync(null);
                var reloaded = services.Library.Get(shared.Id)!;
                Assert.Equal("需要 {電源} 與 {氣壓} 才能運行。 確認安全。", reloaded.Blocks.OfType<ParagraphBlock>().Single().Text);
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, previous);
            SqliteConnection.ClearAllPools();
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public void Build_powershell_scripts_parse_cleanly_in_windows_powershell()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ManualStudio.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var buildDir = Path.Combine(root!.FullName, "build");
        var scripts = Directory.EnumerateFiles(buildDir, "*.ps1", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(scripts);
        foreach (var script in scripts)
        {
            var bytes = File.ReadAllBytes(script);
            var hasNonAscii = bytes.Any(b => b >= 0x80);
            if (Path.GetFileName(script).Equals("publish.ps1", StringComparison.OrdinalIgnoreCase))
                Assert.False(hasNonAscii, "build/publish.ps1 must stay pure ASCII for Windows PowerShell 5.1 safety.");
            if (hasNonAscii)
                Assert.True(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                    $"{Path.GetFileName(script)} contains non-ASCII text and must have a UTF-8 BOM for Windows PowerShell 5.1.");
        }

        // Batch launcher must stay pure ASCII with CRLF line endings for cmd.exe.
        var cmdPath = Path.Combine(buildDir, "installer", "安装.cmd");
        Assert.True(File.Exists(cmdPath));
        var cmdBytes = File.ReadAllBytes(cmdPath);
        Assert.All(cmdBytes, b => Assert.True(b < 0x80, "安装.cmd must stay pure ASCII."));
        var cmdText = System.Text.Encoding.ASCII.GetString(cmdBytes);
        Assert.DoesNotContain("\n", cmdText.Replace("\r\n", "", StringComparison.Ordinal));

        // Parse every .ps1 with the real Windows PowerShell 5.1 language parser.
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -Command \""
                + "$errors = @(); "
                + $"Get-ChildItem -LiteralPath '{buildDir.Replace("'", "''")}' -Filter '*.ps1' -Recurse | ForEach-Object {{ "
                + "$tok = $null; $err = $null; "
                + "[void][System.Management.Automation.Language.Parser]::ParseFile($_.FullName, [ref]$tok, [ref]$err); "
                + "if ($err) { $errors += ($err | ForEach-Object { $_.Extent.File + ':' + $_.Extent.StartLineNumber + ' ' + $_.Message }) } "
                + "}; if ($errors.Count -gt 0) { $errors -join [Environment]::NewLine; exit 1 }\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = System.Diagnostics.Process.Start(psi);
        Assert.NotNull(proc);
        var stdout = proc!.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        Assert.True(proc.WaitForExit(30_000), "powershell.exe syntax check timed out.");
        Assert.True(proc.ExitCode == 0, $"PowerShell 5.1 parse error:\n{stdout}\n{stderr}");
    }

    private sealed class DictModuleSource(params Module[] modules) : IModuleSource
    {
        private readonly Dictionary<int, Module> _byId = modules.ToDictionary(m => m.Id);
        public Module? GetModule(int id) => _byId.GetValueOrDefault(id);
        public ModuleRevision? GetRevision(int moduleId, int version) => null;
        public IReadOnlyList<Module> FindByKey(string key) => modules.Where(m => m.Key == key).ToList();
        public IReadOnlyList<Module> FindByType(ModuleType type) => modules.Where(m => m.Type == type).ToList();
    }
}
