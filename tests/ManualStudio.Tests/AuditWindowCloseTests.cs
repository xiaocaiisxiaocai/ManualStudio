using Avalonia.Headless;
using Avalonia.Threading;
using ManualStudio.AI;
using ManualStudio.Core.Content;
using ManualStudio.Data;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class AuditWindowCloseTests
{
    [Theory]
    [InlineData(SaveDecision.Save, true)]
    [InlineData(SaveDecision.Discard, true)]
    [InlineData(SaveDecision.Cancel, false)]
    public async Task Closing_a_real_window_honours_save_discard_and_cancel(SaveDecision decision, bool closes)
    {
        await WithWindow(async (services, main, dialogs, window) =>
        {
            main.PageIndex = 1;
            var id = main.Machines.SelectedMachine!.Id;
            var previous = main.Machines.Name;
            main.Machines.Name = "关闭前修改的设备名称";
            dialogs.NextSave = decision;

            window.Close();
            await window.CloseAttempt;

            Assert.Equal(!closes, window.IsVisible);
            Assert.Equal(decision == SaveDecision.Save ? "关闭前修改的设备名称" : previous,
                services.Machines.Get(id)!.Name);
            Assert.Equal(decision == SaveDecision.Cancel, main.Machines.HasUnsavedChanges);
            Assert.Single(dialogs.Messages, message => message.StartsWith("未保存的修改:"));
        });
    }

    [Fact]
    public async Task Invalid_machine_parameters_keep_the_window_and_edits_open()
    {
        await WithWindow(async (services, main, dialogs, window) =>
        {
            main.PageIndex = 1;
            main.Machines.Variables.Add(new VariableRowViewModel("", "无法保存的参数值", ""));
            window.Close();
            await window.CloseAttempt;

            Assert.True(window.IsVisible);
            Assert.True(main.Machines.HasUnsavedChanges);
            Assert.Contains(dialogs.Messages, message => message.StartsWith("设备参数缺少名称:"));
            Assert.DoesNotContain("无法保存的参数值", services.Machines.Get(main.Machines.SelectedMachine!.Id)!.Variables.Values);
        });
    }

    [Fact]
    public async Task Workbench_text_and_manual_information_save_on_close_without_a_prompt()
    {
        await WithWindow(async (services, main, dialogs, window) =>
        {
            var machine = services.Machines.List().Single();
            var manual = services.SixChapterManuals.Create(machine.Id, "关闭前的手册", "CLOSE-001").Manual;
            main.OpenWorkbench(manual.Id);
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            var section = workbench.ManualPreview.First(item => item.IsShared && item.Section.Blocks.OfType<ParagraphBlock>().Any());
            await section.AdjustCommand.ExecuteAsync(null);
            var editor = Assert.IsType<ModuleEditorViewModel>(workbench.Editor);
            editor.Blocks.OfType<TextRunBlockViewModel>().First().Markdown += "\n\n关闭窗口时应保存的正文。";
            workbench.ManualTitle = "关闭后保存的手册";

            window.Close();
            await window.CloseAttempt;

            Assert.False(window.IsVisible);
            var saved = services.Manuals.Load(manual.Id)!;
            Assert.Equal("关闭后保存的手册", saved.Title);
            Assert.Contains(services.Manuals.Render(saved).Manual.AllSections().SelectMany(item => item.Blocks).SelectMany(block => block.Texts()),
                text => text.Contains("关闭窗口时应保存的正文。", StringComparison.Ordinal));
            Assert.DoesNotContain(dialogs.Messages, message => message.StartsWith("未保存的修改:"));
        });
    }

    [Fact]
    public async Task Repeated_close_requests_share_one_pending_prompt_and_can_be_retried()
    {
        await WithWindow(async (services, main, dialogs, window) =>
        {
            main.PageIndex = 1;
            main.Machines.Name += "未保存";
            var answer = new TaskCompletionSource<SaveDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            dialogs.AskSaveHandler = (_, _) => answer.Task;

            window.Close();
            var pending = window.CloseAttempt;
            window.Close();
            Assert.Same(pending, window.CloseAttempt);
            Assert.True(window.IsVisible);
            Assert.Single(dialogs.Messages, message => message.StartsWith("未保存的修改:"));

            answer.SetResult(SaveDecision.Cancel);
            await pending;
            Assert.True(window.IsVisible);
            dialogs.AskSaveHandler = null;
            dialogs.NextSave = SaveDecision.Discard;
            window.Close();
            await window.CloseAttempt;
            Assert.False(window.IsVisible);
            Assert.False(main.Machines.HasUnsavedChanges);
        });
    }

    [Fact]
    public async Task Closing_waits_for_a_real_pending_ai_command_even_after_leaving_its_manual()
    {
        var client = new DeferredChatClient();
        await WithWindow(async (services, main, dialogs, window) =>
        {
            services.Ai.SaveOptions(new AiOptions { Endpoint = "https://example.test/v1", Model = "close-test" });
            var machine = services.Machines.List().Single();
            var manual = services.SixChapterManuals.Create(machine.Id, "后台检查手册", "CLOSE-AI").Manual;
            main.OpenWorkbench(manual.Id);
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            var review = workbench.ReviewWithAiCommand.ExecuteAsync(null);
            await client.Started.Task;
            main.ShowManuals();

            window.Close();
            await window.CloseAttempt;
            Assert.True(window.IsVisible);
            Assert.True(main.HasRunningOperations);
            Assert.Contains(dialogs.Messages, message => message.StartsWith("操作尚未完成:"));

            client.Complete();
            await review;
            Assert.False(main.HasRunningOperations);
            window.Close();
            await window.CloseAttempt;
            Assert.False(window.IsVisible);
        }, client);
    }

    [Fact]
    public async Task Closing_without_visiting_settings_never_saves_an_uninitialised_settings_form()
    {
        await WithWindow(async (services, main, dialogs, window) =>
        {
            services.Ai.SaveOptions(new AiOptions { Endpoint = "https://example.test/v1", Model = "keep-this-model" });
            Assert.Empty(main.Settings.GlobalVariables);
            window.Close();
            await window.CloseAttempt;
            Assert.False(window.IsVisible);
            Assert.Empty(dialogs.Messages);
            Assert.Equal("keep-this-model", services.Ai.Options().Model);
        });
    }

    private static async Task WithWindow(Func<AppServices, MainViewModel, AutoDialogs, MainWindow, Task> run,
        IChatClient? client = null)
    {
        var data = Directory.CreateTempSubdirectory("ms-window-close-").FullName;
        var previous = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => client ?? new FakeChatClient("{}"));
                Converters.Assets = services.Assets;
                var window = new MainWindow();
                var dialogs = new AutoDialogs(new DialogService(window));
                services.Dialogs = dialogs;
                var main = new MainViewModel(services);
                window.DataContext = main;
                window.Show();
                try
                {
                    await run(services, main, dialogs, window);
                    Dispatcher.UIThread.RunJobs();
                }
                finally
                {
                    // Cleanup must not ask another question after a test intentionally cancelled closing.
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

    private sealed class DeferredChatClient : IChatClient
    {
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ChatResponse> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Complete() => _reply.TrySetResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"findings\":[]}")));
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(true);
            return _reply.Task.WaitAsync(cancellationToken);
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() => Complete();
    }
}
