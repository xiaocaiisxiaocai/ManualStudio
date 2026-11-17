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
    public string? NextFile { get; set; }
    public IReadOnlyList<string>? NextFiles { get; set; }
    public string? NextWordPath { get; set; }
    /// <summary>Text the next form returns (used once); otherwise the initial text or "test".</summary>
    public string? NextText { get; set; }
    public bool CancelNextForm { get; set; }
    public Func<string, string, Task<SaveDecision>>? AskSaveHandler { get; set; }

    public Task<string?> PickImageAsync() => inner.PickImageAsync();
    public Task<string?> PickWordTemplateAsync() => inner.PickWordTemplateAsync();
    public Task<string?> PickFileAsync(string title, string kind, IReadOnlyList<string> patterns) => NextFile is null ? inner.PickFileAsync(title, kind, patterns) : Task.FromResult<string?>(NextFile);
    public Task<IReadOnlyList<string>> PickFilesAsync(string title, string kind, IReadOnlyList<string> patterns) => NextFiles is null ? inner.PickFilesAsync(title, kind, patterns) : Task.FromResult(NextFiles);
    public Task<string?> SaveWordAsync(string suggestedName, string? startFolder) => NextWordPath is null ? inner.SaveWordAsync(suggestedName, startFolder) : Task.FromResult<string?>(NextWordPath);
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
        if (CancelNextForm) { CancelNextForm = false; return Task.FromResult<FormResult?>(null); }
        var choice = choices?.FirstOrDefault(c => Equals(c.Value, NextChoice)) ?? choices?.FirstOrDefault();
        var text = NextText ?? (initialText.Length > 0 ? initialText : "test");
        NextText = null;
        return Task.FromResult<FormResult?>(new FormResult(text, choice?.Value));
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
                .TakeWhile(l => l.StartsWith("- ", StringComparison.Ordinal)).Select(line =>
                {
                    const string idPrefix = " [elementId=";
                    var idStart = line.LastIndexOf(idPrefix, StringComparison.Ordinal);
                    Assert.True(idStart >= 2 && line.EndsWith(']'), "AI 元件提示应包含实例 elementId。");
                    var elementId = Guid.Parse(line[(idStart + idPrefix.Length)..^1]);
                    var label = line[2..idStart].Split('（')[0];
                    return new { elementId, label, kind = "Button", description = $"按此鍵可{label}。" };
                });
            return JsonSerializer.Serialize(new { labels });
        }
        if (prompt.Contains("## 待校對的手冊內容"))
        {
            var excerpt = Regex.Match(prompt, @"### ([^\r\n]+)\r?\n([^\r\n]+)");
            var heading = excerpt.Groups[1].Value;
            return JsonSerializer.Serialize(new { findings = new[] { new { section = heading, quote = excerpt.Groups[2].Value, problem = "測試意見：與規格書不符", suggestion = "", severity = "warning" } } });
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
            main.Manuals.UseCustomTemplate = true; // The seed sample uses the classic template; the form itself always creates six chapters.
            await main.Manuals.CreateCommand.ExecuteAsync(null);
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            Assert.Equal(7, workbench.Roots.Count);
            Assert.Contains("警告", workbench.IssueSummary);
            Snap("02-workbench");
            Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            Snap("02-workbench-dark");
            Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;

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

            // In the document: an AI draft is confirmed with one click, a row the AI flagged as not a button is deleted
            // with one click (confirming the whole screen never confirms such a row).
            var autoSection = workbench.ManualPreview.First(s => s.Section.Blocks.OfType<ScreenBlock>().Any() && s.Section.Title == "自動畫面");
            await autoSection.AdjustCommand.ExecuteAsync(null);
            var inline = Assert.IsType<ModuleEditorViewModel>(autoSection.Editor).Blocks.OfType<ScreenBlockViewModel>().Single();
            var drafted = inline.Elements[1];
            var frame = inline.Elements[0];
            Assert.False(drafted.IsPendingDraft || frame.IsPendingDraft);
            var before = inline.PendingDraftCount;
            drafted.Description = "按此鍵可使設備待機。" + ManualStudio.Core.Text.InlineText.PendingMarker;
            drafted.NeedsReview = true;
            frame.Description = ManualStudio.Core.Text.InlineText.NotElementDraft + "分組框標題。核對後可刪除此列。";
            Assert.Equal((before + 1, 1), (inline.PendingDraftCount, inline.NotElementCount));
            Snap("04c-screen-confirm");
            drafted.ConfirmCommand.Execute(null);
            Assert.Equal("按此鍵可使設備待機。", drafted.Description);
            Assert.False(drafted.NeedsReview);
            inline.ConfirmAllDraftsCommand.Execute(null);
            Assert.False(inline.HasPendingDrafts);
            Assert.True(inline.HasNotElements);
            var rows = inline.Elements.Count;
            inline.RemoveNotElementsCommand.Execute(null);
            Assert.Equal(rows - 1, inline.Elements.Count);
            Assert.DoesNotContain(frame, inline.Elements);
            autoSection.CancelCommand.Execute(null);

            // Check results sit under the heading of their section; 下一处 walks through them in document order.
            Assert.Equal(workbench.Issues.Count, workbench.ManualProblems.Count + workbench.ManualPreview.Sum(s => s.Problems.Count));
            Assert.Contains(workbench.ManualPreview, s => s.HasProblems && s.Problems.Any(p => p.CanFill));
            workbench.NextProblemCommand.Execute(null);
            Assert.StartsWith($"第 1/{workbench.ProblemCount} 处", workbench.Status);
            workbench.NextProblemCommand.Execute(null);
            Assert.StartsWith($"第 2/{workbench.ProblemCount} 处", workbench.Status);

            // 缺资料 is filled where it is shown: the value goes into the machine data and the item disappears.
            var missingData = workbench.Issues.First(i => i.Issue.Code == "variable.missing" && i.CanFill);
            var missingName = missingData.Issue.Missing[0];
            workbench.SelectedIssue = missingData;
            Dispatcher.UIThread.RunJobs();
            Snap("04d-missing-data");
            await workbench.FillIssueCommand.ExecuteAsync(missingData);
            Assert.Equal("test", services.Machines.Get(services.Machines.List().Single().Id)!.Variables[missingName]);
            Assert.DoesNotContain(workbench.Issues, i => i.Issue.Missing.Contains(missingName));
            Dispatcher.UIThread.RunJobs();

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
            // The draft opens with its 【待確認】 notice, now part of the text box.
            Assert.StartsWith("> ", Assert.IsType<TextRunBlockViewModel>(motionEditor.Blocks[0]).Markdown);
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
            Assert.StartsWith("还不能生成 Word", refusal);
            Assert.True(workbench.IsIssuesExpanded); // the list that names every blocking item is opened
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

            // Shared content is edited right here and saved into the library, where every manual picks it up.
            safety.Title = "基本安全知識（修改後）";
            await workbench.SaveEditorCommand.ExecuteAsync(null);
            Assert.Contains(services.Library.List(new ManualStudio.Data.Services.ModuleQuery()), m => m.Title == "基本安全知識（修改後）");

            Assert.Empty(window.GetVisualDescendantsOfType<TabControl>());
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
            Assert.Equal(import.TargetMachine!.Code, modelMapping.Replacement);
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
            modelMapping.Replacement = import.TargetMachine!.Code;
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

            foreach (var (index, name) in new[] { (0, "08-machines"), (2, "09-library"), (3, "10-labels"), (4, "13-settings"), (5, "14-ocr-accuracy") })
            {
                main.PageIndex = 1;
                if (index == 5) main.OpenOcrTool();
                else main.Maintenance.SelectedIndex = index;
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                if (index == 2 && main.Library is { } library)
                {
                    library.ChapterFilter = library.ChapterFilters.First(c => (ManualStudio.Data.Services.ManualChapter)c.Value == ManualStudio.Data.Services.ManualChapter.Fault);
                    library.SelectedItem = library.Items.First(i => i.Module.Key == "fault.signal-light");
                }
                Snap(name);
                if (index is 0 or 4)
                {
                    // Danger, status and save-bar colours come from theme resources; check them on the dark theme too.
                    Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
                    Dispatcher.UIThread.RunJobs();
                    Snap(name + "-dark");
                    Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
                    Dispatcher.UIThread.RunJobs();
                }
                if (main.CurrentPage is MachinesViewModel machines)
                {
                    Assert.Single(machines.Documents);
                    window.GetVisualDescendantsOfType<ScrollViewer>().First(v => v.DataContext == machines && v.Content is StackPanel).ScrollToEnd();
                    Snap(name + "-documents");
                }
            }
            // The walk ends on OCR calibration; go back to settings for the narrow-window check.
            main.PageIndex = 1;
            main.Maintenance.SelectedIndex = 4;
            await main.ReopenCurrentPageAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<MaintenanceViewModel>(main.CurrentPage);
            Assert.Equal(4, main.Maintenance.SelectedIndex);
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
    public async Task Pending_edits_cover_label_tools_and_hmi_settings()
    {
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _data);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(async () =>
        {
            var services = AppServices.Create(_ => new FakeChatClient("{}"));
            var window = new MainWindow();
            var dialogs = new AutoDialogs(new DialogService(window));
            services.Dialogs = dialogs;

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
    public async Task Single_workbench_creates_six_chapters_imports_Excel_checks_and_exports_Chinese()
    {
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, _data);
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(async () =>
        {
            var services = AppServices.Create(_ => new FakeChatClient("""{"findings":[]}"""));
            Converters.Assets = services.Assets;
            var window = new MainWindow();
            var dialogs = new AutoDialogs(new DialogService(window)) { NextConfirm = false };
            services.Dialogs = dialogs;
            var main = new MainViewModel(services);
            window.DataContext = main;
            window.Show();
            Assert.Equal(new[] { "制册", "手册列表", "章节库", "机型资料", "标准释义", "系统设置" }, main.Pages);
            main.PageIndex = 1;
            await Task.Yield();
            Assert.IsType<MaintenanceViewModel>(main.CurrentPage);
            main.PageIndex = 0;
            await main.Manuals.CreateCommand.ExecuteAsync(null);
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            Assert.Equal(6, workbench.Roots.Count);
            var excel = Path.Combine(_data, "mechanical.xlsx");
            using (var book = new ClosedXML.Excel.XLWorkbook())
            {
                var sheet = book.AddWorksheet("机构件");
                sheet.Cell(1,1).Value = "料号"; sheet.Cell(1,2).Value = "说明";
                sheet.Cell(2,1).Value = "00001"; sheet.Cell(2,2).Value = "机构测试项";
                book.SaveAs(excel);
            }
            dialogs.NextFile = excel;
            await workbench.UploadPartsCommand.ExecuteAsync(null);
            Assert.Contains("共1行", workbench.Status);
            await workbench.CheckCommand.ExecuteAsync(null);
            var docx = Path.Combine(_data, "中文样册.docx");
            dialogs.NextWordPath = docx;
            await workbench.ExportDraftCommand.ExecuteAsync(null);
            Assert.True(File.Exists(docx), workbench.Status);
            using (var document = WordprocessingDocument.Open(docx, false))
                Assert.Contains("00001", document.MainDocumentPart!.Document.InnerText);
            services.Ai.SaveOptions(new AI.AiOptions { Endpoint = "https://example.invalid/v1", Model = "fake" });
            await workbench.ReviewWithAiCommand.ExecuteAsync(null);
            Assert.Contains("AI", workbench.Status);
            Dispatcher.UIThread.RunJobs();
            var screenshots = Path.Combine(RepoRoot(), "out", "six-chapter-acceptance");
            Directory.CreateDirectory(screenshots);
            window.CaptureRenderedFrame()!.Save(Path.Combine(screenshots,"workbench.png"), new PngBitmapEncoderOptions());
            main.PageIndex = 1;
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()!.Save(Path.Combine(screenshots,"maintenance.png"), new PngBitmapEncoderOptions());
            window.Close();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Chinese_export_keeps_existing_files_when_destination_is_a_directory()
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

            var rendered = services.Manuals.Render(manual).Manual;
            var name = $"{rendered.Title} v{manual.Version}（草稿）.docx";
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            var first = Path.Combine(folder, name);
            Directory.CreateDirectory(first);
            await File.WriteAllTextAsync(Path.Combine(first, "keep.txt"), "old file");
            dialogs.NextWordPath = first;

            await workbench.ExportDraftCommand.ExecuteAsync(null);

            Assert.Equal("old file", await File.ReadAllTextAsync(Path.Combine(first, "keep.txt")));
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
