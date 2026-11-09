using Avalonia.Controls;
using Avalonia.Headless;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Import.Word;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class SixChapterScreenUploadTests
{
    [Fact]
    [Trait("Category","Slow")]
    public async Task Real_uploaded_manual_image_uses_OCR_and_standard_explanations_in_same_workbench()
    {
        var original = @"C:\Users\SAC\Downloads\操作手册制作流程\操作手册制作流程\2106802-1 CSC-1100A  操作說明書改机型CSU-713B.doc";
        var parts = WordBinaryReader.Read(File.ReadAllBytes(original));
        var image = parts.SkipWhile(p => p is not ManualStudio.Import.DocParagraph { HeadingLevel: 1 } h || !h.Text.StartsWith("3."))
            .OfType<ManualStudio.Import.DocImage>().First();
        var data = Directory.CreateTempSubdirectory("six-screen-ui-").FullName;
        var previous = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            var imagePath = Path.Combine(data, "导航画面" + image.Extension);
            File.WriteAllBytes(imagePath, image.Data);
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => new FakeChatClient("{}"));
                var window = new Window();
                var dialogs = new AutoDialogs(new DialogService(window)) { NextFiles = [imagePath] };
                services.Dialogs = dialogs;
                services.Labels.Save(new LabelEntry { Label = "自动画面", Description = "进入自动运行控制画面。", Scope = ModuleScope.Builtin }, "测试");
                var main = new MainViewModel(services);
                var machine = services.Machines.List().First();
                var manual = services.SixChapterManuals.Create(machine.Id, "中文上传画面", "HMI-001").Manual;
                var workbench = new WorkbenchViewModel(services, main, manual.Id);
                await workbench.UploadScreensCommand.ExecuteAsync(null);
                Assert.Contains("已加入1张", workbench.Status);
                var loaded = services.Manuals.Load(manual.Id)!;
                var nodes = loaded.Nodes.Where(n => n.ModuleId != null).ToList();
                var blocks = nodes.SelectMany(n => services.Manuals.LoadNodeContent(n)!.Blocks)
                    .OfType<ManualStudio.Core.Content.ScreenBlock>().ToList();
                var screen = Assert.Single(blocks);
                Assert.NotEmpty(screen.Elements);
                Assert.Contains(screen.Elements, e => e.Description == "进入自动运行控制画面。");
                Assert.True(services.Assets.Exists(screen.Asset));
                (services.Ocr as IDisposable)?.Dispose();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, previous);
            SqliteConnection.ClearAllPools();
            Directory.Delete(data,true);
        }
    }
}
