using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ManualStudio.Core.Content;
using ManualStudio.Data;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;
using DocumentFormat.OpenXml.Packaging;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class PreviewWorkbenchTests
{
    [Fact]
    public async Task Preview_is_default_and_adjustments_save_cancel_and_preserve_other_sections()
    {
        var directory = Directory.CreateTempSubdirectory("preview-workbench-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, directory);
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
                var main = new MainViewModel(services);
                window.DataContext = main;
                window.Show();
                await main.Manuals.CreateCommand.ExecuteAsync(null);
                var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(window.GetVisualDescendants().OfType<TabControl>());
                Assert.All(workbench.ManualPreview, s => Assert.False(s.IsAdjusting));
                var document = Assert.Single(window.GetVisualDescendants().OfType<ItemsControl>(),
                    c => c.Name == "DocumentSections");
                Assert.True(document.Bounds.Width > 550);
                Assert.True(window.GetVisualDescendants().OfType<TablePreviewView>().Any());
                var output = Path.Combine(RepoRoot(), "out", "preview-workbench-acceptance");
                Directory.CreateDirectory(output);
                window.CaptureRenderedFrame()!.Save(Path.Combine(output, "initial-preview.png"), new PngBitmapEncoderOptions());
                var priorTheme = Application.Current!.RequestedThemeVariant;
                Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
                Dispatcher.UIThread.RunJobs();
                var documentTheme = Assert.Single(window.GetVisualDescendants().OfType<ThemeVariantScope>());
                Assert.Equal(Avalonia.Styling.ThemeVariant.Light, documentTheme.ActualThemeVariant);
                window.CaptureRenderedFrame()!.Save(Path.Combine(output, "preview-dark.png"), new PngBitmapEncoderOptions());
                Application.Current.RequestedThemeVariant = priorTheme;
                Dispatcher.UIThread.RunJobs();
                // Shared content is edited in place too; Esc (cancel) leaves it untouched.
                var sharedSection = workbench.ManualPreview.First(s => s.IsShared && s.Section.Blocks.OfType<ParagraphBlock>().Any());
                await sharedSection.AdjustCommand.ExecuteAsync(null);
                Assert.True(sharedSection.IsAdjusting);
                sharedSection.CancelCommand.Execute(null);
                Assert.False(sharedSection.IsAdjusting);
                Assert.Same(workbench, main.CurrentPage);
                // This manual's own text is adjusted in place.
                await workbench.ManualPreview.First(s => s.IsEmptyChapter).WriteCommand.ExecuteAsync(null);
                Assert.IsType<ModuleEditorViewModel>(workbench.Editor).Blocks.OfType<TextRunBlockViewModel>().First().Markdown = "本册自己的段落。";
                await workbench.ManualPreview.Single(s => s.IsAdjusting).SaveCommand.ExecuteAsync(null);
                var section = workbench.ManualPreview.First(s => !s.IsShared && s.Section.Blocks.OfType<ParagraphBlock>().Any());
                var sourceText = section.Section.Blocks.OfType<ParagraphBlock>().First().Text;
                var originalId = section.Section.NodeId;
                await section.AdjustCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(section.IsAdjusting);
                var editor = Assert.IsType<ModuleEditorViewModel>(section.Editor);
                Assert.Contains(window.GetVisualDescendants().OfType<InlineSectionEditorView>(), v => ReferenceEquals(v.DataContext, editor));
                var paragraph = editor.Blocks.OfType<TextRunBlockViewModel>().First();
                paragraph.Markdown = "只调整当前预览中的段落。";
                var other = workbench.ManualPreview.First(s => s.Section.NodeId != originalId && s.Section.Blocks.Count > 0);
                // Merely navigating the outline does not replace an active document edit.
                workbench.SelectedNode = workbench.Roots.SelectMany(n => n.SelfAndDescendants()).First(n => n.Node.Id == other.Section.NodeId);
                Assert.Same(editor, workbench.Editor);
                // Clicking another section saves this one on the way, without a question, and opens the other.
                await other.AdjustCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                var afterSwitch = workbench.ManualPreview.Single(s => s.IsAdjusting);
                Assert.Equal(other.Section.Title, afterSwitch.Section.Title); // node ids are rewritten by a save
                Assert.Contains(workbench.ManualPreview.SelectMany(s => s.Section.Blocks).OfType<ParagraphBlock>(),
                    p => p.Text == "只调整当前预览中的段落。");
                afterSwitch.CancelCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.All(workbench.ManualPreview, s => Assert.False(s.IsAdjusting));
                var saved = workbench.ManualPreview.Single(s => s.Section.Blocks.OfType<ParagraphBlock>().Any(p => p.Text == "只调整当前预览中的段落。"));
                await saved.AdjustCommand.ExecuteAsync(null);
                var reopened = Assert.IsType<ModuleEditorViewModel>(saved.Editor);
                reopened.Blocks.OfType<TextRunBlockViewModel>().First().Markdown = "取消的改动";
                saved.CancelCommand.Execute(null);
                Assert.False(saved.IsAdjusting);
                Assert.DoesNotContain(workbench.ManualPreview.SelectMany(s => s.Section.Blocks).OfType<ParagraphBlock>(),
                    p => p.Text == "取消的改动");
                Assert.NotEqual(sourceText, saved.Section.Blocks.OfType<ParagraphBlock>().First().Text);

                Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()!.Save(Path.Combine(output, "preview.png"), new PngBitmapEncoderOptions());
                var latest = workbench.ManualPreview.Single(s => s.Section.NodeId == saved.Section.NodeId);
                await latest.AdjustCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()!.Save(Path.Combine(output, "inline-adjustment.png"), new PngBitmapEncoderOptions());
                latest.CancelCommand.Execute(null);
                var tableSection = workbench.ManualPreview.First(s => s.Section.Blocks.OfType<TableBlock>().Any());
                await tableSection.AdjustCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                var tableEditor = Assert.IsType<ModuleEditorViewModel>(tableSection.Editor).Blocks.OfType<TableBlockViewModel>().First();
                var tableControl = Assert.Single(window.GetVisualDescendants().OfType<TableCellEditorView>(),
                    view => ReferenceEquals(view.DataContext, tableEditor));
                var tableGrid = tableControl.GetVisualDescendants().OfType<DataGrid>().Single();
                var tableRow = Assert.IsType<TableCellEditorView.CellRow>(tableGrid.ItemsSource.Cast<object>().First());
                tableRow.Cells[0].Text = "已核对规格";
                window.CaptureRenderedFrame()!.Save(Path.Combine(output, "table-adjustment.png"), new PngBitmapEncoderOptions());
                await tableSection.SaveCommand.ExecuteAsync(null);
                dialogs.NextWordPath = Path.Combine(output, "preview-edited.docx");
                await workbench.ExportDraftForTestAsync();
                using (var exported = WordprocessingDocument.Open(dialogs.NextWordPath, false))
                    Assert.Contains("已核对规格", exported.MainDocumentPart!.Document!.InnerText);
                window.Width = 980; window.Height = 620;
                Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()!.Save(Path.Combine(output, "preview-980.png"), new PngBitmapEncoderOptions());
                window.Close();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Typing_over_missing_data_in_shared_text_fills_the_machine_data_and_keeps_the_text_shared()
    {
        var directory = Directory.CreateTempSubdirectory("preview-placeholder-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, directory);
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
                machine.Variables.Remove("電源");
                services.Machines.Save(machine);
                var main = new MainViewModel(services);
                window.DataContext = main;
                window.Show();
                await main.Manuals.CreateCommand.ExecuteAsync(null);
                var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
                Dispatcher.UIThread.RunJobs();

                var section = workbench.ManualPreview.First(s => s.Section.Blocks.OfType<NoticeBlock>().Any(n => n.Text.Contains("【待填：電源】")));
                Assert.True(section.IsShared);
                await section.AdjustCommand.ExecuteAsync(null);
                var editorVm = Assert.IsType<ModuleEditorViewModel>(section.Editor);
                var run = editorVm.Blocks.OfType<TextRunBlockViewModel>()
                    .First(r => r.Markdown.Contains("{電源}"));
                Assert.Null(run.ResolveField("電源"));
                Dispatcher.UIThread.RunJobs();
                // Verify the inline field pill rendered visually as an amber pending pill instead of raw braces.
                var pills = window.GetVisualDescendants().OfType<Border>()
                    .Where(b => b.Classes.Contains("field-pill") && Equals(b.Tag, "電源")).ToList();
                Assert.NotEmpty(pills);
                Assert.Contains("待填：電源", Assert.IsType<TextBlock>(pills[0].Child).Text);
                var output = Path.Combine(RepoRoot(), "out", "preview-workbench-acceptance");
                Directory.CreateDirectory(output);
                window.CaptureRenderedFrame()!.Save(Path.Combine(output, "placeholder-editor.png"), new PngBitmapEncoderOptions());

                // Click/fill the inline field pill: machine data updates while shared text keeps {電源}.
                dialogs.NextText = "3相 380V 50Hz";
                await run.FillFieldAsync("電源");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("3相 380V 50Hz", run.ResolveField("電源"));
                var updatedPill = window.GetVisualDescendants().OfType<Border>()
                    .First(b => b.Classes.Contains("field-pill") && Equals(b.Tag, "電源"));
                Assert.Equal("3相 380V 50Hz", Assert.IsType<TextBlock>(updatedPill.Child).Text);
                await section.SaveCommand.ExecuteAsync(null);

                Assert.True(services.Machines.Get(machine.Id)!.Variables.TryGetValue("電源", out var power),
                    workbench.Status + " | " + string.Join(" | ", dialogs.Messages));
                Assert.Equal("3相 380V 50Hz", power);
                Assert.Contains("電源", workbench.Status);
                var shared = services.Library.List(new ManualStudio.Data.Services.ModuleQuery()).Single(m => m.Key == "safety.system");
                Assert.Contains(shared.Blocks.OfType<NoticeBlock>(), n => n.Text.Contains("{電源}"));
                Assert.DoesNotContain(workbench.Issues, i => i.Issue.Missing.Contains("電源"));
                Assert.Contains(workbench.ManualPreview.SelectMany(s => s.Section.Blocks).OfType<NoticeBlock>(), n => n.Text.Contains("3相 380V 50Hz"));
                window.Close();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Table_cells_keep_literal_separators_multiline_and_hidden_formatting(bool withHeader)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(() =>
        {
            var block = new TableBlock
            {
                Header = withHeader ? ["项目", "说明"] : [], Rows = [["A", "原内容"]],
                ColumnWeights = [30, 70], Condition = ManualStudio.Core.Model.Condition.Parse("Robot"),
            };
            var owner = new ModuleEditorViewModel(null!, ManualStudio.Core.Model.ModuleType.Text, "表", [block], null, "", null, "test");
            var vm = Assert.IsType<TableBlockViewModel>(owner.Blocks.Single());
            var control = new TableCellEditorView { DataContext = vm };
            var window = new Window { Content = control, Width = 700, Height = 400 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var grid = control.GetVisualDescendants().OfType<DataGrid>().Single();
            var row = Assert.IsType<TableCellEditorView.CellRow>(grid.ItemsSource.Cast<object>().First());
            row.Cells[1].Text = "包含 | 分隔符\n第二行";
            var saved = Assert.IsType<TableBlock>(vm.ToBlock());
            Assert.Equal("包含 | 分隔符\n第二行", saved.Rows[0][1]);
            Assert.Equal([30,70], saved.ColumnWeights);
            Assert.Equal("Robot", saved.Condition!.ToString());
            Assert.Equal(withHeader ? 2 : 0, saved.Header.Count);
            Assert.True(owner.IsDirty);
            window.Close();
            return true;
        }, CancellationToken.None);
    }

    private static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ManualStudio.slnx"))) root = root.Parent;
        return root!.FullName;
    }
}
