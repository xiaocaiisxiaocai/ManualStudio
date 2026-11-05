using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using ManualStudio.Import;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using W = DocumentFormat.OpenXml.Wordprocessing;

[assembly: AvaloniaTestApplication(typeof(ManualStudio.Tests.TestAppBuilder))]

namespace ManualStudio.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>
/// Real dialogs never return in headless tests, so this answers them: first (or <see cref="NextChoice"/>) choice,
/// AI drafts accepted, messages recorded. File pickers are not used by the tests.
/// </summary>
public sealed class AutoDialogs(IDialogService inner) : IDialogService
{
    public List<string> Messages { get; } = [];
    public List<string> Drafts { get; } = [];
    public object? NextChoice { get; set; }
    public string? NextFolder { get; set; }
    public Func<string, string, Task<SaveDecision>>? AskSaveHandler { get; set; }

    public Task<string?> PickImageAsync() => inner.PickImageAsync();
    public Task<string?> PickWordTemplateAsync() => inner.PickWordTemplateAsync();
    public Task<string?> PickFileAsync(string title, string kind, IReadOnlyList<string> patterns) => inner.PickFileAsync(title, kind, patterns);
    public Task<IReadOnlyList<string>> PickFilesAsync(string title, string kind, IReadOnlyList<string> patterns) => inner.PickFilesAsync(title, kind, patterns);
    public Task<string?> SaveWordAsync(string suggestedName, string? startFolder) => inner.SaveWordAsync(suggestedName, startFolder);
    public Task<string?> SaveFileAsync(string title, string suggestedName, string kind, string extension, string? startFolder) =>
        inner.SaveFileAsync(title, suggestedName, kind, extension, startFolder);
    public Task<string?> PickFolderAsync(string title, string? startFolder) => NextFolder is null
        ? inner.PickFolderAsync(title, startFolder)
        : Task.FromResult<string?>(NextFolder);

    /// <summary>What a confirmation answers; the default is "no", which keeps destructive tests harmless.</summary>
    public bool NextConfirm { get; set; }

    public Task<bool> ConfirmAsync(string title, string message, string okText = "确定")
    {
        Messages.Add($"{title}: {message}");
        return Task.FromResult(NextConfirm);
    }

    /// <summary>What "未保存的修改" answers; saving is the safe default, Cancel makes a test check that the action aborts.</summary>
    public SaveDecision NextSave { get; set; } = SaveDecision.Save;

    public Task<SaveDecision> AskSaveAsync(string title, string message)
    {
        Messages.Add($"{title}: {message}");
        return AskSaveHandler?.Invoke(title, message) ?? Task.FromResult(NextSave);
    }

    public Task ShowMessageAsync(string title, string message)
    {
        Messages.Add($"{title}: {message}");
        return Task.CompletedTask;
    }

    public Task<FormResult?> AskAsync(string title, string? textLabel, string initialText = "", string? choiceLabel = null, IReadOnlyList<Choice>? choices = null)
    {
        var choice = choices?.FirstOrDefault(c => Equals(c.Value, NextChoice)) ?? choices?.FirstOrDefault();
        return Task.FromResult<FormResult?>(new FormResult(initialText.Length > 0 ? initialText : "test", choice?.Value));
    }

    public Task<string?> EditTextAsync(string title, string? message, string text, bool readOnly = false) => Task.FromResult<string?>(null);

    public List<(string Title, IReadOnlyList<Assembly.DiffLine> Lines)> Diffs { get; } = [];

    public Task ShowDiffAsync(string title, string legend, IReadOnlyList<Assembly.DiffLine> lines)
    {
        Diffs.Add((title, lines));
        return Task.CompletedTask;
    }

    public Task<DraftDecision?> ReviewDraftAsync(string title, IReadOnlyList<Block> blocks, IReadOnlyList<string> warnings, bool canAppend)
    {
        Drafts.Add(title);
        return Task.FromResult<DraftDecision?>(DraftDecision.Replace);
    }

    public void OpenWithShell(string path)
    {
    }
}

