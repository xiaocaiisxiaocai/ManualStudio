using Avalonia.Headless;
using ManualStudio.AI;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class AuditAiEditingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_AI_preserves_edits_made_while_waiting_and_only_fills_remaining_gaps(bool editScreen)
    {
        await InSession(async (services, client, main, manual) =>
        {
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            var pending = workbench.DraftDescriptionsWithAiCommand.ExecuteAsync(null);
            await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var section = workbench.ManualPreview.Single(s => editScreen
                ? s.Section.Blocks.OfType<ScreenBlock>().Any()
                : s.Section.Blocks.OfType<ParagraphBlock>().Any());
            await section.AdjustCommand.ExecuteAsync(null);
            var editor = Assert.IsType<ModuleEditorViewModel>(section.Editor);
            if (editScreen)
                editor.Blocks.OfType<ScreenBlockViewModel>().Single().Elements[0].Description = "人工新說明";
            else
                editor.Blocks.OfType<TextRunBlockViewModel>().Single().Markdown = "等待期間的新正文";
            client.Complete();
            await pending;

            var latest = services.Manuals.Render(services.Manuals.Load(manual.Id)!).Manual.AllSections().SelectMany(s => s.Blocks).ToList();
            var screen = Assert.Single(latest.OfType<ScreenBlock>());
            Assert.Equal(editScreen ? "人工新說明" : "開始運轉。【待確認】", screen.Elements[0].Description);
            Assert.Equal("停止運轉。【待確認】", screen.Elements[1].Description);
            Assert.Equal(editScreen ? "原正文" : "等待期間的新正文", Assert.Single(latest.OfType<ParagraphBlock>()).Text);
            Assert.False(workbench.HasPendingEdits);
        });
    }

    [Fact]
    public async Task Failed_intervening_save_keeps_editor_and_does_not_apply_AI()
    {
        await InSession(async (services, client, main, manual) =>
        {
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            var pending = workbench.DraftDescriptionsWithAiCommand.ExecuteAsync(null);
            await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var section = workbench.ManualPreview.Single(s => s.Section.Blocks.OfType<ParagraphBlock>().Any());
            await section.AdjustCommand.ExecuteAsync(null);
            var editor = Assert.IsType<ModuleEditorViewModel>(section.Editor);
            editor.Blocks.OfType<TextRunBlockViewModel>().Single().Markdown = "仍須保留的輸入";
            workbench.ManualTitle = ""; // invalid metadata makes the save fail before any application
            client.Complete();
            await pending;

            Assert.Same(editor, workbench.Editor);
            Assert.True(workbench.HasUnsavedChanges);
            Assert.Equal("仍須保留的輸入", editor.Blocks.OfType<TextRunBlockViewModel>().Single().Markdown);
            Assert.All(services.Hmi.Screens(services.Manuals.Load(manual.Id)!).Single().Block.Elements,
                element => Assert.Equal("", element.Description));
            Assert.Contains("未应用", workbench.Status);
        });
    }

    private static async Task InSession(Func<AppServices, DeferredClient, MainViewModel, Manual, Task> act)
    {
        var folder = Directory.CreateTempSubdirectory("audit-ai-edit-").FullName;
        var old = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, folder);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var client = new DeferredClient();
                var services = AppServices.Create(_ => client);
                services.Dialogs = new AutoDialogs(null!);
                services.Ai.SaveOptions(new AiOptions { Endpoint = "https://example.invalid/v1", Model = "fake" });
                var machine = services.Machines.List().First();
                var manual = services.SixChapterManuals.Create(machine.Id, "AI 編輯測試", "AUDIT").Manual;
                // Keep this fixture focused: only the two local modules can change during the request.
                manual.Nodes.Clear();
                services.Manuals.SaveStructure(manual);
                var text = services.Manuals.AddNewModule(manual, null, null, ModuleType.Text, "正文", "test");
                services.Manuals.SaveNodeContent(manual, text, "正文", [new ParagraphBlock { Text = "原正文" }], null, "test");
                var screen = services.Manuals.AddNewModule(manual, null, null, ModuleType.Screen, "畫面", "test");
                services.Manuals.SaveNodeContent(manual, screen, "畫面", [new ScreenBlock
                {
                    Elements = [new ScreenElement { Label = "開始" }, new ScreenElement { Label = "停止" }]
                }], null, "test");
                var main = new MainViewModel(services);
                main.OpenWorkbench(manual.Id);
                await act(services, client, main, manual);
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, old);
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, true);
        }
    }

    private sealed class DeferredClient : IChatClient
    {
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<ChatResponse> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Complete() => Reply.TrySetResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
            """{"labels":[{"label":"開始","description":"開始運轉。"},{"label":"停止","description":"停止運轉。"}]}""")));
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) { Started.TrySetResult(true); return Reply.Task; }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
