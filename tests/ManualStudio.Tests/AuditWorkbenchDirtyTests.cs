using Avalonia.Headless;
using ManualStudio.Assembly;
using ManualStudio.Data;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class AuditWorkbenchDirtyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_metadata_save_keeps_user_input_dirty_and_prevents_close(bool version)
    {
        await WithWorkbench(async (services, main, workbench, manualId) =>
        {
            var concurrent = services.Manuals.Load(manualId)!;
            ManualTree.AddChapter(concurrent, null, "另一窗口新增");
            services.Manuals.SaveStructure(concurrent);
            if (version) workbench.ManualVersion = "UNSAVED";
            else workbench.ManualNo = "UNSAVED";
            await workbench.SaveEditorCommand.ExecuteAsync(null);

            Assert.True(workbench.HasUnsavedChanges);
            Assert.Equal("UNSAVED", version ? workbench.ManualVersion : workbench.ManualNo);
            Assert.False(await main.TryCloseAsync());
            var saved = services.Manuals.Load(manualId)!;
            Assert.NotEqual("UNSAVED", version ? saved.Version : saved.ManualNo);
            Assert.Contains(saved.Roots, node => node.Title == "另一窗口新增");
        });
    }

    [Fact]
    public async Task Successful_metadata_normalization_does_not_leave_a_false_dirty_editor()
    {
        await WithWorkbench(async (services, main, workbench, manualId) =>
        {
            workbench.ManualNo = "  TRIM-001  ";
            workbench.ManualVersion = "  2.0  ";
            Assert.True(await workbench.TrySavePendingAsync());
            Assert.Equal("TRIM-001", workbench.ManualNo);
            Assert.Equal("2.0", workbench.ManualVersion);
            Assert.False(workbench.HasUnsavedChanges);
            var concurrent = services.Manuals.Load(manualId)!;
            ManualTree.AddChapter(concurrent, null, "並行新增");
            services.Manuals.SaveStructure(concurrent);
            Assert.True(await main.TryCloseAsync());
        });
    }

    [Fact]
    public async Task Failed_numbering_change_stays_dirty_while_successful_chapter_save_accepts_its_baseline()
    {
        await WithWorkbench(async (services, main, workbench, manualId) =>
        {
            workbench.SelectedNode = workbench.Roots.First();
            var chapter = Assert.IsType<ChapterEditorViewModel>(workbench.Editor);
            chapter.Title = "已保存的新章名";
            Assert.True(await workbench.TrySavePendingAsync());
            Assert.False(chapter.IsDirty);
            Assert.False(workbench.HasUnsavedChanges);

            var concurrent = services.Manuals.Load(manualId)!;
            ManualTree.AddChapter(concurrent, null, "並行新增");
            services.Manuals.SaveStructure(concurrent);
            var original = chapter.Numbered;
            chapter.Numbered = !original;
            Assert.False(await workbench.TrySavePendingAsync());
            Assert.True(chapter.IsDirty);
            Assert.True(workbench.HasUnsavedChanges);
            Assert.Equal(!original, chapter.Numbered);
            Assert.Equal(original, chapter.Node.Numbered);
        });
    }

    private static async Task WithWorkbench(Func<AppServices, MainViewModel, WorkbenchViewModel, int, Task> act)
    {
        var folder = Directory.CreateTempSubdirectory("audit-dirty-baseline-").FullName;
        var previous = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, folder);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => new FakeChatClient("{}"));
                services.Dialogs = new AutoDialogs(null!);
                var manual = services.SixChapterManuals.Create(services.Machines.List().First().Id, "保存基线", "BASE").Manual;
                var main = new MainViewModel(services);
                main.OpenWorkbench(manual.Id);
                await act(services, main, (WorkbenchViewModel)main.CurrentPage, manual.Id);
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, previous);
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, true);
        }
    }
}
