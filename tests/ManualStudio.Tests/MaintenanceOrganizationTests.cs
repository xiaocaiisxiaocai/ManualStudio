using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ManualStudio.Data;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class MaintenanceOrganizationTests
{
    [Fact]
    public async Task Machine_defaults_and_chapter_library_have_correct_categories_and_preview_first_layout()
    {
        var data = Directory.CreateTempSubdirectory("maintenance-organization-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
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
                main.PageIndex = 1;
                main.Maintenance.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                var defaults = main.Maintenance.ChapterDefaults;
                Assert.NotEmpty(defaults.Actions);
                Assert.NotEmpty(defaults.Faults);
                Assert.All(defaults.Actions, item => Assert.Equal(ManualChapter.Action, services.ChapterCatalog.GetChapter(item.Module)));
                Assert.All(defaults.Faults, item => Assert.Equal(ManualChapter.Fault, services.ChapterCatalog.GetChapter(item.Module)));
                Assert.DoesNotContain(defaults.Actions, item => item.Module.Key.StartsWith("front.") || item.Module.Key.StartsWith("hmi.") || item.Module.Key.StartsWith("terms."));
                Assert.DoesNotContain(defaults.Faults, item => item.Module.Key.StartsWith("motion."));
                Assert.DoesNotContain(defaults.Faults, item => item.Module.Key == "fault.servo-delta-asda");
                var action = defaults.Actions.First(item => item.Module.Key == "motion.description");
                action.IsSelected = true;
                Assert.True(defaults.CanSave);
                Assert.True(defaults.HasPreview);
                Assert.NotEmpty(defaults.PreviewBlocks);
                defaults.SaveCommand.Execute(null);
                Assert.False(defaults.CanSave);
                var machine = defaults.SelectedMachine!;
                Assert.Contains(action.Module.Id, services.SixChapterManuals.GetBindings(machine.Id).ActionModuleIds);
                var manual = services.SixChapterManuals.Create(machine.Id, "默认内容验收", "ORG-001").Manual;
                Assert.Contains(manual.Nodes, node => node.ModuleId == action.Module.Id);

                var output = Path.Combine(RepoRoot(), "out", "maintenance-organization");
                Directory.CreateDirectory(output);
                Dispatcher.UIThread.RunJobs();
                Snap(window, output, "machine-defaults.png");

                // Switching away with a pending checkbox change must honour Cancel.
                action.IsSelected = false;
                dialogs.NextSave = SaveDecision.Cancel;
                main.Maintenance.SelectedIndex = 2;
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, main.Maintenance.SelectedIndex);
                Assert.False(action.IsSelected);
                dialogs.NextSave = SaveDecision.Save;
                main.Maintenance.SelectedIndex = 2;
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, main.Maintenance.SelectedIndex);
                var library = main.Library;
                Assert.All(library.Items, item => Assert.Equal(ManualChapter.Safety, services.ChapterCatalog.GetChapter(item.Module)));
                Assert.DoesNotContain(library.Items, item => item.Module.Key == "front.about");
                Assert.False(library.IsEditingContent);
                Assert.NotNull(library.SelectedItem);
                Assert.NotEmpty(library.PreviewBlocks);
                Snap(window, output, "chapter-library.png");
                library.ChapterFilter = library.ChapterFilters.Single(choice => (ManualChapter)choice.Value == ManualChapter.Fault);
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                Assert.All(library.Items, item => Assert.Equal(ManualChapter.Fault, services.ChapterCatalog.GetChapter(item.Module)));
                Assert.NotNull(library.SelectedItem);
                Assert.Equal(ManualChapter.Fault, services.ChapterCatalog.GetChapter(library.SelectedItem.Module));
                Snap(window, output, "fault-library.png");

                library.EditContentCommand.Execute(null);
                Assert.True(library.IsEditingContent);
                Dispatcher.UIThread.RunJobs();
                Snap(window, output, "content-adjustment.png");
                var paragraph = library.Editor!.Blocks.OfType<TextRunBlockViewModel>().FirstOrDefault();
                if (paragraph is not null) paragraph.Markdown += "测试待保存内容";
                else library.Editor.Title += "测试待保存标题";
                dialogs.NextSave = SaveDecision.Cancel;
                library.ChapterFilter = library.ChapterFilters.Single(choice => (ManualChapter)choice.Value == ManualChapter.Safety);
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(ManualChapter.Fault, (ManualChapter)library.ChapterFilter.Value);
                Assert.True(library.HasUnsavedChanges);
                dialogs.NextSave = SaveDecision.Discard;
                library.ChapterFilter = library.ChapterFilters.Single(choice => (ManualChapter)choice.Value == ManualChapter.Safety);
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(ManualChapter.Safety, (ManualChapter)library.ChapterFilter.Value);
                Assert.False(library.HasUnsavedChanges);

                window.Width = 980; window.Height = 620;
                Dispatcher.UIThread.RunJobs();
                Snap(window, output, "chapter-library-980.png");
                main.Maintenance.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                Snap(window, output, "machine-defaults-980.png");

                // A machine switch saves pending choices against the machine being left.
                var fault = defaults.Faults.First();
                fault.IsSelected = true;
                var other = services.Machines.Save(new Machine { Code = "ZZ-SECOND", Name = "第二机型" });
                defaults.Machines.Add(other);
                dialogs.NextSave = SaveDecision.Cancel;
                defaults.SelectedMachine = other;
                await Task.Yield();
                Assert.Equal(machine.Id, defaults.SelectedMachine!.Id);
                Assert.True(fault.IsSelected);
                dialogs.NextSave = SaveDecision.Save;
                defaults.SelectedMachine = other;
                await Task.Yield();
                Assert.Equal(other.Id, defaults.SelectedMachine!.Id);
                Assert.Contains(fault.Module.Id, services.SixChapterManuals.GetBindings(machine.Id).FaultModuleIds);
                Assert.Empty(services.SixChapterManuals.GetBindings(other.Id).FaultModuleIds);

                // Reclassifying shared content persists without creating a content revision.
                var custom = services.Library.Create(new Module { Key = "custom.review", Title = "自建动作说明", Type = ModuleType.Text }, "test");
                main.Maintenance.SelectedIndex = 2;
                library.ChapterFilter = library.ChapterFilters.Single(choice => (ManualChapter)choice.Value == ManualChapter.Unclassified);
                await Task.Yield();
                library.SelectedItem = library.Items.Single(item => item.Module.Id == custom.Id);
                library.ModuleChapter = library.ChapterChoices.Single(choice => (ManualChapter)choice.Value == ManualChapter.Action);
                await library.SaveClassificationCommand.ExecuteAsync(null);
                Assert.Equal(ManualChapter.Action, services.ChapterCatalog.GetChapter(custom));
                Assert.Equal(custom.Version, services.Library.Get(custom.Id)!.Version);
                Assert.DoesNotContain(library.Items, item => item.Module.Id == custom.Id);
                library.ChapterFilter = library.ChapterFilters.Single(choice => (ManualChapter)choice.Value == ManualChapter.Action);
                await Task.Yield();
                library.SelectedItem = library.Items.Single(item => item.Module.Id == custom.Id);
                library.Editor!.ConditionText = "Robot";
                Assert.True(library.HasMetadataChanges);
                await library.SaveCommand.ExecuteAsync(null);
                Assert.False(library.HasMetadataChanges);
                Assert.Equal("Robot", services.Library.Get(custom.Id)!.Condition!.ToString());
                window.Close();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
            SqliteConnection.ClearAllPools();
            Directory.Delete(data, true);
        }
    }

    private static void Snap(Window window, string folder, string name) =>
        window.CaptureRenderedFrame()!.Save(Path.Combine(folder, name), new PngBitmapEncoderOptions());

    private static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ManualStudio.slnx"))) root = root.Parent;
        return root!.FullName;
    }
}
