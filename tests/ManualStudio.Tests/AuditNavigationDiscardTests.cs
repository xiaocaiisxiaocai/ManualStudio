using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using ManualStudio.Data;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class AuditNavigationDiscardTests
{
    [Fact]
    public async Task Sidebar_discard_really_removes_library_edits_before_the_page_is_reopened()
    {
        await WithWindow(async (services, main, dialogs, window, nav) =>
        {
            nav.SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            var library = main.Library;
            Assert.Same(main.Maintenance, main.CurrentPage);
            library.EditContentCommand.Execute(null);
            var originalTitle = library.Editor!.Title;
            library.Editor.Title += "应丢弃的修改";
            Assert.True(library.HasUnsavedChanges);
            dialogs.NextSave = SaveDecision.Discard;

            nav.SelectedIndex = 1;
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(main.Manuals, main.CurrentPage);
            Assert.False(library.HasUnsavedChanges);
            Assert.Equal(originalTitle, library.Editor!.Title);

            nav.SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(originalTitle, library.Editor!.Title);
            Assert.False(library.HasUnsavedChanges);
            Assert.Single(dialogs.Messages, message => message.StartsWith("未保存的修改:"));
        });
    }

    [Fact]
    public async Task Sidebar_discard_restores_machine_chapter_choices_without_saving_them()
    {
        await WithWindow(async (services, main, dialogs, window, nav) =>
        {
            nav.SelectedIndex = 3;
            main.Maintenance.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            var defaults = main.Maintenance.ChapterDefaults;
            var machineId = defaults.SelectedMachine!.Id;
            var before = services.SixChapterManuals.GetBindings(machineId).ActionModuleIds.ToArray();
            var choice = defaults.Actions.First();
            var moduleId = choice.Module.Id;
            var originalSelection = choice.IsSelected;
            choice.IsSelected = !originalSelection;
            Assert.True(defaults.HasUnsavedChanges);
            dialogs.NextSave = SaveDecision.Discard;

            nav.SelectedIndex = 1;
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(main.Manuals, main.CurrentPage);
            Assert.False(defaults.HasUnsavedChanges);
            Assert.Equal(before, services.SixChapterManuals.GetBindings(machineId).ActionModuleIds);

            nav.SelectedIndex = 3;
            main.Maintenance.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(originalSelection, defaults.Actions.Single(item => item.Module.Id == moduleId).IsSelected);
            Assert.False(defaults.HasUnsavedChanges);
        });
    }

    private static async Task WithWindow(Func<AppServices, MainViewModel, AutoDialogs, MainWindow, ListBox, Task> run)
    {
        var data = Directory.CreateTempSubdirectory("ms-navigation-discard-").FullName;
        var previous = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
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
                Dispatcher.UIThread.RunJobs();
                try { await run(services, main, dialogs, window, window.FindControl<ListBox>("Nav")!); }
                finally
                {
                    window.DataContext = null;
                    window.Close();
                }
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
}
