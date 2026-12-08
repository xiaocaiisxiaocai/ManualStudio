using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
using ManualStudio.Import;
using ManualStudio.Ocr;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class WorkflowAndUiRegressionTests
{
    [Fact]
    public void Profile_value_unify_is_atomic_and_rolls_back_machine_variable_on_conflict()
    {
        var dir = Directory.CreateTempSubdirectory("ms-wf-atomic-").FullName;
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
            var profile = new ProfileValueService(manuals, library, machines);

            var machine = machines.Save(new Machine { Code = "ATOM-1", Name = "原子測試機" });
            var mod = library.Create(new Module
            {
                Key = "action.atom",
                Title = "動作",
                Scope = ModuleScope.Machine,
                MachineId = machine.Id,
                Blocks = [new ParagraphBlock { Text = "設備採用 AC220V 電源。" }],
            }, "t");
            var manual = new Manual { MachineId = machine.Id, Title = "原子手冊", ManualNo = "A-1", Version = "1.0" };
            ManualTree.AddModule(manual, null, mod);
            using (var db = factory.Create())
            {
                db.Manuals.Add(manual);
                db.SaveChanges();
            }
            var staleManual = manuals.Load(manual.Id)!;
            var freshManual = manuals.Load(manual.Id)!;
            freshManual.ManualNo = "A-2";
            manuals.SaveStructure(freshManual); // advances UpdatedAt so staleManual is stale

            var scanned = profile.Scan(staleManual, VariableDetector.Kind.Power);
            var key = Assert.Single(scanned).Key;

            // Applying with staleManual must fail AND must NOT persist the new machine variable.
            Assert.Throws<InvalidOperationException>(() =>
                profile.Apply(staleManual, VariableDetector.Kind.Power, new HashSet<string>([key]), "3相 380V", "t"));

            Assert.False(machines.Get(machine.Id)!.Variables.ContainsKey("電源"));
            Assert.Equal("設備採用 AC220V 電源。", library.Get(mod.Id)!.Blocks.OfType<ParagraphBlock>().Single().Text);

            // Applying with freshManual commits both machine variable and module replacement together.
            var applied = profile.Apply(freshManual, VariableDetector.Kind.Power, new HashSet<string>([key]), "3相 380V", "t");
            Assert.Equal(1, applied.Replacements);
            Assert.Equal("3相 380V", machines.Get(machine.Id)!.Variables["電源"]);
            Assert.Equal("設備採用 {電源} 電源。", library.Get(mod.Id)!.Blocks.OfType<ParagraphBlock>().Single().Text);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Chapter_import_rejects_stale_timestamp_and_cleans_up_orphaned_import_modules()
    {
        var dir = Directory.CreateTempSubdirectory("ms-wf-import-").FullName;
        try
        {
            var paths = new AppPaths(dir);
            paths.EnsureCreated();
            var factory = new DataContextFactory(paths);
            using (var db = factory.Create()) db.Database.Migrate();

            var assets = new AssetStore(paths);
            var settings = new SettingsService(factory);
            var machines = new MachineService(factory);
            var manuals = new ManualService(factory, settings, assets);
            var six = new SixChapterManualService(factory);
            var imports = new ManualChapterImportService(factory);

            var machine = machines.Save(new Machine { Code = "IMP-1", Name = "導入測試機" });
            var manual = six.Create(machine.Id, "導入手冊", "IMP-001").Manual;
            var staleAt = manual.UpdatedAt;

            // Advance manual timestamp independently.
            manual.ManualNo = "IMP-002";
            manuals.SaveStructure(manual);

            var bom1 = new BomTable("機構件", ["料號", "品名"], [["P-01", "螺絲"]]);
            Assert.Throws<InvalidOperationException>(() =>
                imports.ImportWorkbook(manual.Id, [bom1], "t", expectedUpdatedAt: staleAt));

            // First valid workbook import succeeds.
            imports.ImportWorkbook(manual.Id, [bom1], "t", expectedUpdatedAt: manual.UpdatedAt);
            var afterFirst = manuals.Load(manual.Id)!;
            var partsRoot = afterFirst.Roots.OrderBy(n => n.SortOrder).ElementAt(5);
            var firstImportModuleId = Assert.Single(afterFirst.Nodes, n => n.ParentId == partsRoot.Id).ModuleId!.Value;

            // Second workbook import replaces the first AND deletes the orphaned first import module.
            var bom2 = new BomTable("電料件", ["料號", "品名"], [["E-01", "繼電器"]]);
            imports.ImportWorkbook(manual.Id, [bom2], "t", expectedUpdatedAt: afterFirst.UpdatedAt);
            using (var db = factory.Create())
            {
                Assert.Null(db.Modules.Find(firstImportModuleId));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Per_manual_new_modules_stay_out_of_shared_chapter_catalog()
    {
        var dir = Directory.CreateTempSubdirectory("ms-wf-catalog-").FullName;
        try
        {
            var paths = new AppPaths(dir);
            paths.EnsureCreated();
            var factory = new DataContextFactory(paths);
            using (var db = factory.Create()) db.Database.Migrate();

            var assets = new AssetStore(paths);
            var settings = new SettingsService(factory);
            var machines = new MachineService(factory);
            var manuals = new ManualService(factory, settings, assets);
            var six = new SixChapterManualService(factory);
            var catalog = new ManualChapterCatalogService(factory);

            var machine = machines.Save(new Machine { Code = "CAT-1", Name = "歸類機" });
            var manual = six.Create(machine.Id, "歸類手冊", "CAT-001").Manual;
            var chapter2 = manual.Roots.OrderBy(n => n.SortOrder).ElementAt(1);
            var addedNode = manuals.AddNewModule(manual, chapter2, 0, ModuleType.Text, "本冊獨有動作說明", "t");

            var entry = catalog.List().Single(e => e.Module.Id == addedNode.ModuleId);
            Assert.Contains(".local.", entry.Module.Key);
            Assert.False(entry.IsReusable);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Field_label_and_library_services_enforce_integrity_and_fail_closed_guards()
    {
        var dir = Directory.CreateTempSubdirectory("ms-wf-guards-").FullName;
        try
        {
            var paths = new AppPaths(dir);
            paths.EnsureCreated();
            var factory = new DataContextFactory(paths);
            using (var db = factory.Create()) db.Database.Migrate();

            var machines = new MachineService(factory);
            var library = new LibraryService(factory);
            var fields = new ManualFieldService(factory);
            var labels = new LabelService(factory);
            var settings = new SettingsService(factory);

            var m1 = machines.Save(new Machine { Code = "DUP-1", Name = "一號機" });
            var m2 = machines.Save(new Machine { Code = "DUP-2", Name = "二號機" });
            var manual = new Manual { MachineId = m1.Id, Title = "M", ManualNo = "1", Version = "1.0" };
            using (var db = factory.Create())
            {
                db.Manuals.Add(manual);
                db.SaveChanges();
            }

            // Duplicate Machine.Code via ManualFieldService must be rejected.
            Assert.Throws<InvalidOperationException>(() =>
                fields.Save(manual, new Dictionary<string, string> { [VariableCatalog.Model] = "DUP-2" }));
            Assert.Equal("DUP-1", machines.Get(m1.Id)!.Code);

            // LabelService rejects Series without SeriesId and Machine without MachineId.
            Assert.Throws<InvalidOperationException>(() =>
                labels.Save(new LabelEntry { Label = "啟動", Description = "啟動設備", Scope = ModuleScope.Series, SeriesId = null }, "t"));
            Assert.Throws<InvalidOperationException>(() =>
                labels.Save(new LabelEntry { Label = "停止", Description = "停止設備", Scope = ModuleScope.Machine, MachineId = null }, "t"));

            // LibraryService.Delete blocks last provider of a ManualTemplate key.
            var tplMod = library.Create(new Module { Key = "tpl.unique", Title = "骨架模組", Scope = ModuleScope.Builtin }, "t");
            using (var db = factory.Create())
            {
                db.Templates.Add(new ManualTemplate
                {
                    Name = "測試骨架",
                    Nodes = [new TemplateNode { Kind = NodeKind.Module, ModuleKey = "tpl.unique" }],
                });
                db.SaveChanges();
            }
            var templateReason = library.Delete(tplMod.Id);
            Assert.NotNull(templateReason);
            Assert.Contains("骨架", templateReason);

            // LibraryService.Delete fails closed when six-chapter.bindings.* JSON is corrupt.
            var orphanMod = library.Create(new Module { Key = "action.orphan", Title = "孤立模組", Scope = ModuleScope.Builtin }, "t");
            settings.Set("six-chapter.bindings.999", "{not-valid-json");
            var corruptReason = library.Delete(orphanMod.Id);
            Assert.NotNull(corruptReason);
            Assert.Contains("无法读取", corruptReason);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Workbench_cancel_with_confirm_and_inline_convert_to_local_protect_edits_and_shared_library()
    {
        await WithHeadlessApp(async (services, main, dialogs, window) =>
        {
            var machine = services.Machines.List().Single();
            var shared = services.Library.Create(new Module
            {
                Key = "action.shared-inline",
                Title = "共用動作節",
                Scope = ModuleScope.Builtin,
                Blocks = [new ParagraphBlock { Text = "共用原始內容。" }],
            }, "t");
            services.SixChapterManuals.SetBindings(machine.Id, [shared.Id], []);
            var manual = services.SixChapterManuals.Create(machine.Id, "工作台測試手冊", "WB-1").Manual;
            main.OpenWorkbench(manual.Id);
            var wb = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            Dispatcher.UIThread.RunJobs();

            var sec = wb.ManualPreview.Single(s => s.Section.ModuleId == shared.Id);
            Assert.True(sec.IsShared);
            await sec.AdjustCommand.ExecuteAsync(null);
            Assert.True(sec.IsAdjusting);

            // Clean cancel closes immediately without showing a confirmation dialog.
            dialogs.NextConfirm = false;
            await sec.CancelWithConfirmCommand.ExecuteAsync(null);
            Assert.False(sec.IsAdjusting);

            // Dirty cancel asks confirmation; declining keeps editor open & text intact.
            await sec.AdjustCommand.ExecuteAsync(null);
            var editor = Assert.IsType<ModuleEditorViewModel>(sec.Editor);
            var run = editor.Blocks.OfType<TextRunBlockViewModel>().Single();
            run.Markdown = "只在工作台輸入的臨時內容。";
            dialogs.NextConfirm = false;
            await sec.CancelWithConfirmCommand.ExecuteAsync(null);
            Assert.True(sec.IsAdjusting);
            Assert.Equal("只在工作台輸入的臨時內容。", run.Markdown);

            // Clicking 仅改本册 carries the unsaved edits to the new local copy and leaves the shared module untouched!
            dialogs.NextConfirm = true;
            await sec.ConvertToLocalCommand.ExecuteAsync(null);
            Assert.Equal("共用原始內容。", services.Library.Get(shared.Id)!.Blocks.OfType<ParagraphBlock>().Single().Text);
            var localSec = wb.ManualPreview.Single(s => s.IsAdjusting);
            Assert.False(localSec.IsShared);
            Assert.NotEqual(shared.Id, localSec.Section.ModuleId);
            Assert.Contains(localSec.Section.Blocks.OfType<ParagraphBlock>(), p => p.Text == "只在工作台輸入的臨時內容。");

            // Cleanly discard dirty changes when user confirms CancelWithConfirm.
            var localRun = Assert.IsType<ModuleEditorViewModel>(localSec.Editor).Blocks.OfType<TextRunBlockViewModel>().Single();
            localRun.Markdown = "待放棄的草稿";
            dialogs.NextConfirm = true;
            await localSec.CancelWithConfirmCommand.ExecuteAsync(null);
            Assert.False(localSec.IsAdjusting);
            Assert.DoesNotContain(wb.ManualPreview.SelectMany(s => s.Section.Blocks).OfType<ParagraphBlock>(), p => p.Text == "待放棄的草稿");
        });
    }

    [Fact]
    public async Task Pinned_older_shared_node_saves_as_local_override_without_overwriting_newer_library_version()
    {
        await WithHeadlessApp(async (services, main, dialogs, window) =>
        {
            var machine = services.Machines.List().Single();
            var shared = services.Library.Create(new Module
            {
                Key = "action.pinned-guard",
                Title = "版本鎖定節",
                Scope = ModuleScope.Builtin,
                Blocks = [new ParagraphBlock { Text = "第一版共用內容。" }],
            }, "t");
            // Create a manual referencing v1, then advance the shared library to v2.
            var manual = services.SixChapterManuals.Create(machine.Id, "鎖定版本手冊", "PIN-1").Manual;
            var chapter2 = manual.Roots.OrderBy(n => n.SortOrder).ElementAt(1);
            var node = services.Manuals.AddLibraryModule(manual, chapter2, 0, shared.Id);
            node.PinnedVersion = 1;
            services.Manuals.SaveStructure(manual);

            var v2 = services.Library.Get(shared.Id)!;
            v2.Blocks = [new ParagraphBlock { Text = "第二版最新共用內容。" }];
            services.Library.Save(v2, "t");
            Assert.Equal(2, services.Library.Get(shared.Id)!.Version);

            main.OpenWorkbench(manual.Id);
            var wb = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            var sec = wb.ManualPreview.Single(s => s.Section.ModuleId == shared.Id);
            await sec.AdjustCommand.ExecuteAsync(null);
            var run = Assert.IsType<ModuleEditorViewModel>(sec.Editor).Blocks.OfType<TextRunBlockViewModel>().Single();
            run.Markdown = "在舊鎖定版本上的修改。";
            await sec.SaveCommand.ExecuteAsync(null);

            // Library v2 must remain untouched; the manual node must now point to a local override.
            Assert.Equal("第二版最新共用內容。", services.Library.Get(shared.Id)!.Blocks.OfType<ParagraphBlock>().Single().Text);
            Assert.Equal(2, services.Library.Get(shared.Id)!.Version);
            var updatedSec = wb.ManualPreview.Single(s => s.Section.Blocks.OfType<ParagraphBlock>().Any(p => p.Text == "在舊鎖定版本上的修改。"));
            Assert.NotEqual(shared.Id, updatedSec.Section.ModuleId);
        });
    }

    [Fact]
    public async Task Inline_section_editor_exposes_reconnected_ai_ocr_width_notice_and_collect_controls()
    {
        await WithHeadlessApp(async (services, main, dialogs, window) =>
        {
            var machine = services.Machines.List().Single();
            if (!machine.Features.Contains("Robot"))
            {
                machine.Features.Add("Robot");
                services.Machines.Save(machine);
            }
            var lineage = services.Machines.Lineage(machine.Id);
            var screen = new ScreenBlock
            {
                Caption = "主畫面",
                Elements = [new ScreenElement { Label = "啟動", Description = "啟動設備。" }],
            };
            using var editor = new ModuleEditorViewModel(
                services,
                ModuleType.Text,
                "綜合編輯測試",
                [
                    new NoticeBlock { Level = NoticeLevel.Caution, Text = "注意安全", Condition = Condition.Parse("Robot") },
                    new ImageBlock { Asset = "cszr103c-auto.jpg", Caption = "示意圖", WidthPercent = 80 },
                    screen,
                ],
                null,
                "測試",
                lineage,
                "action.ui-check");

            var screenVm = editor.Blocks.OfType<ScreenBlockViewModel>().Single();
            screenVm.Candidates.Add(new OcrCandidateViewModel(
                new OcrCandidate(new OcrText("復歸", 0.91, new PixelBox(5, 5, 40, 20)), "復歸", null, false)));

            var view = new InlineSectionEditorView { DataContext = editor };
            var host = new Window { Content = view, Width = 980, Height = 800 };
            host.Show();
            Dispatcher.UIThread.RunJobs();

            var buttons = view.GetVisualDescendants().OfType<Button>()
                .Select(b => b.Content as string)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            Assert.Contains("AI 起草本节", buttons);
            Assert.Contains("重新识别", buttons);
            Assert.Contains("AI 补齐说明", buttons);
            Assert.Contains("收录到释义库", buttons);
            Assert.Contains("加入选中", buttons);
            Assert.Contains("忽略所选", buttons);
            Assert.Single(view.GetVisualDescendants().OfType<NumericUpDown>());
            Assert.NotEmpty(view.GetVisualDescendants().OfType<ComboBox>());

            // Adding selected candidate preserves OCR confidence metadata.
            screenVm.AddCandidatesCommand.Execute(null);
            var added = Assert.Single(screenVm.Elements, e => e.Label == "復歸");
            Assert.Equal(0.91, added.OcrScore);

            host.Close();
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Debounced_text_and_running_operation_guards_work_reliably()
    {
        await WithHeadlessApp(async (services, main, dialogs, window) =>
        {
            // Running operation guard covers OcrAccuracy, Workbench export, Settings backup, and blocks navigation.
            Assert.False(main.HasRunningOperations);
            main.OcrAccuracy.IsBusy = true;
            Assert.True(main.HasRunningOperations);
            main.OcrAccuracy.IsBusy = false;

            var machine = services.Machines.List().Single();
            var manual = services.SixChapterManuals.Create(machine.Id, "狀態守衛手冊", "G-1").Manual;
            main.OpenWorkbench(manual.Id);
            var wb = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            wb.IsExporting = true;
            Assert.True(main.HasRunningOperations);
            main.NavIndex = 5;
            await Task.Yield();
            Assert.Same(wb, main.CurrentPage);
            Assert.Contains(dialogs.Messages, m => m.StartsWith("操作尚未完成:", StringComparison.Ordinal));
            dialogs.Messages.Clear();
            wb.IsExporting = false;

            main.PageIndex = 1;
            main.Maintenance.SelectedIndex = 4;
            await Task.Yield();
            main.Settings.IsBackupBusy = true;
            Assert.True(main.HasRunningOperations);
            main.Maintenance.SelectedIndex = 0;
            await Task.Yield();
            Assert.Equal(4, main.Maintenance.SelectedIndex);
            dialogs.Messages.Clear();
            main.Settings.IsBackupBusy = false;

            // DebouncedText works from an initial empty string (TwoWay binding without pre-setting non-empty text),
            // fires after the debounce timer, flushes on Enter, LostFocus and Detach, and clears immediately.
            var box = new TextBox();
            var other = new TextBox();
            var boundValue = "";
            box.PropertyChanged += (_, e) =>
            {
                if (e.Property == DebouncedText.TextProperty)
                    boundValue = DebouncedText.GetText(box) ?? "";
            };
            var host = new Window { Width = 300, Height = 160, Content = new StackPanel { Children = { box, other } } };
            host.Show();
            Dispatcher.UIThread.RunJobs();

            DebouncedText.SetText(box, "");
            box.Focus();
            box.Text = "空值起打";
            Assert.Equal("", boundValue);
            await Task.Delay(260);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("空值起打", boundValue);

            box.Text = "回車刷新";
            Assert.Equal("空值起打", boundValue);
            box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.Equal("回車刷新", boundValue);

            box.Text = "失焦刷新";
            Assert.Equal("回車刷新", boundValue);
            other.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("失焦刷新", boundValue);

            box.Text = "卸載刷新";
            Assert.Equal("失焦刷新", boundValue);
            host.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("卸載刷新", boundValue);
            host.Close();

            // Clearing flushes immediately.
            box.Text = "";
            Assert.Equal("", boundValue);

            // Screen upload deduplicates identical stripped titles within the same batch.
            var deduped = WorkbenchViewModel.DeduplicateScreenTitles(["01 手動畫面.png", "02 手動畫面.png", "03 自動畫面.png", "04 手動畫面.png"]);
            Assert.Equal(["手動畫面", "手動畫面 (2)", "自動畫面", "手動畫面 (3)"], deduped);
        });
    }

    [Fact]
    public async Task Long_running_ai_and_settings_and_editor_draft_operations_cancel_cleanly()
    {
        var blockingClient = new BlockingChatClient();
        await WithHeadlessApp(async (services, main, dialogs, window) =>
        {
            services.Ai.SaveOptions(new AiOptions { Endpoint = "https://example.test/v1", Model = "cancel-test" });
            var machine = services.Machines.List().Single();
            services.Ai.AddDocument(machine.Id, "規格書.txt", "伺服馬達驅動升降機構。", DocumentKind.Spec);
            var manual = services.SixChapterManuals.Create(machine.Id, "取消測試手冊", "C-1").Manual;

            // 1. Workbench AI review cancellation
            main.OpenWorkbench(manual.Id);
            var wb = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            var reviewTask = wb.ReviewWithAiCommand.ExecuteAsync(null);
            await blockingClient.WaitForRequestAsync();
            Assert.True(wb.IsAiBusy);
            wb.CancelAiCommand.Execute(null);
            await reviewTask;
            Assert.False(wb.IsAiBusy);
            Assert.Contains("已取消", wb.Status);

            // 2. Settings TestAi cancellation
            main.PageIndex = 1;
            main.Maintenance.SelectedIndex = 4;
            await Task.Yield();
            var testTask = main.Settings.TestAiCommand.ExecuteAsync(null);
            await blockingClient.WaitForRequestAsync();
            Assert.True(main.Settings.IsTesting);
            main.Settings.CancelTestAiCommand.Execute(null);
            await testTask;
            Assert.False(main.Settings.IsTesting);
            Assert.Contains("已取消", main.Settings.AiStatus);

            // 3. ModuleEditor DraftWithAi cancellation
            using var editor = new ModuleEditorViewModel(services, ModuleType.Text, "動作", [], null, "",
                services.Machines.Lineage(machine.Id), "action.cancel-test");
            var draftTask = editor.DraftWithAiCommand.ExecuteAsync(null);
            await blockingClient.WaitForRequestAsync();
            Assert.True(editor.IsDrafting);
            editor.CancelDraftCommand.Execute(null);
            await draftTask;
            Assert.False(editor.IsDrafting);
            Assert.Contains("已取消", editor.AiStatus);
        }, blockingClient);
    }

    private static async Task WithHeadlessApp(Func<AppServices, MainViewModel, AutoDialogs, MainWindow, Task> run, IChatClient? client = null)
    {
        var data = Directory.CreateTempSubdirectory("ms-wf-ui-").FullName;
        var previous = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                using var services = AppServices.Create(_ => client ?? new FakeChatClient("{}"));
                Converters.Assets = services.Assets;
                var window = new MainWindow { Width = 1440, Height = 900 };
                var dialogs = new AutoDialogs(new DialogService(window));
                services.Dialogs = dialogs;
                var main = new MainViewModel(services);
                window.DataContext = main;
                window.Show();
                try { await run(services, main, dialogs, window); }
                finally { window.Close(); }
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

    private sealed class BlockingChatClient : IChatClient
    {
        private readonly SemaphoreSlim _started = new(0);

        public async Task WaitForRequestAsync()
        {
            if (!await _started.WaitAsync(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Timed out waiting for chat request.");
        }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _started.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "{}"));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() => _started.Dispose();
    }
}
