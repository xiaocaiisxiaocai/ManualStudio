using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using ManualStudio.Data;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

/// <summary>
/// The section text box shows formatting, not syntax: bold text is bold with its <c>**</c> hidden, headings are large,
/// list marks become bullets and notices are tinted. The text it edits is still the same simple Markdown.
/// </summary>
[Collection(nameof(GlobalLogCollection))]
public sealed class MarkdownEditorTests
{
    private const string Text = "本機由**上料、輸送與下料**三段組成。\n\n## 上料段\n- 放入 Tray\n- 按「啟動」\n\n> 注意：作業前確認安全門已關閉。";

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Formatting_is_shown_and_the_marks_are_hidden_while_the_text_stays_markdown()
    {
        var root = Directory.CreateTempSubdirectory("markdown-editor-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, root);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => new FakeChatClient("{}"));
                var window = new MainWindow { Width = 1200, Height = 800 };
                services.Dialogs = new AutoDialogs(new DialogService(window));
                var machine = services.Machines.List().Single();
                var manual = services.SixChapterManuals.Create(machine.Id, "编辑器测试", "MD-1").Manual;
                var main = new MainViewModel(services);
                window.DataContext = main;
                window.Show();
                main.OpenWorkbench(manual.Id);
                Dispatcher.UIThread.RunJobs();
                var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
                ((AutoDialogs)services.Dialogs).NextText = "";
                await workbench.ManualPreview.First(p => p.IsEmptyChapter).WriteCommand.ExecuteAsync(null);
                var run = Assert.IsType<TextRunBlockViewModel>(Assert.Single(Assert.IsType<ModuleEditorViewModel>(workbench.Editor).Blocks));
                run.Markdown = Text;
                Dispatcher.UIThread.RunJobs();

                var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
                Assert.Equal(Text, editor.Text);
                var view = editor.TextArea.TextView;
                view.EnsureVisualLines();
                // The rendered first line hides both ** marks: it is shorter on screen than in the text.
                var first = view.GetOrConstructVisualLine(editor.Document.GetLineByNumber(1));
                Assert.Contains(first.Elements, e => e.DocumentLength == 2 && e.VisualLength <= 1);

                // The format bar floats over the selection, wherever it is in a long text, and works from there.
                var box = Assert.Single(window.GetVisualDescendants().OfType<MarkdownTextBox>());
                var bar = box.FindControl<Popup>("FormatBar")!;
                Assert.False(bar.IsOpen);
                var noticeLine = editor.Document.GetLineByNumber(editor.Document.LineCount);
                editor.TextArea.Focus();
                editor.Select(noticeLine.Offset + 2, 2);
                Dispatcher.UIThread.RunJobs();
                Assert.True(bar.IsOpen);
                Assert.True(bar.PlacementRect!.Value.Y > 0);
                var output = Path.Combine(ArchitectureTests.TestRoot(), "out", "markdown-editor");
                Directory.CreateDirectory(output);
                window.CaptureRenderedFrame()!.Save(Path.Combine(output, "format-bar.png"), new PngBitmapEncoderOptions());
                box.FindControl<Button>("BoldButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Contains("**注意**", run.Markdown);
                editor.Select(0, 0);
                Dispatcher.UIThread.RunJobs();
                Assert.False(bar.IsOpen);
                run.Markdown = Text;
                Dispatcher.UIThread.RunJobs();

                // Typing in the box reaches the model; the save still produces the same blocks as before.
                editor.Document.Insert(editor.Document.TextLength, "\n\n第二段。");
                Assert.EndsWith("第二段。", run.Markdown);
                await workbench.ManualPreview.Single(p => p.IsAdjusting).SaveCommand.ExecuteAsync(null);
                var saved = services.Manuals.Render(services.Manuals.Load(manual.Id)!).Manual.AllSections()
                    .SelectMany(s => s.Blocks).ToList();
                Assert.Contains(saved, b => b is ManualStudio.Core.Content.ParagraphBlock p && p.Text == "本機由**上料、輸送與下料**三段組成。");
                Assert.Contains(saved, b => b is ManualStudio.Core.Content.SubheadingBlock s && s.Text == "上料段");
                Assert.Contains(saved, b => b is ManualStudio.Core.Content.NoticeBlock);

                await workbench.ManualPreview.First(p => p.Section.Blocks.OfType<ManualStudio.Core.Content.SubheadingBlock>().Any())
                    .AdjustCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()!.Save(Path.Combine(output, "editor.png"), new PngBitmapEncoderOptions());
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
