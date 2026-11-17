using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ManualStudio.Data;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class DialogServiceTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task Optional_text_accepts_blank_input_in_the_real_dialog(string text)
    {
        await WithOwner(async owner =>
        {
            IDialogService dialogs = new DialogService(owner);
            var answer = dialogs.AskOptionalTextAsync("可选输入", "名称", text);
            var dialog = OpenDialog(owner);
            Click(dialog, "确定");
            Assert.False(dialog.IsVisible);

            var result = await answer;
            Assert.NotNull(result);
            Assert.Equal("", result.Text);
            Assert.False(dialog.IsVisible);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task Required_text_keeps_the_real_dialog_open_until_a_value_is_entered(string text)
    {
        await WithOwner(async owner =>
        {
            IDialogService dialogs = new DialogService(owner);
            var answer = dialogs.AskAsync("必填输入", "名称", text);
            var dialog = OpenDialog(owner);
            Click(dialog, "确定");

            Assert.False(answer.IsCompleted);
            Assert.True(dialog.IsVisible);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(),
                item => item.Text == "请先填写上面的内容。" && item.IsVisible);

            Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>()).Text = "  章节标题  ";
            Click(dialog, "确定");
            Assert.Equal("章节标题", (await answer)!.Text);
        });
    }

    [Fact]
    public async Task Cancelling_optional_text_is_distinct_from_confirming_empty_text()
    {
        await WithOwner(async owner =>
        {
            IDialogService dialogs = new DialogService(owner);
            var answer = dialogs.AskOptionalTextAsync("可选输入", "名称");
            Click(OpenDialog(owner), "取消");
            Assert.Null(await answer);
        });
    }

    [Fact]
    public async Task Writing_an_empty_chapter_accepts_the_real_blank_title_dialog_and_opens_body_editing()
    {
        var directory = Directory.CreateTempSubdirectory("ms-optional-title-").FullName;
        var previous = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, directory);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => new FakeChatClient("{}"));
                Converters.Assets = services.Assets;
                var window = new MainWindow();
                services.Dialogs = new DialogService(window);
                var main = new MainViewModel(services);
                window.DataContext = main;
                window.Show();
                try
                {
                    var machine = services.Machines.List().Single();
                    var manual = services.SixChapterManuals.Create(machine.Id, "真实对话框测试", "OPTIONAL-1").Manual;
                    main.OpenWorkbench(manual.Id);
                    var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
                    var chapter = workbench.ManualPreview.Single(item => item.Section.Title == "動作概述");
                    Assert.True(chapter.IsEmptyChapter);
                    var write = chapter.WriteCommand.ExecuteAsync(null);
                    var dialog = OpenDialog(window);
                    Assert.Equal("", Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>()).Text);
                    Click(dialog, "确定");
                    Assert.False(dialog.IsVisible);
                    await write;

                    Assert.IsType<ModuleEditorViewModel>(workbench.Editor);
                    var section = Assert.Single(workbench.ManualPreview, item => item.IsAdjusting);
                    Assert.True(section.Section.IsLead);
                    Assert.Equal("", section.Heading);
                    Assert.False(dialog.IsVisible);
                }
                finally
                {
                    foreach (var child in window.OwnedWindows.ToArray()) child.Close();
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
            Directory.Delete(directory, recursive: true);
        }
    }

    private static Window OpenDialog(Window owner)
    {
        Dispatcher.UIThread.RunJobs();
        return Assert.Single(owner.OwnedWindows);
    }

    private static void Click(Window dialog, string text)
    {
        var button = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), item => item.Content as string == text);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WithOwner(Func<Window, Task> run)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(async () =>
        {
            var owner = new Window { Width = 800, Height = 600 };
            owner.Show();
            try { await run(owner); }
            finally
            {
                foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
                owner.Close();
            }
            return true;
        }, CancellationToken.None);
    }
}