/// <summary>
/// Drives the real views headlessly against a fresh database: catches binding/template errors that only show at runtime
/// and writes screenshots to <c>out/ui-snapshots</c> for visual review.
/// </summary>
[Collection(nameof(GlobalLogCollection))]
public sealed class UiSmokeTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("ms-ui-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_data, recursive: true);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ManualStudio.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? Path.GetTempPath();
    }

    private static string CreateMultiModelReference(string path)
    {
        static W.Paragraph Heading(string text, int outline) => new(
            new W.ParagraphProperties(new W.OutlineLevel { Val = outline }),
            new W.Run(new W.Text(text)));
        static W.Paragraph Text(string text) => new(new W.Run(new W.Text(text)));

        using var document = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();
        main.Document = new W.Document(new W.Body(
            Heading("1 三型號改機：CSLF-200HC / CSUF-200HC / CSZR-300C", 0),
            Text("CSLF-200HC 使用左側機構，CSUF-200HC 使用右側機構，CSZR-300C 使用共用輸送線。"),
            Heading("1.1 操作差異", 1),
            Text("啟動前分別確認 CSLF-200HC、CSUF-200HC 與 CSZR-300C 的治具。")));
        main.Document.Save();
        return path;
    }

    /// <summary>Answers like a model would, picking the task from the prompt.</summary>
    private static string FakeModel(IReadOnlyList<ChatMessage> messages, int call)
    {
        var prompt = messages[^1].Text;
        if (prompt.Contains("需要撰寫說明的元件："))
        {
            var labels = prompt[prompt.IndexOf("需要撰寫說明的元件：", StringComparison.Ordinal)..].Split('\n').Skip(1)
                .TakeWhile(l => l.StartsWith("- ", StringComparison.Ordinal)).Select(l => l[2..].Split('（')[0]);
            return JsonSerializer.Serialize(new { labels = labels.Select(l => new { label = l, kind = "Button", description = $"按此鍵可{l}。" }) });
        }
        if (prompt.Contains("## 待校對的手冊內容"))
        {
            var heading = prompt.Split('\n').First(l => l.StartsWith("### ", StringComparison.Ordinal))[4..];
            return JsonSerializer.Serialize(new { findings = new[] { new { section = heading, quote = "", problem = "測試意見：與規格書不符", suggestion = "", severity = "warning" } } });
        }
        if (prompt.Contains("## 模組庫"))
        {
            var lines = prompt.Split('\n');
            var free = lines.First(l => l.EndsWith("｜否", StringComparison.Ordinal)).Split('｜')[0];
            var section = lines.SkipWhile(l => l != "## 手冊目前的章節").ElementAt(3);
            return JsonSerializer.Serialize(new { suggestions = new object[]
            {
                new { kind = "add", key = free, reason = "機構清單需要" },
                new { kind = "remove", title = section, reason = "本機沒有此機構" },
                new { kind = "missing", title = "推板氣缸保養", reason = "保養表沒有" },
            } });
        }
        if (prompt.Contains("## 畫面文字釋義庫"))
        {
            var ids = Regex.Matches(prompt, @"^\[(\d+)\]", RegexOptions.Multiline).Take(2).Select(m => int.Parse(m.Groups[1].Value)).ToArray();
            return JsonSerializer.Serialize(new { findings = new[] { new { ids, problem = "說法不一致", suggestion = "統一用語" } } });
        }
        if (prompt.Contains("## 待檢查"))
        {
            var index = Regex.Match(prompt, @"\[(\d+)\] 原文").Groups[1].Value;
            return $$"""{"findings":[{"index":{{index}},"problem":"漏譯「伺服」","suggestion":"…"}]}""";
        }
        return """{"blocks":[{"type":"subheading","text":"升降機構"},{"type":"paragraph","text":"升降機構由伺服馬達驅動。"}],"sources":["CSZR-103C 規格書.docx"],"missing":["升降速度"]}""";
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Main_pages_and_workbench_render_with_seed_data()
    {
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _data);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        var snapshots = Path.Combine(RepoRoot(), "out", "ui-snapshots");
        Directory.CreateDirectory(snapshots);

        await session.Dispatch(async () =>
        {
            var model = new FakeChatClient(FakeModel);
            var services = AppServices.Create(_ => model);
            Converters.Assets = services.Assets;
            var window = new MainWindow();
            var dialogs = new AutoDialogs(new DialogService(window));
            services.Dialogs = dialogs;
            services.Ai.SaveOptions(new AI.AiOptions { Endpoint = "http://localhost:11434/v1", Model = "fake" });
            var main = new MainViewModel(services);
            window.DataContext = main;
            window.Show();

            // R4 guard: the app must load Semi (theme + DataGrid) and must not fall back to Fluent.
            var appStyles = Application.Current!.Styles;
            Assert.Contains(appStyles, style => style.GetType().Name == "SemiTheme");
            Assert.Contains(appStyles, style => style.GetType().Name == "DataGridSemiTheme");
            Assert.DoesNotContain(appStyles, style => style.GetType().Name == "FluentTheme");

            void Snap(string name)
            {
                Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()!.Save(Path.Combine(snapshots, name + ".png"), new PngBitmapEncoderOptions());
            }

            Snap("01-manuals");
            // M4: the Semi theme must also hold in dark mode on a real page.
            Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            Snap("01-manuals-dark");
            Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
            Assert.True(services.SeedImported);
            Assert.NotNull(main.Manuals.NewMachine);
            Assert.NotNull(main.Manuals.NewTemplate);

            main.Manuals.NewManualNo = "SAA-103C-OM-001";
            await main.Manuals.CreateCommand.ExecuteAsync(null);
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            Assert.Equal(7, workbench.Roots.Count);
            Assert.Contains("警告", workbench.IssueSummary);
            Snap("02-workbench");

            var hmi = workbench.Roots.Single(r => r.Title == "人機介面操作說明");
            workbench.SelectedNode = hmi.Children.Single(c => c.Title == "自動畫面");
            var editor = Assert.IsType<ModuleEditorViewModel>(workbench.Editor);
            var screen = Assert.IsType<ScreenBlockViewModel>(editor.Blocks.Single());
            Assert.Equal(21, screen.Elements.Count);
            Snap("03-screen-editor");

            // Real OCR: locates the existing elements and offers the unexplained label as a candidate.
            await screen.RecognizeCommand.ExecuteAsync(null);
            Assert.True(screen.Elements.Count(e => e.Box is not null) >= 18, screen.OcrStatus);
            Assert.Contains(screen.Candidates, c => c.Label == "清除");
            Assert.True(screen.Callouts.Count >= 18);
            Snap("04-screen-ocr");

            // AI drafts descriptions the label library lacks; they stay 【待確認】 and cannot be collected into the library.
            screen.AddCandidatesCommand.Execute(null);
            var cleared = screen.Elements.First(e => e.Label == "清除");
            Assert.Equal("", cleared.Description);
            await screen.DraftDescriptionsWithAiCommand.ExecuteAsync(null);
            Assert.Equal("按此鍵可清除。【待確認】", cleared.Description);
            screen.SelectedElement = cleared;
            await screen.CollectSelectedCommand.ExecuteAsync(null);
            Assert.Contains("【待確認】", screen.OcrStatus);
            Snap("04b-screen-ai");
            workbench.DiscardEditorCommand.Execute(null);

            // Drag a library module onto the middle of a (visible) chapter row through the real view handlers.
            var chapterRow = window.GetVisualDescendantsOfType<Grid>()
                .Single(g => g.Classes.Contains("nodeRow") && g.DataContext is NodeViewModel { Title: "動作概述", IsChapter: true });
            var target = chapterRow.TranslatePoint(new Point(chapterRow.Bounds.Width / 2, chapterRow.Bounds.Height / 2), window)!.Value;
            var transfer = new DataTransfer();
            var dragged = workbench.LibraryItems.First(i => i.Module.Key == "safety.touchscreen");
            transfer.Add(DataTransferItem.Create(DataFormat.CreateInProcessFormat<LibraryItemViewModel>("ManualStudio.Module"), dragged));
            window.DragDrop(target, RawDragEventType.DragEnter, transfer, DragDropEffects.Copy, RawInputModifiers.None);
            window.DragDrop(target, RawDragEventType.DragOver, transfer, DragDropEffects.Copy, RawInputModifiers.None);
            window.DragDrop(target, RawDragEventType.Drop, transfer, DragDropEffects.Copy, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            var motion = workbench.Roots.Single(r => r.Title == "動作概述");
            Assert.Equal(["動作流程圖", "動作說明", "操作前注意事項", "觸控螢幕操作注意事項"], motion.Children.Select(c => c.Title));
            Assert.Equal("2.4", motion.Children[3].Number);

            // AI draft of the motion description from the machine's spec, previewed (accepted here) and left unsaved.
            services.Ai.AddDocument(services.Machines.List().Single().Id, "CSZR-103C 規格書.docx", "升降機構由伺服馬達驅動。");
            workbench.SelectedNode = motion.Children.Single(c => c.Title == "動作說明");
            var motionEditor = Assert.IsType<ModuleEditorViewModel>(workbench.Editor);
            Assert.True(motionEditor.CanDraftWithAi);
            await motionEditor.DraftWithAiCommand.ExecuteAsync(null);
            Assert.Equal(["AI 起草：動作說明"], dialogs.Drafts);
            Assert.Equal("提示框", motionEditor.Blocks[0].Kind);
            Assert.True(motionEditor.IsDirty);
            Snap("05a-ai-draft");
            workbench.DiscardEditorCommand.Execute(null);

            await workbench.ReviewWithAiCommand.ExecuteAsync(null);
            Assert.Contains(workbench.Issues, i => i.IsAi && i.Issue.NodeId is not null);
            Assert.Contains("AI 意见", workbench.IssueSummary);
            Snap("05b-ai-review");

            // The sample still has 【待確認】 content, so a formal release is refused (a draft would be allowed).
            await workbench.ExportFormalCommand.ExecuteAsync(null);
            var refusal = Assert.Single(dialogs.Messages);
            Assert.StartsWith("不能导出正式版", refusal);
            Assert.Contains("【待確認】", refusal);
            dialogs.Messages.Clear();
            await workbench.ShowReleasesCommand.ExecuteAsync(null);
            Assert.Contains("还没有正式发行过", Assert.Single(dialogs.Messages));
            dialogs.Messages.Clear();

            await workbench.SuggestWithAiCommand.ExecuteAsync(null);
            Assert.Equal(3, workbench.Issues.Count(i => i.IsAi));
            Assert.Contains(workbench.Issues, i => i.IsAi && i.Issue.Severity == Core.Model.IssueSeverity.Warning && i.Issue.NodeId is not null);
            Assert.Contains("建议加入 1 个模块", workbench.Status);
            workbench.ClearAiFindingsCommand.Execute(null);
            Assert.DoesNotContain(workbench.Issues, i => i.IsAi);

            workbench.SelectedNode = workbench.Roots.Single(r => r.Title == "安全與預防").Children.First();
            var safety = Assert.IsType<ModuleEditorViewModel>(workbench.Editor);
            Assert.True(safety.IsSafetyModule);
            Assert.False(safety.CanDraftWithAi);
            Snap("05-text-editor");

            // Saving a library module creates this machine's copy, which can then be compared with the library version.
            safety.Title = "基本安全知識（本機型）";
            await workbench.SaveEditorCommand.ExecuteAsync(null);
            await workbench.CompareWithLibraryCommand.ExecuteAsync(null);
            var (_, diffLines) = Assert.Single(dialogs.Diffs);
            Assert.Contains(diffLines, l => l is { Kind: Assembly.DiffKind.Removed, Text: "【標題】基本安全知識" });
            Assert.Contains(diffLines, l => l is { Kind: Assembly.DiffKind.Added, Text: "【標題】基本安全知識（本機型）" });

            window.GetVisualDescendantsOfType<TabControl>().First().SelectedIndex = 1;
            Snap("06-preview");

            main.Manuals.ReferenceImportCommand.Execute(null);
            var import = Assert.IsType<ReferenceImportViewModel>(main.CurrentPage);
            var referencePath = Path.Combine(_data, "reference.doc");
            File.Copy(Path.Combine(RepoRoot(), "samples", "CSZR-103C-sample.doc"), referencePath);
            import.FilePath = referencePath;
            var assetsBeforeImportRead = Directory.EnumerateFiles(services.Paths.AssetsDir).Count();
            var staleRead = import.ReadCommand.ExecuteAsync(null);
            import.ConvertToTaiwan = false;
            await staleRead;
            Assert.False(import.HasDocument);
            Assert.Contains("读取期间", import.Status);
            import.ConvertToTaiwan = true;
            await import.ReadCommand.ExecuteAsync(null);
            Assert.True(import.HasDocument, import.Status);
            Assert.True(import.CanCreate);
            var modelMapping = Assert.Single(import.ModelMappings);
            Assert.Equal("{型號}", modelMapping.Replacement);
            Assert.Equal(assetsBeforeImportRead, Directory.EnumerateFiles(services.Paths.AssetsDir).Count());
            import.SelectedRow = import.Rows.First(r => r.Section.Title == "手動畫面二");
            var previewAsset = Assert.IsType<ScreenBlock>(Assert.Single(import.PreviewBlocks!.OfType<ScreenBlock>())).Asset;
            Assert.True(Converters.IsPreviewImage(previewAsset));
            Assert.IsType<Bitmap>(Converters.AssetBitmap.Convert(previewAsset, typeof(Bitmap), null, CultureInfo.InvariantCulture));

            var modelRow = import.Rows.First(r => r.Section.Title.Contains("{型號}", StringComparison.Ordinal)
                || r.Section.Blocks.SelectMany(b => b.Texts()).Any(t => t.Contains("{型號}", StringComparison.Ordinal)));
            import.SelectedRow = modelRow;
            modelMapping.Replacement = "";
            Assert.Contains("待映射原型号", modelRow.Title + string.Join("", import.PreviewBlocks!.SelectMany(b => b.Texts())));
            modelMapping.Replacement = "{型號}";
            Assert.DoesNotContain("{型號}", modelRow.Title + string.Join("", import.PreviewBlocks!.SelectMany(b => b.Texts())));
            Assert.Contains(import.Findings, finding => finding.Contains("保留原文待核对", StringComparison.Ordinal));
            import.SelectedRow = import.Rows.First(r => r.Section.Title == "手動畫面二");
            Snap("07-reference-import");

            import.ConvertToTaiwan = false;
            Assert.False(import.CanCreate);
            import.ConvertToTaiwan = true;
            Assert.False(import.CanCreate); // changing it back does not revive a preview built under an earlier configuration
            await import.ReadCommand.ExecuteAsync(null);
            Assert.True(import.CanCreate, import.Status);
            var manualsBeforeChangedSource = services.Manuals.List().Count;
            await using (var changed = new FileStream(referencePath, FileMode.Append, FileAccess.Write, FileShare.Read))
                changed.WriteByte(0);
            await import.CreateCommand.ExecuteAsync(null);
            Assert.Contains("源文件内容已改变", import.Status);
            Assert.Equal(manualsBeforeChangedSource, services.Manuals.List().Count);
            import.FilePath = Path.Combine(_data, "missing.docx");
            await import.ReadCommand.ExecuteAsync(null);
            Assert.False(import.HasDocument);
            Assert.Empty(import.Rows);
            Assert.Equal(assetsBeforeImportRead, Directory.EnumerateFiles(services.Paths.AssetsDir).Count());

            // Thai drafts for the translation page (no Google in tests), one sentence reviewed.
            var manual = services.Manuals.Load(services.Manuals.List().Single().Id)!;
            await services.Translation.TranslateMissingAsync(manual, ["th"], Translation.TranslationRoute.Direct, new FakeProvider(), "tester");
            services.Translation.SetStatus(["安全與預防"], "th", Core.Model.TranslationStatus.Reviewed, "tester");

            foreach (var (index, name) in new[] { (1, "08-machines"), (2, "09-library"), (3, "10-terms"), (4, "11-translation"), (5, "12-hmi"), (6, "13-settings"), (7, "14-ocr-accuracy") })
            {
                main.PageIndex = index;
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                if (main.CurrentPage is LibraryViewModel library)
                    library.SelectedItem = library.Items.First(i => i.Module.Key == "fault.signal-light");
                if (main.CurrentPage is TermsViewModel terms)
                    terms.SelectedTerm = terms.Terms.First(t => t.Source == "原點復歸");
                if (main.CurrentPage is TranslationViewModel translation)
                {
                    Assert.True(translation.Rows.Count > 200);
                    Assert.Contains("ภาษาไทย：已审核 1", translation.Summary);
                    dialogs.NextChoice = "th";
                    await translation.CheckWithAiCommand.ExecuteAsync(null);
                    Assert.Contains("句有疑问", translation.Status);
                    translation.Filter = translation.Filters.Single(f => (string)f.Value == "ai");
                    Assert.NotEmpty(translation.Rows);
                    Assert.All(translation.Rows, r => Assert.True(r.Th.HasAiNote));
                    // Whole-manual mode is the default view: one synchronisation check instead of per-sentence review.
                    Assert.False(translation.ShowSentenceDetails);
                    translation.CheckWholeCommand.Execute(null);
                    Assert.NotEmpty(translation.WholeReport);
                    Assert.Contains("整册同步检查", translation.WholeCheckSummary);
                }
                Snap(name);
                if (main.CurrentPage is HmiCaptureViewModel screens)
                {
                    // Screenshots from a folder (as saved by the HMI) are read with real OCR and paired with the manual's screens.
                    var folder = Directory.CreateTempSubdirectory("ms-ui-hmi-").FullName;
                    foreach (var asset in new[] { "cszr103c-auto.jpg", "cszr103c-manual-1.jpg" })
                        File.Copy(services.Assets.GetPath(asset), Path.Combine(folder, asset));
                    await screens.ImportFolderAsync(folder);
                    Directory.Delete(folder, recursive: true);
                    Assert.True(screens.Rows.Count == 2, $"rows={screens.Rows.Count}; status={screens.Status}");
                    Assert.Equal(["自動畫面", "手動畫面一（輸送機構）"], screens.Rows.Select(r => r.Existing?.Title));
                    screens.SelectedRow = screens.Rows[0];
                    Snap(name + "-import");
                    await screens.ApplyAsync([screens.Rows[0]]);
                    Assert.True(screens.Rows[0].Applied, screens.Status);
                    Assert.Contains("已写入手册", screens.Status);
                }
                if (main.CurrentPage is MachinesViewModel machines)
                {
                    Assert.Single(machines.Documents);
                    window.GetVisualDescendantsOfType<ScrollViewer>().First(v => v.DataContext == machines && v.Content is StackPanel).ScrollToEnd();
                    Snap(name + "-documents");
                }
            }
            // The walk ends on OCR calibration; go back to settings for the narrow-window check.
            main.PageIndex = 6;
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<SettingsViewModel>(main.CurrentPage);
            Assert.Empty(dialogs.Messages);

            // M4: the layout must survive the minimum supported window size.
            window.Width = 980;
            window.Height = 620;
            Dispatcher.UIThread.RunJobs();
            Snap("16-narrow-settings");

            window.Close();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Searching_and_cancelling_never_discard_unsaved_library_edits()
    {
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _data);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(async () =>
        {
            var services = AppServices.Create(_ => new FakeChatClient("{}"));
            var window = new MainWindow();
            var dialogs = new AutoDialogs(new DialogService(window));
            services.Dialogs = dialogs;
            var library = new LibraryViewModel(services);
            library.Activate();

            var first = library.Items.First(i => i.Module.Key == "safety.basic");
            library.SelectedItem = first;
            var editor = Assert.IsType<ModuleEditorViewModel>(library.Editor);
            editor.Title = "未保存的標題";

            // Typing in the search box rebuilds the list but must not reload the editor.
            library.Search = "安全";
            Dispatcher.UIThread.RunJobs();
            Assert.Same(editor, library.Editor);
            Assert.Equal("未保存的標題", library.Editor!.Title);

            // Picking another module and answering 取消 keeps the editor and the selection where they were.
            library.Search = "";
            Dispatcher.UIThread.RunJobs();
            dialogs.NextSave = SaveDecision.Cancel;
            var other = library.Items.First(i => i.Module.Key != first.Module.Key);
            library.SelectedItem = other;
            Dispatcher.UIThread.RunJobs();
            Assert.Same(editor, library.Editor);
            Assert.Equal("未保存的標題", library.Editor!.Title);
            Assert.Equal(first.Module.Id, library.SelectedItem!.Module.Id);
            await Task.CompletedTask;
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Pending_edits_cover_translation_switches_label_tools_and_hmi_settings()
    {
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _data);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(async () =>
        {
            var services = AppServices.Create(_ => new FakeChatClient("{}"));
            var window = new MainWindow();
            var dialogs = new AutoDialogs(new DialogService(window));
            services.Dialogs = dialogs;

            var machine = services.Machines.List().Single();
            var template = services.Manuals.Templates().Single();
            services.Manuals.Create(machine.Id, template.Id, "第一本", "No-1");
            services.Manuals.Create(machine.Id, template.Id, "第二本", "No-2");
            services.Manuals.Create(machine.Id, template.Id, "第三本", "No-3");

            var translation = new TranslationViewModel(services);
            translation.Activate();
            var original = translation.SelectedManual!;
            var originalRow = translation.Rows.First();
            originalRow.En.Text = "unsaved";
            var prompts = new[]
            {
                new TaskCompletionSource<SaveDecision>(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource<SaveDecision>(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            var prompt = 0;
            dialogs.AskSaveHandler = (_, _) => prompts[prompt++].Task;

            translation.SelectedManual = translation.Manuals.First(m => m.Id != original.Id);
            await Task.Yield();
            var latestTarget = translation.Manuals.Last(m => m.Id != original.Id);
            translation.SelectedManual = latestTarget;
            await Task.Yield();
            Assert.Equal(2, prompt);

            prompts[0].SetResult(SaveDecision.Cancel);
            await Task.Yield();
            Assert.Equal(latestTarget.Id, translation.SelectedManual!.Id);
            prompts[1].SetResult(SaveDecision.Cancel);
            await Task.Yield();
            Assert.Equal(original.Id, translation.SelectedManual!.Id);
            Assert.Same(originalRow, translation.Rows.First());
            Assert.True(translation.HasUnsavedChanges);

            dialogs.AskSaveHandler = null;
            var labels = new LabelsViewModel(services);
            labels.Activate();
            var patternCount = labels.Patterns.Count;
            labels.AddPatternCommand.Execute(null);
            labels.OcrIgnoreText += Environment.NewLine + "测试忽略文字";
            Assert.True(labels.HasUnsavedChanges);
            Assert.True(await labels.TrySavePendingAsync());
            Assert.False(labels.HasUnsavedChanges);

            var labelsReloaded = new LabelsViewModel(services);
            labelsReloaded.Activate();
            Assert.Equal(patternCount + 1, labelsReloaded.Patterns.Count);
            Assert.Contains("测试忽略文字", labelsReloaded.OcrIgnoreText);

            var hmi = new HmiCaptureViewModel(services);
            hmi.Activate();
            hmi.AreaText = "1,2,300,200";
            hmi.DelayText = "50";
            hmi.MaxScreensText = "500";
            Assert.True(hmi.HasUnsavedChanges);
            Assert.True(await hmi.TrySavePendingAsync());
            Assert.False(hmi.HasUnsavedChanges);
            var settings = services.Hmi.Settings();
            Assert.Equal(new PixelBox(1, 2, 300, 200), settings.Area!.Value);
            Assert.Equal(100, settings.DelayMilliseconds);
            Assert.Equal(200, settings.MaxScreens);

            window.Close();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Sidebar_has_eight_product_pages_and_routes_ocr_without_removed_modules()
    {
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _data);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(async () =>
        {
            var services = AppServices.Create(_ => new FakeChatClient("{}"));
            Converters.Assets = services.Assets;
            var window = new MainWindow();
            var dialogs = new AutoDialogs(new DialogService(window));
            services.Dialogs = dialogs;
            var main = new MainViewModel(services);
            window.DataContext = main;
            window.Show();

            string[] expectedPages = ["手册", "机型", "模块库", "术语库", "翻译", "人机画面", "设置", "OCR 校准"];
            Assert.Equal(expectedPages, main.Pages);
            Assert.DoesNotContain("制册任务", main.Pages);
            Assert.DoesNotContain("统一审核", main.Pages);
            Assert.DoesNotContain("知识源", main.Pages);
            Assert.DoesNotContain("待确认", main.Pages);
            foreach (var retired in new[] { "AutomationTask", "ReviewWorkspace", "KnowledgeSource", "ReviewQueue" })
            {
                Assert.Null(typeof(MainViewModel).Assembly.GetType($"ManualStudio.Desktop.ViewModels.{retired}ViewModel"));
                Assert.Null(typeof(MainViewModel).Assembly.GetType($"ManualStudio.Desktop.Views.{retired}View"));
            }

            Type[] expectedViewModels =
            [
                typeof(ManualListViewModel), typeof(MachinesViewModel), typeof(LibraryViewModel), typeof(TermsViewModel),
                typeof(TranslationViewModel), typeof(HmiCaptureViewModel), typeof(SettingsViewModel), typeof(OcrAccuracyViewModel),
            ];
            for (var index = 0; index < expectedViewModels.Length; index++)
            {
                main.PageIndex = index;
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                Assert.IsType(expectedViewModels[index], main.CurrentPage);
            }
            Assert.Equal(7, main.PageIndex);
            Assert.IsType<OcrAccuracyViewModel>(main.CurrentPage);
            Assert.Single(window.GetVisualDescendantsOfType<OcrAccuracyView>());

            var snapshots = Path.Combine(RepoRoot(), "out", "ui-snapshots");
            Directory.CreateDirectory(snapshots);
            window.CaptureRenderedFrame()!.Save(Path.Combine(snapshots, "导航移除模块.png"), new PngBitmapEncoderOptions());

            // Sidebar navigation still honours the shared unsaved-work contract after the index removal.
            main.PageIndex = 2;
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            var library = Assert.IsType<LibraryViewModel>(main.CurrentPage);
            library.SelectedItem = library.Items.First(i => i.Module.Key == "safety.basic");
            var editor = Assert.IsType<ModuleEditorViewModel>(library.Editor);
            editor.Title = "未保存的导航测试标题";
            dialogs.NextSave = SaveDecision.Cancel;
            main.PageIndex = 7;
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, main.PageIndex);
            Assert.Same(library, main.CurrentPage);
            Assert.Same(editor, library.Editor);
            Assert.Equal("未保存的导航测试标题", editor.Title);

            dialogs.NextSave = SaveDecision.Discard;
            main.PageIndex = 7;
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(7, main.PageIndex);
            Assert.IsType<OcrAccuracyViewModel>(main.CurrentPage);
            Assert.Single(window.GetVisualDescendantsOfType<OcrAccuracyView>());
            window.Close();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Multi_language_export_restores_existing_files_when_publish_fails()
    {
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _data);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(async () =>
        {
            var services = AppServices.Create(_ => new FakeChatClient("{}"));
            var window = new MainWindow();
            var dialogs = new AutoDialogs(new DialogService(window));
            services.Dialogs = dialogs;
            var main = new MainViewModel(services);
            var machine = services.Machines.List().Single();
            var template = services.Manuals.Templates().Single();
            var manual = services.Manuals.Create(machine.Id, template.Id, "{型號} 測試", "No-1").Manual;
            var workbench = new WorkbenchViewModel(services, main, manual.Id);
            var folder = Directory.CreateDirectory(Path.Combine(_data, "export-test")).FullName;
            dialogs.NextChoice = "all";
            dialogs.NextFolder = folder;

            string FileName(string language)
            {
                var rendered = services.Manuals.Render(manual, language).Manual;
                var name = $"{rendered.Title} v{manual.Version}"
                    + (language == ManualLanguages.Source ? "" : $"（{ManualLanguages.NameOf(language)}）")
                    + "（草稿）.docx";
                foreach (var c in Path.GetInvalidFileNameChars())
                    name = name.Replace(c, '_');
                return Path.Combine(folder, name);
            }

            var first = FileName(ManualLanguages.All[0]);
            var second = FileName(ManualLanguages.All[1]);
            await File.WriteAllTextAsync(first, "old file");
            Directory.CreateDirectory(second);

            await workbench.ExportDraftCommand.ExecuteAsync(null);

            Assert.Equal("old file", await File.ReadAllTextAsync(first));
            Assert.True(Directory.Exists(second));
            Assert.Contains("没有发布新文件", workbench.Status);
            Assert.Contains(dialogs.Messages, m => m.StartsWith("导出未完成", StringComparison.Ordinal));
            Assert.Empty(Directory.EnumerateDirectories(folder, ".manualstudio-export-*"));

            window.Close();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Reference_import_previews_images_in_memory_then_persists_used_images_on_create()
    {
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _data);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(async () =>
        {
            var services = AppServices.Create(_ => new FakeChatClient("{}"));
            Converters.Assets = services.Assets;
            var window = new MainWindow();
            var dialogs = new AutoDialogs(new DialogService(window));
            services.Dialogs = dialogs;
            var main = new MainViewModel(services);
            var import = new ReferenceImportViewModel(services, main);
            import.Activate();
            import.FilePath = Path.Combine(RepoRoot(), "samples", "CSZR-103C-sample.doc");
            var assetsBefore = Directory.EnumerateFiles(services.Paths.AssetsDir).Count();

            await import.ReadCommand.ExecuteAsync(null);

            Assert.True(import.HasDocument, import.Status);
            Assert.Equal(assetsBefore, Directory.EnumerateFiles(services.Paths.AssetsDir).Count());
            foreach (var row in import.Rows)
                if (row.Actions.FirstOrDefault(a => ((ImportChoice)a.Value).Action == ImportAction.ImportAsMachine) is { } choice)
                    row.SelectedAction = choice;
            var sourceAssets = import.Rows.SelectMany(r => r.Section.Blocks).SelectMany(block => block switch
                {
                    ImageBlock image when image.Asset.Length > 0 => new[] { image.Asset },
                    ScreenBlock { Asset: { } asset } => new[] { asset },
                    _ => [],
                }).Distinct(StringComparer.Ordinal).ToList();
            Assert.NotEmpty(sourceAssets);
            var rowWithImage = import.Rows.First(r => r.Section.Blocks.Any(b => b is ImageBlock or ScreenBlock { Asset: not null }));
            import.SelectedRow = rowWithImage;
            var previewKey = import.PreviewBlocks!.SelectMany(block => block switch
                {
                    ImageBlock image when image.Asset.Length > 0 => new[] { image.Asset },
                    ScreenBlock { Asset: { } asset } => new[] { asset },
                    _ => [],
                }).First();
            Assert.True(Converters.IsPreviewImage(previewKey));
            Assert.IsType<Bitmap>(Converters.AssetBitmap.Convert(previewKey, typeof(Bitmap), null, CultureInfo.InvariantCulture));

            await import.CreateCommand.ExecuteAsync(null);

            var created = Assert.Single(services.Manuals.List());
            var manual = services.Manuals.Load(created.Id)!;
            var persistedAssets = services.Manuals.Render(manual).Manual.AllSections().SelectMany(s => s.Blocks).SelectMany(block => block switch
                {
                    ImageBlock image when image.Asset.Length > 0 => new[] { image.Asset },
                    ScreenBlock { Asset: { } asset } => new[] { asset },
                    _ => [],
                }).Distinct(StringComparer.Ordinal).ToList();
            Assert.Equal(sourceAssets.Count, persistedAssets.Count);
            Assert.All(persistedAssets, asset => Assert.True(services.Assets.Exists(asset), asset));
            Assert.True(Directory.EnumerateFiles(services.Paths.AssetsDir).Count() > assetsBefore);
            Assert.Null(Converters.AssetBitmap.Convert(previewKey, typeof(Bitmap), null, CultureInfo.InvariantCulture));
            Assert.IsType<WorkbenchViewModel>(main.CurrentPage);

            window.Close();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Reference_import_maps_three_models_to_distinct_targets_in_preview_and_created_manual()
    {
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _data);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(async () =>
        {
            var services = AppServices.Create(_ => new FakeChatClient("{}"));
            Converters.Assets = services.Assets;
            var window = new MainWindow();
            var dialogs = new AutoDialogs(new DialogService(window));
            services.Dialogs = dialogs;
            var main = new MainViewModel(services);
            window.DataContext = main;
            window.Show();
            main.OpenReferenceImport();
            var import = Assert.IsType<ReferenceImportViewModel>(main.CurrentPage);
            import.FilePath = CreateMultiModelReference(Path.Combine(_data, "three-models.docx"));

            await import.ReadCommand.ExecuteAsync(null);

            Assert.Equal(3, import.ModelMappings.Count);
            Assert.All(import.ModelMappings, mapping => Assert.Equal("", mapping.Replacement));
            var targets = new[] { "TARGET-101A", "TARGET-202B", "TARGET-303C" };
            for (var i = 0; i < targets.Length; i++)
                import.ModelMappings[i].Replacement = targets[i];
            foreach (var row in import.Rows)
                if (row.Actions.FirstOrDefault(a => ((ImportChoice)a.Value).Action == ImportAction.ImportAsMachine) is { } choice)
                    row.SelectedAction = choice;
            import.SelectedRow = import.Rows.First(r => r.Section.HasContent);
            var previewText = import.SelectedRow.Title + "\n" + string.Join("\n", import.PreviewBlocks!.SelectMany(b => b.Texts()));
            Assert.All(targets, target => Assert.Contains(target, previewText));
            Assert.DoesNotContain("{參照型號", previewText);

            var snapshots = Path.Combine(RepoRoot(), "out", "ui-snapshots");
            Directory.CreateDirectory(snapshots);
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()!.Save(Path.Combine(snapshots, "07b-multi-model-import.png"), new PngBitmapEncoderOptions());

            await import.CreateCommand.ExecuteAsync(null);

            var created = Assert.Single(services.Manuals.List());
            var rendered = services.Manuals.Render(services.Manuals.Load(created.Id)!).Manual;
            var actual = string.Join("\n", rendered.AllSections().SelectMany(section =>
                new[] { section.Title }.Concat(section.Blocks.SelectMany(block => block.Texts()))));
            Assert.All(targets, target => Assert.Contains(target, actual));
            Assert.DoesNotContain("CSLF-200HC", actual);
            Assert.DoesNotContain("CSUF-200HC", actual);
            Assert.DoesNotContain("CSZR-300C", actual);
            Assert.DoesNotContain("{參照型號", actual);
            Assert.IsType<WorkbenchViewModel>(main.CurrentPage);

            window.Close();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public void Export_publisher_restores_every_old_file_when_callback_fails()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_data, "callback-rollback")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(folder, ".stage")).FullName;
        var first = Path.Combine(folder, "first.docx");
        var second = Path.Combine(folder, "second.docx");
        var stagedFirst = Path.Combine(staging, "first.docx");
        var stagedSecond = Path.Combine(staging, "second.docx");
        File.WriteAllText(first, "old first");
        File.WriteAllText(second, "old second");
        File.WriteAllText(stagedFirst, "new first");
        File.WriteAllText(stagedSecond, "new second");
        var exports = new[]
        {
            new WorkbenchViewModel.PendingExport("zh-TW", stagedFirst, first),
            new WorkbenchViewModel.PendingExport("en", stagedSecond, second),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            WorkbenchViewModel.PublishExports(exports, staging, () => throw new InvalidOperationException("snapshot failed")));

        Assert.Equal("snapshot failed", error.Message);
        Assert.Equal("old first", File.ReadAllText(first));
        Assert.Equal("old second", File.ReadAllText(second));
        Assert.All(exports, e => Assert.False(e.Published));
        Assert.All(exports, e => Assert.Null(e.BackupPath));
    }

    [Fact]
    public void Export_publisher_keeps_recovery_directory_when_a_locked_new_file_cannot_be_rolled_back()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var folder = Directory.CreateDirectory(Path.Combine(_data, "locked-rollback")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(folder, ".stage")).FullName;
        var final = Path.Combine(folder, "manual.docx");
        var staged = Path.Combine(staging, "manual.docx");
        File.WriteAllText(final, "old manual");
        File.WriteAllText(staged, "new manual");
        var export = new WorkbenchViewModel.PendingExport("zh-TW", staged, final);
        FileStream? locked = null;
        try
        {
            var error = Assert.Throws<WorkbenchViewModel.ExportRecoveryException>(() =>
                WorkbenchViewModel.PublishExports([export], staging, () =>
                {
                    locked = new FileStream(final, FileMode.Open, FileAccess.Read, FileShare.Read);
                    throw new InvalidOperationException("snapshot failed");
                }));

            Assert.Equal(staging, error.RecoveryDirectory);
            Assert.Equal(new[] { final }, error.PossiblyPublishedFiles);
            var backup = Assert.Single(error.BackupFiles);
            Assert.True(File.Exists(backup));
            Assert.Equal("old manual", File.ReadAllText(backup));
            Assert.Equal("new manual", File.ReadAllText(final));
            Assert.NotEmpty(error.RollbackErrors);
        }
        finally
        {
            locked?.Dispose();
            if (File.Exists(final))
                File.Delete(final);
            if (export.BackupPath is { } backup && File.Exists(backup))
                File.Move(backup, final);
        }
    }
}

internal static class VisualExtensions
{
    public static IEnumerable<T> GetVisualDescendantsOfType<T>(this Visual root) where T : Visual =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<T>();
}
