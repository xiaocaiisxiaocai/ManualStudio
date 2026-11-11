using Avalonia.Headless;
using Avalonia.Threading;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

/// <summary>
/// A new six-chapter manual has empty chapters 2–4. Adjusting such a chapter used to open only its title, so there was no
/// place to type the chapter's text. Both the document's 写正文 and the chapter editor now add a section and open it.
/// </summary>
[Collection(nameof(GlobalLogCollection))]
public sealed class EmptyChapterWritingTests
{
    [Fact]
    public async Task Body_text_can_be_written_into_an_empty_chapter_and_is_saved()
    {
        var root = Directory.CreateTempSubdirectory("empty-chapter-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, root);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => new FakeChatClient("{}"));
                Converters.Assets = services.Assets;
                var window = new MainWindow { Width = 1440, Height = 900 };
                var dialogs = new AutoDialogs(new DialogService(window));
                services.Dialogs = dialogs;
                var machine = services.Machines.List().Single();
                var manual = services.SixChapterManuals.Create(machine.Id, "空章测试", "EMPTY-1").Manual;
                var main = new MainViewModel(services);
                window.DataContext = main;
                window.Show();
                main.OpenWorkbench(manual.Id);
                Dispatcher.UIThread.RunJobs();
                var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);

                // 1) From the document: the empty chapter offers 写正文 instead of a dead 「暂无内容」.
                var action = workbench.ManualPreview.Single(p => p.Section.Title == "動作概述");
                Assert.True(action.IsEmptyChapter);
                dialogs.NextText = "";
                await action.WriteCommand.ExecuteAsync(null);
                var section = Assert.IsType<ModuleEditorViewModel>(workbench.Editor);
                var adjusting = Assert.Single(workbench.ManualPreview, p => p.IsAdjusting);
                Assert.Same(section, adjusting.Editor);
                var paragraph = Assert.IsType<ParagraphBlockViewModel>(Assert.Single(section.Blocks));
                paragraph.Text = "本機由上料、輸送與下料三段組成。";
                await adjusting.SaveCommand.ExecuteAsync(null);

                var saved = services.Manuals.Load(manual.Id)!;
                var chapter = saved.Roots.Single(r => r.Title == "動作概述");
                var child = Assert.Single(saved.Nodes, n => n.ParentId == chapter.Id);
                Assert.Contains("本機由上料、輸送與下料三段組成。",
                    services.Manuals.LoadNodeContent(child)!.Blocks.OfType<ParagraphBlock>().Select(b => b.Text));
                // Left untitled, the section is the chapter's own text: no 「2.1 動作概述」 under 「2 動作概述」.
                var rendered = services.Manuals.Render(saved).Manual.AllSections().Single(s => s.NodeId == child.Id);
                Assert.True(rendered.IsLead);
                Assert.Null(rendered.Number);
                var preview = workbench.ManualPreview.Single(p => p.Section.NodeId == child.Id);
                Assert.Equal("", preview.Heading);
                var word = Path.Combine(root, "lead.docx");
                ManualStudio.Export.DocxExporter.Export(services.Manuals.Render(saved).Manual, word, new ManualStudio.Export.ExportOptions());
                using (var document = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(word, false))
                {
                    var headings = document.MainDocumentPart!.Document!.Body!.Descendants<DocumentFormat.OpenXml.Wordprocessing.Paragraph>()
                        .Where(p => p.ParagraphProperties?.ParagraphStyleId?.Val?.Value?.StartsWith("Heading") == true)
                        .Select(p => p.InnerText).ToList();
                    Assert.Single(headings, h => h.Contains("動作概述"));
                }

                // 2) From the chapter editor: 「调整」 on a chapter also leads to a section ready for text.
                var fault = workbench.ManualPreview.Single(p => p.Section.Title == "故障訊息及排除方法");
                await fault.AdjustCommand.ExecuteAsync(null);
                var chapterEditor = Assert.IsType<ChapterEditorViewModel>(workbench.Editor);
                Assert.NotNull(chapterEditor.AddSectionCommand);
                await chapterEditor.AddSectionCommand!.ExecuteAsync(null);
                Assert.IsType<ModuleEditorViewModel>(workbench.Editor);
                Assert.Single(workbench.ManualPreview, p => p.IsAdjusting);
                window.Close();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }
}
