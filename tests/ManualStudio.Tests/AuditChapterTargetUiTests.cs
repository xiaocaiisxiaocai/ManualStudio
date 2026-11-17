using Avalonia.Headless;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Data;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Import;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class AuditChapterTargetUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removed_upload_target_requires_explicit_selection_and_cancel_preserves_data(bool cancel)
    {
        var folder = Directory.CreateTempSubdirectory("audit-target-choice-").FullName;
        var previous = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, folder);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => new FakeChatClient("{}"));
                var dialogs = new AutoDialogs(null!) { CancelNextForm = cancel };
                services.Dialogs = dialogs;
                var manual = services.SixChapterManuals.Create(services.Machines.List().First().Id, "目标章节", "TARGET").Manual;
                ManualTree.Remove(manual, manual.Roots.Last());
                services.Manuals.SaveStructure(manual);
                var selected = manual.Roots.ElementAt(1);
                dialogs.NextChoice = selected.Id;
                var before = services.Manuals.Load(manual.Id)!;
                var main = new MainViewModel(services);
                main.OpenWorkbench(manual.Id);
                var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
                var accepted = await workbench.EnsureUploadChapterAsync(6);
                Assert.Equal(!cancel, accepted);
                var after = services.Manuals.Load(manual.Id)!;
                Assert.Equal(before.Nodes.Count, after.Nodes.Count);
                if (cancel)
                {
                    Assert.Equal(before.UpdatedAt, after.UpdatedAt);
                    Assert.Throws<ManualStudio.Data.Services.ManualChapterSelectionRequiredException>(() =>
                        services.ChapterImports.ResolveTarget(manual.Id, 6));
                }
                else
                {
                    Assert.Equal(selected.Id, services.ChapterImports.ResolveTarget(manual.Id, 6));
                    services.ChapterImports.ImportWorkbook(manual.Id,
                        [new BomTable("料件", ["料號", "說明"], [new[] { "001", "保留格式的零件" }])]);
                    var saved = services.Manuals.Load(manual.Id)!;
                    var target = saved.Nodes.Single(node => node.Id == selected.Id);
                    Assert.Contains(saved.Nodes.Where(node => node.ParentId == target.Id),
                        node => services.Manuals.LoadNodeContent(node)!.Blocks.OfType<TableBlock>().Any());
                }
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
