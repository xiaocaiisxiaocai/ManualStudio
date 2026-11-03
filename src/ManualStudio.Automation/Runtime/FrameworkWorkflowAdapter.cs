using System.Collections.Concurrent;
using System.Text.Json;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace ManualStudio.Automation.Runtime;

/// <summary>
/// Wraps the verified Agent Framework workflow/checkpoint API. Business state remains in the application's own
/// step ledger; this adapter only proves the framework boundary and durable checkpoint round-trip.
/// A checkpoint from another workflow version is rejected instead of forced into a new definition.
/// The workflow definition is persisted next to the checkpoints, so a resume in a new process rebuilds the same graph
/// instead of depending on an in-memory session dictionary, and cancellation really cancels the running execution.
/// </summary>
public sealed class FrameworkWorkflowAdapter(string checkpointDirectory) : IWorkflowEngineAdapter, IDisposable
{
    // No open file handles are kept between calls: the checkpoint store is opened per execution and disposed right after,
    // so the data directory can be moved or deleted while the app is running.
    private sealed record Session(Workflow Workflow, WorkflowDefinition Definition, CancellationTokenSource Cancellation);

    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();

    public async Task<CommandResult<WorkflowHandle>> StartAsync(WorkflowDefinition definition, RunScope scope,
        InputSnapshot input, CancellationToken ct = default)
    {
        if (definition.StepKeys.Count == 0)
            return CommandResult<WorkflowHandle>.Rejected(AutomationErrorCodes.SourceInvalid, "工作流没有步骤。");
        var sessionId = scope.RunId.ToString("N");
        var directory = SessionDirectory(scope.RunId);
        Directory.CreateDirectory(directory);
        var workflow = BuildWorkflow(definition);
        var cancellation = new CancellationTokenSource();
        _sessions[scope.RunId] = new Session(workflow, definition, cancellation);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellation.Token);
        await PersistDefinitionAsync(directory, definition, ct);
        using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
        var manager = CheckpointManager.CreateJson(store);
        string? checkpointId = null;
        try
        {
            await using var run = await InProcessExecution.RunStreamingAsync(workflow, input.Json, manager, sessionId,
                linked.Token);
            await foreach (var evt in run.WatchStreamAsync(linked.Token))
            {
                if (evt is WorkflowErrorEvent error) throw error.Exception!;
            }
            var latest = await manager.GetLatestCheckpointAsync(sessionId, linked.Token);
            checkpointId = latest?.CheckpointId;
        }
        catch (OperationCanceledException)
        {
            return CommandResult<WorkflowHandle>.Cancelled("工作流启动已取消。");
        }
        return CommandResult<WorkflowHandle>.Ok(new WorkflowHandle(scope.RunId, sessionId,
            definition.Version, checkpointId));
    }

    public async Task<CommandResult<WorkflowHandle>> ResumeAsync(CheckpointRef checkpoint, RunScope scope,
        CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(scope.RunId, out var session))
        {
            // A new process has no in-memory session: rebuild the graph from the persisted definition.
            var definition = await LoadDefinitionAsync(SessionDirectory(scope.RunId), ct);
            if (definition is null)
                return CommandResult<WorkflowHandle>.Rejected(AutomationErrorCodes.RunCheckpointIncompatible,
                    "找不到该运行的工作流定义文件；保留业务产物并建立新谱系。");
            session = new Session(BuildWorkflow(definition), definition, new CancellationTokenSource());
            _sessions[scope.RunId] = session;
        }
        if (session.Definition.Version != checkpoint.WorkflowVersion)
        {
            return CommandResult<WorkflowHandle>.Rejected(AutomationErrorCodes.RunCheckpointIncompatible,
                "checkpoint 来自不兼容的工作流版本，拒绝恢复。");
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Cancellation.Token);
        using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(SessionDirectory(scope.RunId)));
        var manager = CheckpointManager.CreateJson(store);
        try
        {
            var info = new CheckpointInfo(checkpoint.SessionId, checkpoint.CheckpointId);
            await using var run = await InProcessExecution.ResumeStreamingAsync(session.Workflow, info, manager,
                linked.Token);
            await foreach (var evt in run.WatchStreamAsync(linked.Token))
            {
                if (evt is WorkflowErrorEvent error) throw error.Exception!;
            }
        }
        catch (OperationCanceledException)
        {
            return CommandResult<WorkflowHandle>.Cancelled("工作流恢复已取消。");
        }
        return CommandResult<WorkflowHandle>.Ok(new WorkflowHandle(scope.RunId, checkpoint.SessionId,
            checkpoint.WorkflowVersion, checkpoint.CheckpointId));
    }

    /// <summary>Really stops an execution owned by this process; a run owned by another process is reported, not faked.</summary>
    public Task<CommandResult> CancelAsync(RunScope scope, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(scope.RunId, out var session) || session.Cancellation.IsCancellationRequested)
            return Task.FromResult(CommandResult.Rejected(AutomationErrorCodes.RunCheckpointIncompatible,
                "该运行不在此进程中执行，未执行任何停止操作。"));
        session.Cancellation.Cancel();
        return Task.FromResult(CommandResult.Ok());
    }

    public void Dispose()
    {
        foreach (var session in _sessions.Values) session.Cancellation.Dispose();
        _sessions.Clear();
    }

    private string SessionDirectory(Guid runId) => Path.Combine(checkpointDirectory, runId.ToString("N"));

    private static async Task PersistDefinitionAsync(string directory, WorkflowDefinition definition,
        CancellationToken ct)
    {
        var path = Path.Combine(directory, "definition.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(definition), ct);
    }

    private static async Task<WorkflowDefinition?> LoadDefinitionAsync(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, "definition.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<WorkflowDefinition>(await File.ReadAllTextAsync(path, ct));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Workflow BuildWorkflow(WorkflowDefinition definition)
    {
        var executors = definition.StepKeys.Select(key =>
            new FunctionExecutor<string, string>(key, (input, _, _) =>
                ValueTask.FromResult(CanonicalJson.Hash(new { key, input })))).ToList();
        var builder = new WorkflowBuilder(executors[0].BindExecutor());
        for (var i = 1; i < executors.Count; i++)
            builder.AddEdge(executors[i - 1], executors[i]);
        builder.WithOutputFrom(executors[^1]);
        return builder.Build(true);
    }
}
