using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using ManualStudio.AI;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Json;
using ManualStudio.Data;
using ManualStudio.Desktop;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class AuditRestoreSafetyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_is_blocked_for_background_ai_before_picking_or_after_confirmation(bool startDuringConfirmation)
    {
        var client = new DeferredChatClient();
        await WithWindow(async (services, main, dialogs, window) =>
        {
            services.Ai.SaveOptions(new AiOptions { Endpoint = "https://example.test/v1", Model = "restore-test" });
            var machine = services.Machines.List().Single();
            var manual = services.SixChapterManuals.Create(machine.Id, "后台校对手册", "RESTORE-AI").Manual;
            main.OpenWorkbench(manual.Id);
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            Task? review = null;
            async Task StartReview()
            {
                review = workbench.ReviewWithAiCommand.ExecuteAsync(null);
                await client.Started.Task;
            }
            if (!startDuringConfirmation) await StartReview();
            main.NavIndex = 5;
            Dispatcher.UIThread.RunJobs();
            dialogs.File = CreateInspectableBackup(services.Paths.Root);
            var restoreCalls = 0;
            main.Settings.RestoreData = _ => { restoreCalls++; throw new InvalidOperationException("真实恢复不允许执行"); };
            if (startDuringConfirmation)
                dialogs.ConfirmHandler = async () => { await StartReview(); return true; };

            try
            {
                await main.Settings.RestoreCommand.ExecuteAsync(null);

                Assert.Equal(0, restoreCalls);
                Assert.Equal(startDuringConfirmation ? 1 : 0, dialogs.PickerCalls);
                Assert.Equal(startDuringConfirmation ? 1 : 0, dialogs.ConfirmationCalls);
                Assert.Contains(dialogs.Messages, message => message.StartsWith("暂时无法恢复:"));
                Assert.False(main.IsRestoredDataExitPrepared);
                Assert.True(Assert.IsAssignableFrom<Control>(window.Content).IsEnabled);
                Assert.Equal(machine.Code, services.Machines.Get(machine.Id)!.Code);
                Assert.True(window.IsVisible);
            }
            finally
            {
                client.Complete();
                if (review is not null) await review;
            }
        }, client);
    }

    [Fact]
    public async Task A_failed_restore_keeps_the_window_editable_and_does_not_skip_normal_save_protection()
    {
        await WithWindow(async (services, main, dialogs, window) =>
        {
            main.NavIndex = 5;
            dialogs.File = CreateInspectableBackup(services.Paths.Root);
            var restoreCalls = 0;
            main.Settings.RestoreData = _ => { restoreCalls++; throw new InvalidDataException("测试备份被拒绝"); };
            await main.Settings.RestoreCommand.ExecuteAsync(null);

            Assert.Equal(1, restoreCalls);
            Assert.False(main.IsRestoredDataExitPrepared);
            Assert.True(Assert.IsAssignableFrom<Control>(window.Content).IsEnabled);
            Assert.Contains(dialogs.Messages, message => message.StartsWith("恢复失败:"));
            Assert.True(window.IsVisible);
            main.Settings.Author = "仍需保存的修改";
            dialogs.NextSave = SaveDecision.Cancel;
            window.Close();
            await window.CloseAttempt;
            Assert.True(window.IsVisible);
            Assert.True(main.Settings.HasUnsavedChanges);
        });
    }

    [Fact]
    public async Task Successful_restore_exit_disables_old_forms_and_never_auto_saves_the_old_manual()
    {
        await WithWindow(async (services, main, dialogs, window) =>
        {
            var machine = services.Machines.List().Single();
            var manual = services.SixChapterManuals.Create(machine.Id, "保存中的原手册", "RESTORE-EXIT").Manual;
            main.OpenWorkbench(manual.Id);
            var workbench = Assert.IsType<WorkbenchViewModel>(main.CurrentPage);
            workbench.ManualTitle = "不得写回恢复数据库的旧编辑";
            Assert.True(workbench.HasUnsavedChanges);

            // Simulate only the successful-restore notification; no database restore or process launch occurs.
            main.PrepareForRestoredDataExit();
            Assert.False(Assert.IsAssignableFrom<Control>(window.Content).IsEnabled);
            window.Close();
            await window.CloseAttempt;

            Assert.False(window.IsVisible);
            Assert.Equal(manual.Title, services.Manuals.Load(manual.Id)!.Title);
            Assert.True(workbench.HasUnsavedChanges);
            Assert.Equal(0, dialogs.SaveCalls);
        });
    }

    private static string CreateInspectableBackup(string directory)
    {
        var path = Path.Combine(directory, "inspect-only.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry("backup.json").Open()))
            writer.Write(ManualJson.Serialize(new BackupInfo(2, "test", DateTime.UtcNow, null, 0, 0, 0, 0, false)));
        // Inspect only requires this entry to exist. It is deliberately not a restorable database.
        zip.CreateEntry("manualstudio.db");
        return path;
    }

    private static async Task WithWindow(Func<AppServices, MainViewModel, RestoreDialogs, MainWindow, Task> run,
        IChatClient? client = null)
    {
        var data = Directory.CreateTempSubdirectory("ms-restore-safety-").FullName;
        var previous = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => client ?? new FakeChatClient("{}"));
                Converters.Assets = services.Assets;
                var dialogs = new RestoreDialogs();
                services.Dialogs = dialogs;
                var main = new MainViewModel(services);
                var window = new MainWindow { DataContext = main };
                window.Show();
                try { await run(services, main, dialogs, window); }
                finally { window.DataContext = null; window.Close(); }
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

    private sealed class RestoreDialogs : IDialogService
    {
        public string? File { get; set; }
        public Func<Task<bool>>? ConfirmHandler { get; set; }
        public SaveDecision NextSave { get; set; } = SaveDecision.Save;
        public int PickerCalls { get; private set; }
        public int ConfirmationCalls { get; private set; }
        public int SaveCalls { get; private set; }
        public List<string> Messages { get; } = [];
        public Task<string?> PickFileAsync(string title, string kind, IReadOnlyList<string> patterns)
        { PickerCalls++; return Task.FromResult(File); }
        public Task<bool> ConfirmAsync(string title, string message, string okText = "确定")
        { ConfirmationCalls++; return ConfirmHandler?.Invoke() ?? Task.FromResult(true); }
        public Task<SaveDecision> AskSaveAsync(string title, string message)
        { SaveCalls++; return Task.FromResult(NextSave); }
        public Task ShowMessageAsync(string title, string message)
        { Messages.Add(title + ":" + message); return Task.CompletedTask; }
        public Task<string?> PickImageAsync() => throw new NotSupportedException();
        public Task<string?> PickWordTemplateAsync() => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> PickFilesAsync(string title, string kind, IReadOnlyList<string> patterns) => throw new NotSupportedException();
        public Task<string?> SaveWordAsync(string suggestedName, string? startFolder) => throw new NotSupportedException();
        public Task<string?> SaveFileAsync(string title, string suggestedName, string kind, string extension, string? startFolder) => throw new NotSupportedException();
        public Task<string?> PickFolderAsync(string title, string? startFolder) => throw new NotSupportedException();
        public Task<FormResult?> AskAsync(string title, string? textLabel, string initialText = "", string? choiceLabel = null, IReadOnlyList<Choice>? choices = null) => throw new NotSupportedException();
        public Task<string?> EditTextAsync(string title, string? message, string text, bool readOnly = false) => throw new NotSupportedException();
        public Task ShowDiffAsync(string title, string legend, IReadOnlyList<DiffLine> lines) => throw new NotSupportedException();
        public Task<DraftDecision?> ReviewDraftAsync(string title, IReadOnlyList<Block> blocks, IReadOnlyList<string> warnings, bool canAppend) => throw new NotSupportedException();
        public void OpenWithShell(string path) => throw new NotSupportedException();
    }
}
