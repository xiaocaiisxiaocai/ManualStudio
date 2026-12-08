using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ManualStudio.AI;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class SimplifiedMaintenanceTests
{
    [Fact]
    public async Task Simple_preview_and_edit_preserve_shared_fields_versions_and_parameter_navigation()
    {
        await WithApp(async (services, main, dialogs, window, output, client) =>
        {
            var first = services.Machines.List().Single();
            first.Variables["電源"] = "380V";
            services.Machines.Save(first);
            var second = services.Machines.Save(new Machine { Code = "SIMPLE-2", Name = "第二机型", Variables = { ["電源"] = "220V" } });
            var shared = services.Library.Create(new Module
            {
                Key = "action.simple", Title = "{型號} 动作说明", Scope = ModuleScope.Builtin,
                Blocks = [new ParagraphBlock { Text = "设备 {型號} 使用 {電源} 电源，按键启动。" },
                    new ParagraphBlock { Text = "其他选配功能说明", Condition = new Condition { AllOf = ["NotInstalled"] } }],
            }, "test");
            services.SixChapterManuals.SetBindings(first.Id, [shared.Id], []);
            services.SixChapterManuals.SetBindings(second.Id, [shared.Id], []);
            var oldManual = services.SixChapterManuals.Create(first.Id, "第一手册", "S-1").Manual;
            main.PageIndex = 1;
            main.Maintenance.SelectedIndex = 2;
            await Task.Yield();
            var library = main.Library;
            library.SelectedItem = library.Items.Single(item => item.Module.Key == "spec.basic");
            Assert.True(library.IsParameterContent);
            Assert.False(library.CanEditContent);
            Assert.DoesNotContain(library.PreviewBlocks.SelectMany(block => block.Texts()), text => text.Contains('{'));
            Dispatcher.UIThread.RunJobs();
            Snap(window, output, "spec-preview.png");
            library.EditContentCommand.Execute(null);
            Assert.False(library.IsEditingContent);
            await library.EditMachineParametersCommand.ExecuteAsync(null);
            Assert.Equal(0, main.Maintenance.SelectedIndex);
            Assert.Equal(first.Id, main.Machines.SelectedMachine!.Id);
            main.Maintenance.SelectedIndex = 2;
            await Task.Yield();
            library.ChapterFilter = library.ChapterFilters.Single(choice => (ManualChapter)choice.Value == ManualChapter.Action);
            await Task.Yield();
            library.SelectedItem = library.Items.Single(item => item.Module.Id == shared.Id);
            library.PreviewMachine = library.MachineChoices.Single(choice => (int)choice.Value == second.Id);
            await Task.Yield();
            Assert.Contains(second.Code, library.PreviewTitle);
            Assert.Contains("220V", string.Join("", library.PreviewBlocks.SelectMany(block => block.Texts())));
            Dispatcher.UIThread.RunJobs();
            Snap(window, output, "shared-preview.png");

            library.EditContentCommand.Execute(null);
            var editor = library.Editor!;
            var paragraph = editor.DisplayBlocks.OfType<TextRunBlockViewModel>().Single();
            Assert.Equal("设备 {型號} 使用 {電源} 电源，按键启动。", paragraph.Markdown);
            Assert.Equal(second.Code, paragraph.ResolveField("型號"));
            Assert.Equal("220V", paragraph.ResolveField("電源"));
            paragraph.Markdown += " 操作前先检查。";
            await library.SaveCommand.ExecuteAsync(null);
            var saved = services.Library.Get(shared.Id)!;
            Assert.Equal("{型號} 动作说明", saved.Title);
            Assert.Equal("设备 {型號} 使用 {電源} 电源，按键启动。 操作前先检查。", saved.Blocks.OfType<ParagraphBlock>().First().Text);
            Assert.Contains(saved.Blocks, block => block.Condition?.AllOf.Contains("NotInstalled") == true);
            Assert.Equal(shared.Version + 1, saved.Version);
            var oldNode = services.Manuals.Load(oldManual.Id)!.Nodes.Single(node => node.ModuleId == shared.Id);
            // Manuals follow shared content: the existing manual shows the new wording too.
            Assert.Contains("操作前先检查", services.Manuals.LoadNodeContent(oldNode)!.Blocks.OfType<ParagraphBlock>().First().Text);

            // Clicking a field pill updates the preview machine's parameter while preserving {電源} in the shared library.
            library.EditContentCommand.Execute(null);
            dialogs.NextText = "110V";
            await library.Editor!.FillFieldAsync("電源");
            Assert.Equal("110V", library.Editor!.ResolveFieldValue("電源"));
            Assert.True(library.HasUnsavedChanges);
            dialogs.NextSave = SaveDecision.Discard;
            await library.CancelContentCommand.ExecuteAsync(null);
            Assert.False(library.HasUnsavedChanges);
            Assert.Equal("220V", services.Machines.Get(second.Id)!.Variables["電源"]);

            library.Scope = library.ScopeChoices.Single(choice => (ModuleScope)choice.Value == ModuleScope.Machine);
            library.MachineChoice = library.MachineChoices.Single(choice => (int)choice.Value == first.Id);
            await library.SaveSettingsCommand.ExecuteAsync(null);
            Assert.Equal(ModuleScope.Builtin, services.Library.Get(shared.Id)!.Scope);
            Assert.Equal(saved.Version, services.Library.Get(shared.Id)!.Version);
            library.DiscardPending();
            library.SelectedRevision = library.Revisions.Single(revision => revision.Version == shared.Version);
            dialogs.NextConfirm = true;
            await library.RollbackCommand.ExecuteAsync(null);
            Assert.Equal(saved.Version + 1, services.Library.Get(shared.Id)!.Version);
            Assert.DoesNotContain("操作前先检查", services.Library.Get(shared.Id)!.Blocks.OfType<ParagraphBlock>().First().Text);
            Assert.False(library.HasUnsavedChanges);
        });
    }

    [Fact]
    public async Task Feature_checkboxes_discard_and_tools_keep_data_and_use_a_single_manual_check()
    {
        await WithApp(async (services, main, dialogs, window, output, client) =>
        {
            var machine = services.Machines.List().Single();
            machine.Features = ["Robot", "特殊 功能"];
            services.Machines.Save(machine);
            main.PageIndex = 1;
            main.Maintenance.SelectedIndex = 0;
            main.Machines.Activate();
            Assert.True(main.Machines.FeatureOptions.Single(option => option.Name == "特殊 功能").IsSelected);
            main.Machines.FeatureOptions.Single(option => option.Name == "Robot").IsSelected = false;
            Assert.True(main.Machines.HasUnsavedChanges);
            Assert.True(await main.Machines.TrySavePendingAsync());
            Assert.Equal(new[] { "特殊 功能" }, services.Machines.Get(machine.Id)!.Features);
            await main.Machines.AddFeatureCommand.ExecuteAsync(null);
            Assert.True(await main.Machines.TrySavePendingAsync());
            Assert.Contains("test", services.Machines.Get(machine.Id)!.Features);
            Assert.Contains("特殊 功能", services.Machines.Get(machine.Id)!.Features);
            main.Machines.Name = "应放弃的名称";
            dialogs.NextSave = SaveDecision.Discard;
            main.Maintenance.SelectedIndex = 3;
            await Task.Yield();
            Assert.False(main.Machines.HasUnsavedChanges);
            Assert.NotEqual("应放弃的名称", main.Machines.Name);
            Assert.NotNull(main.Labels.SelectedEntry);
            var grouped = main.Labels.Entries.First(entry => entry.Description.Contains("{group}", StringComparison.Ordinal));
            main.Labels.SelectedEntry = grouped;
            Assert.DoesNotContain("{group}", main.Labels.Description);
            Assert.True(main.Labels.HasAutomaticGroup);
            main.Labels.Description += " 检查后操作。";
            await main.Labels.SaveCommand.ExecuteAsync(null);
            var savedDescription = services.Labels.List().Single(entry => entry.Id == grouped.Id).Description;
            Assert.Contains("{group}", savedDescription);
            Assert.DoesNotContain("当前机构", savedDescription);
            main.Labels.Description = main.Labels.Description.Replace("当前机构", "错误机构", StringComparison.Ordinal);
            await main.Labels.SaveCommand.ExecuteAsync(null);
            Assert.Equal(savedDescription, services.Labels.List().Single(entry => entry.Id == grouped.Id).Description);
            main.Labels.DiscardPending();
            main.Labels.Description = "尚未保存的释义";
            main.Labels.Patterns.First().Template += "未保存";
            main.Labels.OcrIgnoreText += "\n未保存的过滤";
            main.Maintenance.SelectedIndex = 4;
            await Task.Yield();
            Assert.False(main.Labels.HasUnsavedChanges);
            main.Settings.Author = "未保存作者";
            dialogs.NextSave = SaveDecision.Cancel;
            await main.Settings.OpenOcrToolCommand.ExecuteAsync(null);
            Assert.IsType<MaintenanceViewModel>(main.CurrentPage);
            dialogs.NextSave = SaveDecision.Discard;
            await main.Settings.OpenOcrToolCommand.ExecuteAsync(null);
            Assert.Same(main.OcrAccuracy, main.CurrentPage);
            Assert.NotEqual("未保存作者", main.Settings.Author);
            main.OcrAccuracy.BackToSettingsCommand.Execute(null);
            Assert.Same(main.Maintenance, main.CurrentPage);
            Assert.Equal(4, main.Maintenance.SelectedIndex);

            var manual = services.SixChapterManuals.Create(machine.Id, "简化检查手册", "S-CHECK").Manual;
            main.OpenWorkbench(manual.Id);
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            // 检查手册 runs the rule checks only; the model is called only by its own AI 校对 button.
            services.Ai.SaveOptions(new AiOptions { Endpoint = "https://example.test/v1", Model = "test" });
            await workbench.CheckManualCommand.ExecuteAsync(null);
            Assert.Empty(client.Requests);
            Assert.True(workbench.IsIssuesExpanded);
            Assert.StartsWith("检查结果", workbench.Status);
            await workbench.ReviewWithAiCommand.ExecuteAsync(null);
            Assert.NotEmpty(client.Requests);
            Assert.Contains("AI 检查完成", workbench.Status);
            Dispatcher.UIThread.RunJobs();
            Snap(window, output, "workbench.png");
        });
    }

    private static async Task WithApp(Func<AppServices, MainViewModel, AutoDialogs, MainWindow, string, FakeChatClient, Task> run)
    {
        var directory = Directory.CreateTempSubdirectory("simple-maintenance-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, directory);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var client = new FakeChatClient("{}");
                var services = AppServices.Create(_ => client);
                Converters.Assets = services.Assets;
                var window = new MainWindow();
                var dialogs = new AutoDialogs(new DialogService(window));
                services.Dialogs = dialogs;
                var main = new MainViewModel(services);
                window.DataContext = main;
                window.Show();
                var output = Path.Combine(RepoRoot(), "out", "simplified-maintenance");
                Directory.CreateDirectory(output);
                try { await run(services, main, dialogs, window, output, client); }
                finally { window.Close(); }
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

    private static void Snap(MainWindow window, string output, string name) => window.CaptureRenderedFrame()!.Save(Path.Combine(output, name), new PngBitmapEncoderOptions());
    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ManualStudio.slnx"))) directory = directory.Parent;
        return directory!.FullName;
    }
}
