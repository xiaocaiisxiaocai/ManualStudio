using System.Text.Json;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Providers;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Automation.Contracts.Stages;
using ManualStudio.Automation.Contracts.Validation;
using ManualStudio.Automation.Runtime;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Automation;
using ManualStudio.Data.Knowledge;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ManualStudio.Tests;

public sealed class AutomationRuntimeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-runtime-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly TaskStore _tasks;
    private readonly WorkflowBlobStore _blobs;
    private readonly KnowledgeReleaseService _catalog;
    private readonly DraftBuildService _drafts;
    private readonly AutomationRuntime _runtime;

    public AutomationRuntimeTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _tasks = new TaskStore(_factory);
        _blobs = new WorkflowBlobStore(_paths);
        _catalog = new KnowledgeReleaseService(_factory, _blobs);
        _drafts = new DraftBuildService(_factory, _catalog);
        _runtime = new AutomationRuntime(_factory, _paths, _catalog, _drafts);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task One_run_reaches_awaiting_review_and_rerun_skips_verified_steps()
    {
        var (package, run) = await SeedTask();
        var first = await _runtime.RunAsync(package.Id, "worker-1");
        Assert.True(first.IsSuccess, first.Message);
        Assert.Equal(WorkPackageStatus.AwaitingReview, first.Value!.Summary.Status);
        Assert.Equal(8, first.Value.Steps.Count(s => s.Status == StepStatus.Succeeded));

        var second = await _runtime.RunAsync(package.Id, "worker-1");
        Assert.True(second.IsSuccess, second.Message);
        await using var db = _factory.Create();
        Assert.Equal(8, await db.StepExecutions.CountAsync(s => s.RunId == run.RunId));
        Assert.Equal(1, await db.DraftRevisions.CountAsync());
        Assert.Equal(1, await db.AutomationRuns.MaxAsync(r => r.FenceToken) >= 1 ? 1 : 0);
    }

    [Fact]
    public async Task Restart_after_crash_keeps_verified_steps_and_does_not_append_another_revision()
    {
        var (package, run) = await SeedTask();
        Assert.True((await _runtime.RunAsync(package.Id, "worker-1")).IsSuccess);
        await using (var db = _factory.Create())
        {
            await db.StepExecutions.Where(s => s.RunId == run.RunId && (s.StepKey == "Translate" || s.StepKey == "Validate"))
                .ExecuteDeleteAsync();
        }
        var resumed = await _runtime.RunAsync(package.Id, "worker-1");
        Assert.True(resumed.IsSuccess, resumed.Message);
        await using var check = _factory.Create();
        Assert.Equal(8, await check.StepExecutions.CountAsync(s => s.RunId == run.RunId));
        Assert.Equal(1, await check.DraftRevisions.CountAsync());
    }

    [Fact]
    public async Task Stale_fence_cannot_write_a_draft()
    {
        var (package, run) = await SeedTask();
        var service = new DraftBuildService(_factory, _catalog);
        var stale = await service.BuildAsync(package.Id, run.RunId, ["zh-TW"], expectedFenceToken: 99);
        Assert.False(stale.IsSuccess);
        Assert.Equal(AutomationErrorCodes.RunLeaseLost, stale.ErrorCode);
        await using var db = _factory.Create();
        Assert.Equal(0, await db.DraftRevisions.CountAsync());
    }

    [Fact]
    public void Hmi_proposal_validator_rejects_semantic_forgery_even_when_schema_passes()
    {
        var json = File.ReadAllText(Path.Combine(AutomationContractTests.TestRoot(), "docs",
            "ai-agent-implementation-handoff-v1", "examples", "hmi-proposal.valid.json"));
        var elementId = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var entryId = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var evidenceId = Guid.Parse("44444444-4444-4444-8444-444444444444");
        var context = new HmiValidationContext("a" + new string('a', 63), Guid.Parse("11111111-1111-4111-8111-111111111111"),
            new HashSet<Guid> { elementId }, new HashSet<Guid> { entryId }, new HashSet<Guid>(), new HashSet<Guid> { evidenceId },
            new Dictionary<Guid, string> { [entryId] = "已批准说明" });
        Assert.True(HmiProposalValidator.Validate(json, context).IsValid);

        var unknown = HmiProposalValidator.Validate(json.Replace(elementId.ToString(), Guid.NewGuid().ToString()), context);
        Assert.False(unknown.IsValid);
        Assert.Contains(unknown.Errors, e => e.Contains("白名单", StringComparison.Ordinal));

        var forged = json.Replace("\"proposedDescription\": null", "\"proposedDescription\": \"模型改写\"");
        var forgedResult = HmiProposalValidator.Validate(forged, context);
        Assert.False(forgedResult.IsValid);
        Assert.Contains(forgedResult.Errors, e => e.Contains("改变", StringComparison.Ordinal));

        Assert.False(HmiProposalValidator.Validate("", context).IsValid);
        Assert.False(HmiProposalValidator.Validate("{not json}", context).IsValid);
        var unknownVersion = json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2");
        Assert.False(HmiProposalValidator.Validate(unknownVersion, context).IsValid);
    }

    [Fact]
    public void Provider_policy_does_not_retry_auth_and_bounds_transient_retries()
    {
        Assert.False(ProviderRequestPolicy.Classify(ProviderFailureKind.Authentication, 1).Retry);
        Assert.False(ProviderRequestPolicy.Classify(ProviderFailureKind.InvalidRequest, 1).Retry);
        Assert.False(ProviderRequestPolicy.Classify(ProviderFailureKind.Refusal, 1).Retry);
        var limited = ProviderRequestPolicy.Classify(ProviderFailureKind.RateLimited, 1);
        Assert.True(limited.Retry);
        Assert.True(limited.Delay > TimeSpan.Zero);
        Assert.False(ProviderRequestPolicy.Classify(ProviderFailureKind.RateLimited, 3).Retry);
        Assert.False(ProviderRequestPolicy.ClassifyException(new OperationCanceledException(), 1).Retry);
        // A TaskCanceledException from an HTTP timeout is not a user cancellation: it is retried as transient.
        Assert.True(ProviderRequestPolicy.ClassifyException(new TaskCanceledException(), 1, callerCancelled: false).Retry);
        Assert.False(ProviderRequestPolicy.ClassifyException(new TaskCanceledException(), 1, callerCancelled: true).Retry);
    }

    [Fact]
    public async Task Framework_adapter_writes_checkpoints_and_rejects_incompatible_version()
    {
        var directory = Path.Combine(_root, "framework-checkpoints");
        using var adapter = new FrameworkWorkflowAdapter(directory);
        var definition = new WorkflowDefinition("spike", "v1", ["first", "second"], "p1");
        var scope = new RunScope(Guid.NewGuid(), Guid.NewGuid(), 1, 1, null, ActorContext.System("test"), "source");
        var started = await adapter.StartAsync(definition, scope, new InputSnapshot("h", "{\"x\":1}"));
        Assert.True(started.IsSuccess, started.Message);
        Assert.False(string.IsNullOrWhiteSpace(started.Value!.CheckpointId));

        var checkpoint = new CheckpointRef(scope.RunId, started.Value.SessionId, started.Value.CheckpointId!, "v1", "h");
        var incompatible = await adapter.ResumeAsync(checkpoint with { WorkflowVersion = "v2" }, scope);
        Assert.False(incompatible.IsSuccess);
        Assert.Equal(AutomationErrorCodes.RunCheckpointIncompatible, incompatible.ErrorCode);
    }

    private sealed class SpyAssistant : IWorkflowAssistant
    {
        public int DraftCalls { get; private set; }
        public int TranslateCalls { get; private set; }
        public List<DraftModuleRequest> Requests { get; } = [];
        public List<IReadOnlyList<string>> TranslationInputs { get; } = [];

        public Task<CommandResult<DraftedModule>> DraftModuleAsync(DraftModuleRequest request,
            CancellationToken ct = default)
        {
            DraftCalls++;
            Requests.Add(request);
            // A rewrite call must visibly apply the instruction, so the test can assert the draft changed accordingly.
            var text = string.IsNullOrWhiteSpace(request.Instruction)
                ? $"模型起草：{request.Title}【待確認】"
                : $"按「{request.Instruction}」改寫：{request.Title}";
            return Task.FromResult(CommandResult<DraftedModule>.Ok(new DraftedModule(
                [new ParagraphBlock { Text = text }], ["spec.txt"])));
        }

        public Task<CommandResult<int>> TranslateMissingAsync(IReadOnlyList<string> sourceTexts,
            IReadOnlyList<string> languages, CancellationToken ct = default)
        {
            TranslateCalls++;
            TranslationInputs.Add(sourceTexts);
            return Task.FromResult(CommandResult<int>.Ok(0));
        }
    }

    [Fact]
    public async Task Model_drafting_is_called_and_written_into_a_new_draft_revision()
    {
        var spy = new SpyAssistant();
        var runtime = new AutomationRuntime(_factory, _paths, _catalog, _drafts, null, spy);
        var (package, _) = await SeedTask(emptyModule: true);
        var result = await runtime.RunAsync(package.Id, "worker-1");
        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(1, spy.DraftCalls);
        await using var db = _factory.Create();
        Assert.Equal(2, await db.DraftRevisions.CountAsync());
        var head = await db.AutomationDrafts.AsNoTracking().SingleAsync();
        var loaded = (await _drafts.LoadAsync(head.CurrentRevisionId!.Value)).Value!;
        var draftedChange = Assert.Single(loaded.Changes, c => c.Kind == ChangeOperationKind.CreateLocalModule);
        Assert.Contains("模型起草", draftedChange.AfterPreview ?? "", StringComparison.Ordinal);
        Assert.Contains("待確認", draftedChange.AfterPreview ?? "", StringComparison.Ordinal);
        var step = await db.StepExecutions.AsNoTracking().SingleAsync(s => s.StepKey == "DraftContent");
        Assert.Contains("\"drafted\":1", step.OutputJson);
        Assert.True(await db.ReviewPackages.CountAsync() == 0);
    }

    [Fact]
    public async Task The_translator_receives_the_draft_body_not_library_modules()
    {
        var spy = new SpyAssistant();
        var runtime = new AutomationRuntime(_factory, _paths, _catalog, _drafts, null, spy);
        var (package, _) = await SeedTask(emptyModule: true, languages: ["zh-TW", "en"]);
        var result = await runtime.RunAsync(package.Id, "worker-1");
        Assert.True(result.IsSuccess, result.Message);

        // The AI-drafted sentence exists only in the draft revision; the library module was empty. N02 regressed when
        // the translation input was re-resolved from the database and the draft body never reached the translator.
        var inputs = spy.TranslationInputs.SelectMany(t => t).ToList();
        Assert.Equal(1, spy.TranslateCalls);
        Assert.Contains("模型起草：前言【待確認】", inputs);
        // The library text that never made it into the draft must not be translated either.
        Assert.DoesNotContain("這是前言。", inputs);
    }

    [Fact]
    public async Task A_rewrite_request_rewrites_the_selected_operation_with_the_instruction()
    {
        var spy = new SpyAssistant();
        var runtime = new AutomationRuntime(_factory, _paths, _catalog, _drafts, null, spy);
        var (package, _) = await SeedTask(emptyModule: true);
        // Task evidence whose display name the spy quotes, so the drafted change must link the real source revision.
        var sources = new SourceStore(_factory, _paths);
        Guid specRevision;
        await using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("任務規格 內容")))
        {
            var stored = await sources.StoreAsync(package.Id, "spec.txt", SourceRole.Spec, "text/plain", stream,
                SourcePrivacyClass.Normal, "{}", ActorContext.System("test"));
            Assert.True(stored.IsSuccess, stored.Message);
            specRevision = stored.Value!.SourceRevisionId;
        }
        var first = await runtime.RunAsync(package.Id, "worker-1");
        Assert.True(first.IsSuccess, first.Message);
        var head = (await _drafts.LoadLatestAsync(package.Id)).Value!;
        var change = Assert.Single(head.Changes, c => c.Kind == ChangeOperationKind.CreateLocalModule);
        Assert.Equal([specRevision], change.EvidenceIds);
        var nodeKey = Guid.Parse(JsonDocument.Parse(change.AfterPayloadJson).RootElement.GetProperty("NodeKey").GetString()!);

        const string instruction = "把前言改成升降說明";
        var requested = await _tasks.StartNextRunAsync(package.Id, instruction,
            new ActorContext(ActorKind.Human, "reviewer", "审核员"), [change.OperationId]);
        Assert.True(requested.IsSuccess, requested.Message);
        var second = await runtime.RunAsync(package.Id, "worker-1");
        Assert.True(second.IsSuccess, second.Message);

        // The instruction reached the model request and only the selected module was rewritten.
        Assert.Equal(2, spy.DraftCalls);
        var rewriteCall = Assert.Single(spy.Requests, r => !string.IsNullOrWhiteSpace(r.Instruction));
        Assert.Equal(instruction, rewriteCall.Instruction);
        Assert.Equal("前言", rewriteCall.Title);
        var rewritten = (await _drafts.LoadLatestAsync(package.Id)).Value!;
        Assert.NotEqual(head.Id, rewritten.Id);
        var node = FindNode(rewritten.Document.Roots, nodeKey);
        Assert.Equal($"按「{instruction}」改寫：前言", node.Content!.Blocks.OfType<ParagraphBlock>().Single().Text);
        // The rest of the document (template chapter) is untouched and the new change carries the evidence again.
        Assert.Contains(rewritten.Document.Roots, r => r.Title == "操作");
        var rewriteChange = Assert.Single(rewritten.Changes, c =>
            c.Kind == ChangeOperationKind.CreateLocalModule && c.OperationId != change.OperationId);
        Assert.Equal([specRevision], rewriteChange.EvidenceIds);
    }

    [Fact]
    public async Task A_cancelled_or_taken_over_run_cannot_write_late_model_results()
    {
        var runtime = new AutomationRuntime(_factory, _paths, _catalog, _drafts, null, new SpyAssistant());
        var (package, firstRun) = await SeedTask(emptyModule: true);
        var first = await runtime.RunAsync(package.Id, "worker-1");
        Assert.True(first.IsSuccess, first.Message);
        Guid headBefore;
        await using (var db = _factory.Create())
        {
            headBefore = (await db.AutomationDrafts.AsNoTracking().SingleAsync()).CurrentRevisionId!.Value;
        }
        var head = (await _drafts.LoadLatestAsync(package.Id)).Value!;
        var nodeKey = FindContentKey(head.Document.Roots);
        Assert.NotEqual(Guid.Empty, nodeKey);

        // Generation 1 is superseded by generation 2: the old run's model result must not land.
        var next = await _tasks.StartNextRunAsync(package.Id, "重写要求",
            new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        Assert.True(next.IsSuccess, next.Message);
        var staleScope = new RunScope(package.Id, firstRun.RunId, firstRun.RunGeneration, firstRun.FenceToken, null,
            ActorContext.System("worker-1"), null);
        var stale = await _drafts.ApplyDraftedContentAsync(package.Id,
            new Dictionary<Guid, IReadOnlyList<Block>> { [nodeKey] = [new ParagraphBlock { Text = "迟到的结果" }] },
            CancellationToken.None, staleScope);
        Assert.Equal(CommandStatus.Cancelled, stale.Status);

        // A cancel while the model call is in flight also keeps the draft untouched.
        var currentScope = new RunScope(package.Id, next.Value!.RunId, next.Value!.RunGeneration,
            next.Value!.FenceToken, null, ActorContext.System("worker-2"), null);
        var cancelled = await _tasks.CancelAsync(package.Id, "用户取消",
            new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        Assert.True(cancelled.IsSuccess, cancelled.Message);
        var late = await _drafts.ApplyDraftedContentAsync(package.Id,
            new Dictionary<Guid, IReadOnlyList<Block>> { [nodeKey] = [new ParagraphBlock { Text = "迟到的结果" }] },
            CancellationToken.None, currentScope);
        Assert.Equal(CommandStatus.Cancelled, late.Status);

        await using var check = _factory.Create();
        Assert.Equal(2, await check.DraftRevisions.CountAsync());
        Assert.Equal(headBefore, (await check.AutomationDrafts.AsNoTracking().SingleAsync()).CurrentRevisionId);
    }

    private static Guid FindContentKey(IReadOnlyList<DraftNodeDto> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Content is not null) return node.NodeKey;
            var child = FindContentKey(node.Children);
            if (child != Guid.Empty) return child;
        }
        return Guid.Empty;
    }

    [Fact]
    public async Task An_ai_created_module_can_be_rejected_back_to_empty()
    {
        var runtime = new AutomationRuntime(_factory, _paths, _catalog, _drafts, null, new SpyAssistant());
        var (package, _) = await SeedTask(emptyModule: true);
        var run = await runtime.RunAsync(package.Id, "worker-1");
        Assert.True(run.IsSuccess, run.Message);
        var head = (await _drafts.LoadLatestAsync(package.Id)).Value!;
        var change = Assert.Single(head.Changes, c => c.Kind == ChangeOperationKind.CreateLocalModule);
        var nodeKey = Guid.Parse(JsonDocument.Parse(change.AfterPayloadJson).RootElement.GetProperty("NodeKey").GetString()!);
        var operation = new ReviewOperationDto(change.OperationId, change.Kind, change.Title ?? "AI 起草",
            change.BeforePreview, change.AfterPreview, change.EvidenceIds, change.RiskCodes, change.ReviewRequirement,
            change.Status, nodeKey);

        var rejected = await _drafts.ApplyDecisionsAsync(head.Id, head.ContentHash, [operation],
            new Dictionary<Guid, ReviewDecisionItem>
            {
                [change.OperationId] = new(change.OperationId, ReviewDecisionAction.Reject, null, "不要 AI 内容"),
            });
        Assert.True(rejected.IsSuccess, rejected.Message);
        var node = FindNode(rejected.Value!.Document.Roots, nodeKey);
        Assert.NotNull(node.Content);
        Assert.Empty(node.Content!.Blocks);
        Assert.Equal(OperationReviewStatus.Rejected,
            rejected.Value.Changes.Single(c => c.Kind == ChangeOperationKind.CreateLocalModule).Status);
    }

    [Fact]
    public async Task An_ai_created_module_can_be_accepted_with_edited_text()
    {
        var runtime = new AutomationRuntime(_factory, _paths, _catalog, _drafts, null, new SpyAssistant());
        var (package, _) = await SeedTask(emptyModule: true);
        var run = await runtime.RunAsync(package.Id, "worker-1");
        Assert.True(run.IsSuccess, run.Message);
        var head = (await _drafts.LoadLatestAsync(package.Id)).Value!;
        var change = Assert.Single(head.Changes, c => c.Kind == ChangeOperationKind.CreateLocalModule);
        var nodeKey = Guid.Parse(JsonDocument.Parse(change.AfterPayloadJson).RootElement.GetProperty("NodeKey").GetString()!);
        var operation = new ReviewOperationDto(change.OperationId, change.Kind, change.Title ?? "AI 起草",
            change.BeforePreview, change.AfterPreview, change.EvidenceIds, change.RiskCodes, change.ReviewRequirement,
            change.Status, nodeKey);

        const string editedText = "人工確認後的文字";
        var applied = await _drafts.ApplyDecisionsAsync(head.Id, head.ContentHash, [operation],
            new Dictionary<Guid, ReviewDecisionItem>
            {
                [change.OperationId] = new(change.OperationId, ReviewDecisionAction.AcceptEdited, editedText, "现场修改"),
            });
        Assert.True(applied.IsSuccess, applied.Message);
        var node = FindNode(applied.Value!.Document.Roots, nodeKey);
        var blocks = node.Content!.Blocks.OfType<ParagraphBlock>().ToList();
        var paragraph = Assert.Single(blocks);
        Assert.Equal(editedText, paragraph.Text);
        Assert.Equal(OperationReviewStatus.AcceptedEdited,
            applied.Value.Changes.Single(c => c.Kind == ChangeOperationKind.CreateLocalModule).Status);
    }

    private static DraftNodeDto? FindNode(IReadOnlyList<DraftNodeDto> nodes, Guid nodeKey)
    {
        foreach (var node in nodes)
        {
            if (node.NodeKey == nodeKey) return node;
            var child = FindNode(node.Children, nodeKey);
            if (child is not null) return child;
        }
        return null;
    }

    [Fact]
    public async Task Without_an_assistant_the_missing_content_is_reported_not_faked()
    {
        var (package, _) = await SeedTask(emptyModule: true);
        var result = await _runtime.RunAsync(package.Id, "worker-1");
        Assert.False(result.IsSuccess);
        Assert.Equal(AutomationErrorCodes.EvidenceCoverageIncomplete, result.ErrorCode);
        await using var check = _factory.Create();
        var step = await check.StepExecutions.AsNoTracking().SingleAsync(s => s.StepKey == "DraftContent");
        Assert.Contains("Unavailable", step.OutputJson);
    }

    [Fact]
    public async Task Two_voltages_next_to_chinese_text_are_detected_and_park_the_task_for_input()
    {
        var (package, _) = await SeedTask();
        var sources = new SourceStore(_factory, _paths);
        await using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                         "主電源 AC220V電源規格\n控制電源 AC380V電源規格")))
        {
            var stored = await sources.StoreAsync(package.Id, "spec.txt", SourceRole.Spec, "text/plain", stream,
                SourcePrivacyClass.Normal, "{}", ActorContext.System("test"));
            Assert.True(stored.IsSuccess, stored.Message);
        }
        var result = await _runtime.RunAsync(package.Id, "worker-1");
        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(WorkPackageStatus.WaitingForInput, result.Value!.Summary.Status);
        await using var db = _factory.Create();
        Assert.Contains(await db.StepExecutions.AsNoTracking().ToListAsync(),
            s => s.StepKey == "ResolveProfile" && s.Status == nameof(StepStatus.WaitingForInput));
        Assert.Equal(0, await db.DraftRevisions.CountAsync());
    }

    [Fact]
    public async Task A_waiting_conflict_is_resolved_inline_and_the_run_resumes()
    {
        var (package, _) = await SeedTask();
        var sources = new SourceStore(_factory, _paths);
        await using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                         "主電源 AC220V電源規格\n控制電源 AC380V電源規格")))
        {
            await sources.StoreAsync(package.Id, "spec.txt", SourceRole.Spec, "text/plain", stream,
                SourcePrivacyClass.Normal, "{}", ActorContext.System("test"));
        }
        var first = await _runtime.RunAsync(package.Id, "worker-1");
        Assert.Equal(WorkPackageStatus.WaitingForInput, first.Value!.Summary.Status);
        var waiting = await _tasks.GetWaitingInputAsync(package.Id);
        Assert.True(waiting.IsSuccess, waiting.Message);
        Assert.Contains("电压", waiting.Value!);

        // The inline form records both voltages with distinct roles as human-verified facts.
        var recorded = await _tasks.AddVerifiedFactsAsync(package.Id,
        [
            new VerifiedFactInput("voltage", "AC220V", null, nameof(SemanticRole.MainsSupply)),
            new VerifiedFactInput("voltage", "AC380V", null, nameof(SemanticRole.ControlSupply)),
        ], ActorContext.System("test"));
        Assert.True(recorded.IsSuccess, recorded.Message);

        // Resuming starts the next generation without a rewrite request and reaches review.
        var resumed = await _tasks.StartNextRunAsync(package.Id, "", ActorContext.System("test"));
        Assert.True(resumed.IsSuccess, resumed.Message);
        var second = await _runtime.RunAsync(package.Id, "worker-1");
        Assert.True(second.IsSuccess, second.Message);
        Assert.Equal(WorkPackageStatus.AwaitingReview, second.Value!.Summary.Status);
    }

    [Fact]
    public async Task Source_coverage_gaps_are_listed_once_before_the_run()
    {
        var (package, _) = await SeedTask();
        var gaps = await _tasks.CheckSourceCoverageAsync(package.Id);
        Assert.True(gaps.IsSuccess, gaps.Message);
        Assert.Contains(gaps.Value!, g => g.Contains("说明章节", StringComparison.Ordinal));

        var sources = new SourceStore(_factory, _paths);
        await using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("升降行程 300mm 規格")))
        {
            await sources.StoreAsync(package.Id, "spec.txt", SourceRole.Spec, "text/plain", stream,
                SourcePrivacyClass.Normal, "{}", ActorContext.System("test"));
        }
        var after = await _tasks.CheckSourceCoverageAsync(package.Id);
        Assert.True(after.IsSuccess, after.Message);
        Assert.DoesNotContain(after.Value!, g => g.Contains("说明章节", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_fault_table_template_reports_a_missing_alarm_list()
    {
        await using (var db = _factory.Create())
        {
            db.Modules.Add(new Module
            {
                Key = "fault.test", Title = "故障处理", Type = ModuleType.FaultTable, Scope = ModuleScope.Builtin,
                Blocks = [],
            });
            db.Templates.Add(new ManualTemplate
            {
                Name = "故障模板",
                Nodes = [new TemplateNode
                {
                    Kind = NodeKind.Chapter, Title = "故障",
                    Children = [new TemplateNode { Kind = NodeKind.Module, ModuleKey = "fault.test" }],
                }],
            });
            db.Machines.Add(new Machine { Code = "FT-01", Name = "故障测试机" });
            await db.SaveChangesAsync();
        }
        int machineId, templateId;
        await using (var db = _factory.Create())
        {
            machineId = (await db.Machines.SingleAsync(m => m.Code == "FT-01")).Id;
            templateId = (await db.Templates.SingleAsync(t => t.Name == "故障模板")).Id;
        }
        var output = await _tasks.EnsureOutputRootAsync("输出", Path.Combine(_root, "exports-ft"));
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("故障测试", machineId, "{}",
            ["zh-TW"], templateId, output.Id, "{}"), ActorContext.System("test"));
        var gaps = await _tasks.CheckSourceCoverageAsync(created.Value!.Id);
        Assert.True(gaps.IsSuccess, gaps.Message);
        Assert.Contains(gaps.Value!, g => g.Contains("故障表", StringComparison.Ordinal));
    }

    [Fact]
    public void Adjacent_chinese_text_does_not_hide_a_voltage_claim()
    {
        var evidence = new List<EvidenceItem>
        {
            new(Guid.NewGuid(), null, null, null, "主電源 AC220V電源", null, null, "test", "1",
                FactKind.Specification, null, null, SemanticRole.Unknown, VerificationState.Unverified,
                DateTime.UtcNow, SourcePrivacyClass.Normal),
            new(Guid.NewGuid(), null, null, null, "控制電源 AC380V電源", null, null, "test", "1",
                FactKind.Specification, null, null, SemanticRole.Unknown, VerificationState.Unverified,
                DateTime.UtcNow, SourcePrivacyClass.Normal),
        };
        var claims = ClaimExtractor.Extract(evidence);
        var voltages = claims.Where(c => c.Field == "voltage").Select(c => c.Value).ToList();
        Assert.Contains("220", voltages);
        Assert.Contains("380", voltages);
    }

    [Fact]
    public void A_provider_profile_needs_the_capabilities_the_workflow_uses()
    {
        var now = DateTime.UtcNow;
        ProviderCapabilityProfileDto Profile(params (string Key, CapabilityEvidence Evidence)[] capabilities) =>
            new(Guid.NewGuid(), "Runtime", 1, new string('a', 64), "model-x", ProviderProtocol.ChatCompletions, [],
                "probe", capabilities.ToDictionary(c => c.Key, c => c.Evidence), now.AddDays(-1), "30d", null);
        static CapabilityEvidence Live() =>
            new(CapabilityStatus.Supported, CapabilityEvidenceKind.Live, "t", DateTime.UtcNow, "probe");

        // One unrelated Live capability is not enough.
        Assert.False(ProviderProfileRules.CanActivate(
            Profile((CapabilityKeys.Vision, Live())), now));
        Assert.True(ProviderProfileRules.CanActivate(
            Profile((CapabilityKeys.Text, Live()), (CapabilityKeys.JsonObject, Live())), now));
        Assert.False(ProviderProfileRules.CanActivate(
            Profile((CapabilityKeys.Text, Live()), (CapabilityKeys.JsonObject, CapabilityEvidence.Mock("m", "mock"))), now));
    }

    [Fact]
    public async Task Failed_profile_stage_ends_the_run_instead_of_preparing_review()
    {
        var (package, _) = await SeedTask("{\"facts\":");
        var result = await _runtime.RunAsync(package.Id, "worker-1");
        Assert.False(result.IsSuccess);
        await using var db = _factory.Create();
        var wp = await db.WorkPackages.AsNoTracking().SingleAsync();
        Assert.Equal(nameof(WorkPackageStatus.Failed), wp.Status);
        var steps = await db.StepExecutions.AsNoTracking().ToListAsync();
        Assert.Contains(steps, s => s.StepKey == "ResolveProfile" && s.Status == nameof(StepStatus.Failed));
        Assert.Equal(0, await db.DraftRevisions.CountAsync());
    }

    [Fact]
    public async Task Every_stage_produces_real_output_and_the_draft_head_is_persisted()
    {
        var (package, run) = await SeedTask();
        var result = await _runtime.RunAsync(package.Id, "worker-1");
        Assert.True(result.IsSuccess, result.Message);
        await using var db = _factory.Create();
        var wp = await db.WorkPackages.AsNoTracking().SingleAsync();
        var draft = await db.AutomationDrafts.AsNoTracking().SingleAsync();
        Assert.NotNull(draft.CurrentRevisionId);
        Assert.Equal(draft.CurrentRevisionId, wp.CurrentDraftRevisionId);

        var steps = await db.StepExecutions.AsNoTracking().Where(s => s.RunId == run.RunId).ToListAsync();
        foreach (var key in new[] { "ResolveProfile", "ResolveHmi", "DraftContent", "Translate" })
        {
            var step = steps.Single(s => s.StepKey == key);
            Assert.Equal(nameof(StepStatus.Succeeded), step.Status);
            Assert.False(string.IsNullOrWhiteSpace(step.OutputJson));
            // The old placeholder reported { step, ok = true } without doing any work.
            Assert.DoesNotContain("\"ok\":true", step.OutputJson);
        }
    }

    private async Task<(WorkPackageSummary Package, RunHandle Run)> SeedTask(string? targetSpec = null,
        bool emptyModule = false, IReadOnlyList<string>? languages = null)
    {
        await using (var db = _factory.Create())
        {
            db.Modules.Add(new Module
            {
                Key = "text.intro", Title = "前言", Type = ModuleType.Text, Scope = ModuleScope.Builtin,
                Blocks = emptyModule ? [] : [new ParagraphBlock { Text = "這是前言。" }],
            });
            db.Templates.Add(new ManualTemplate
            {
                Name = "运行时模板",
                Nodes = [new TemplateNode
                {
                    Kind = NodeKind.Chapter, Title = "操作",
                    Children = [new TemplateNode { Kind = NodeKind.Module, ModuleKey = "text.intro" }],
                }],
            });
            db.Machines.Add(new Machine { Code = "RT-01", Name = "运行时測試機" });
            await db.SaveChangesAsync();
        }
        int machineId, templateId;
        await using (var db = _factory.Create())
        {
            machineId = (await db.Machines.SingleAsync(m => m.Code == "RT-01")).Id;
            templateId = (await db.Templates.SingleAsync(t => t.Name == "运行时模板")).Id;
        }
        var output = await _tasks.EnsureOutputRootAsync("输出", Path.Combine(_root, "exports"));
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("运行时测试", machineId, targetSpec ?? "{}",
            languages ?? ["zh-TW"], templateId, output.Id, "{}"), ActorContext.System("test"));
        var started = await _tasks.StartFirstRunAsync(created.Value!.Id, created.Value.RowVersion, ActorContext.System("test"));
        return (created.Value, started.Value!);
    }
}
