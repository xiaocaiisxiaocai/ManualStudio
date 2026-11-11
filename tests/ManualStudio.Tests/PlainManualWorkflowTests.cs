using Avalonia;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DocumentFormat.OpenXml.Packaging;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class PlainManualWorkflowTests
{
    [Fact]
    public async Task Employees_create_and_adjust_real_text_while_unchanged_automatic_fields_keep_their_links()
    {
        var root = Directory.CreateTempSubdirectory("plain-manual-").FullName;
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
                machine.Variables["電源"] = "380V";
                services.Machines.Save(machine);
                var second = services.Machines.Save(new Machine { Code = "PLAIN-2", Name = "第二设备" });
                var shared = services.Library.Create(new Module
                {
                    Key = "action.plain-test", Title = "{型號} 动作说明", Scope = ModuleScope.Builtin,
                    Blocks =
                    [
                        new ParagraphBlock { Text = "设备 {型號}，电源 {電源}。" },
                        new ParagraphBlock { Text = "原说明" },
                        new ParagraphBlock { Text = "隐藏 {型號}", Condition = new Condition { AllOf = ["NotInstalled"] } },
                        new TableBlock { Header = ["项目", "内容"], Rows = [["电源", "{電源}"], ["备注", "原备注"]] },
                        new ParagraphBlock { Text = "本册：{手冊名稱}" },
                    ],
                }, "test");
                services.SixChapterManuals.SetBindings(machine.Id, [shared.Id], []);
                var legacy = services.SixChapterManuals.Create(machine.Id, "{機型名稱} {型號} 操作说明书", "PLAIN-1").Manual;
                var main = new MainViewModel(services);
                window.DataContext = main;
                window.Show();
                var list = main.Manuals;
                list.NewMachine = list.Machines.Single(item => item.Id == machine.Id);
                Assert.Contains(machine.Code, list.NewTitle);
                Assert.Contains(machine.Name, list.NewTitle);
                Assert.DoesNotContain("{", list.NewTitle);
                list.NewMachine = list.Machines.Single(item => item.Id == second.Id);
                Assert.Equal("第二設備 PLAIN-2 操作說明書", list.NewTitle);
                list.NewTitle = "客户专用说明书";
                list.NewMachine = list.Machines.Single(item => item.Id == machine.Id);
                Assert.Equal("客户专用说明书", list.NewTitle);
                var summary = list.Manuals.Single(item => item.Id == legacy.Id);
                Assert.DoesNotContain("{", summary.Title);
                Assert.Contains(machine.Code, summary.Title);
                Assert.Contains("{型號}", services.Manuals.Load(legacy.Id)!.Title);

                var output = Path.Combine(RepoRoot(), "out", "plain-manual-workflow");
                Directory.CreateDirectory(output);
                list.NewTitle = "";
                list.NewMachine = list.Machines.Single(item => item.Id == second.Id);
                Dispatcher.UIThread.RunJobs();
                Snap(window, output, "manual-list.png");
                window.Width = 980; window.Height = 620;
                Dispatcher.UIThread.RunJobs();
                Snap(window, output, "manual-list-980.png");
                window.Width = 1440; window.Height = 900;
                await list.CreateCommand.ExecuteAsync(null);
                Assert.Equal("第二設備 PLAIN-2 操作說明書", Assert.IsType<WorkbenchViewModel>(main.CurrentPage).ManualTitle);
                Assert.Contains(services.Manuals.List(), item => item.Title == "第二設備 PLAIN-2 操作說明書");

                main.OpenWorkbench(legacy.Id);
                var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
                Assert.DoesNotContain("{", workbench.ManualTitle);
                Assert.False(workbench.HasUnsavedChanges);
                workbench.ManualNo = "PLAIN-UPDATED";
                await workbench.SaveEditorCommand.ExecuteAsync(null);
                Assert.False(workbench.HasUnsavedChanges);
                Assert.Contains("{型號}", services.Manuals.Load(legacy.Id)!.Title);
                // Shared content opens in the module library with this manual's machine as preview.
                var section = workbench.ManualPreview.Single(item => item.Section.ModuleId == shared.Id);
                Assert.True(section.IsShared);
                await section.AdjustCommand.ExecuteAsync(null);
                Assert.IsType<MaintenanceViewModel>(main.CurrentPage);
                Assert.True(main.Library.CanReturn);
                Assert.True(main.Library.IsEditingContent);
                var editor = main.Library.Editor!;
                Assert.DoesNotContain("{", editor.Title);
                // Text before the table is one box; the table keeps its own editor; the hidden option stays out of sight.
                Assert.Equal(3, editor.DisplayBlocks.Count());
                var texts = editor.Blocks.OfType<TextRunBlockViewModel>().ToList();
                Assert.Equal($"设备 {machine.Code}，电源 380V。\n\n原说明", texts[0].Markdown);
                Assert.DoesNotContain("{", texts.Last().Markdown);
                Assert.Contains("{型號}", editor.BuildBlocks().OfType<ParagraphBlock>().First().Text);
                texts[0].Markdown = $"设备 {machine.Code}，电源 380V。\n\n员工直接填写的新说明";
                editor.Blocks.OfType<TableBlockViewModel>().Single().SetCells(["项目", "内容"],
                    new List<IReadOnlyList<string>> { new[] { "电源", "380V" }, new[] { "备注", "改后的备注" } });
                Dispatcher.UIThread.RunJobs();
                Snap(window, output, "plain-adjustment.png");
                await main.Library.SaveCommand.ExecuteAsync(null);
                // Saving goes back to the manual, which shows the new shared version.
                Assert.Same(workbench, main.CurrentPage);
                Assert.False(main.Library.CanReturn);
                var saved = services.Library.Get(shared.Id)!;
                Assert.Equal("{型號} 动作说明", saved.Title);
                Assert.Contains("{電源}", saved.Blocks.OfType<ParagraphBlock>().First().Text);
                Assert.Contains(saved.Blocks, block => block.Condition?.AllOf.Contains("NotInstalled") == true);
                Assert.Equal("{電源}", saved.Blocks.OfType<TableBlock>().Single().Rows[0][1]);
                Assert.Equal("员工直接填写的新说明", saved.Blocks.OfType<ParagraphBlock>().ElementAt(1).Text);
                Assert.Contains(workbench.ManualPreview.SelectMany(item => item.Section.Blocks).OfType<ParagraphBlock>(),
                    paragraph => paragraph.Text == "员工直接填写的新说明");

                machine.Variables["電源"] = "220V";
                services.Machines.Save(machine);
                var rendered = services.Manuals.Render(services.Manuals.Load(legacy.Id)!).Manual;
                Assert.Contains(rendered.AllSections().SelectMany(item => item.Blocks).OfType<ParagraphBlock>(),
                    paragraph => paragraph.Text.Contains("220V"));
                dialogs.NextWordPath = Path.Combine(output, "plain-manual.docx");
                main.OpenWorkbench(legacy.Id);
                workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
                await workbench.ExportDraftCommand.ExecuteAsync(null);
                using var document = WordprocessingDocument.Open(dialogs.NextWordPath, false);
                var text = document.MainDocumentPart!.Document.InnerText;
                Assert.Contains("员工直接填写的新说明", text);
                Assert.Contains(machine.Code, text);
                Assert.Contains("本册：" + workbench.ManualTitle, text);
                Assert.DoesNotContain("{型號}", text);
                main.PageIndex = 1;
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                Snap(window, output, "equipment-parameters.png");
                window.Width = 980; window.Height = 620;
                Dispatcher.UIThread.RunJobs();
                Snap(window, output, "equipment-parameters-980.png");
                main.Maintenance.SelectedIndex = 4;
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                Snap(window, output, "company-details-980.png");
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

    private static void Snap(MainWindow window, string folder, string name) =>
        window.CaptureRenderedFrame()!.Save(Path.Combine(folder, name), new PngBitmapEncoderOptions());

    private static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ManualStudio.slnx"))) root = root.Parent;
        return root!.FullName;
    }
}
