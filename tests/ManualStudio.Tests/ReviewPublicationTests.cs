using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Publication;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Automation;
using ManualStudio.Data.Knowledge;
using ManualStudio.Data.Publication;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ManualStudio.Tests;

public sealed class ReviewPublicationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-publish-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly TaskStore _tasks;
    private readonly WorkflowBlobStore _blobs;
    private readonly KnowledgeReleaseService _catalog;
    private readonly DraftBuildService _drafts;
    private readonly ReviewPublicationService _review;
    private readonly OutputRoot _output;

    public ReviewPublicationTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _tasks = new TaskStore(_factory);
        _blobs = new WorkflowBlobStore(_paths);
        _catalog = new KnowledgeReleaseService(_factory, _blobs);
        _drafts = new DraftBuildService(_factory, _catalog);
        _review = new ReviewPublicationService(_factory, _paths, _blobs, _drafts);
        _output = _tasks.EnsureOutputRootAsync("输出", Path.Combine(_root, "output")).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Visual_check_is_required_before_approval_and_approved_bytes_are_the_delivered_bytes()
    {
        var (package, run) = await SeedTaskAndDraft();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName));
        Assert.True(prepared.IsSuccess, prepared.Message);
        var pkg = prepared.Value!;
        Assert.False(pkg.VisualQaAvailable);
        var artifact = Assert.Single(pkg.Artifacts);
        Assert.True(File.Exists(Path.Combine(_paths.Root, artifact.StagedRelativePath.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Equal(artifact.BlobHash,
            ByteHash.Sha256File(Path.Combine(_paths.Root, artifact.StagedRelativePath.Replace('/', Path.DirectorySeparatorChar))));

        var noVisual = await _review.ApproveAndPublishAsync(new HostApprovalCommand(pkg.Id, pkg.PackageHash,
            draft.Id, [], pkg.QaManifestHash!, pkg.PublicationPlanHash, pkg.PreparedArtifactManifestHash),
            Human());
        Assert.False(noVisual.IsSuccess);
        Assert.Equal(AutomationErrorCodes.ReviewBlocked, noVisual.ErrorCode);

        var attested = await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            pkg.Id, pkg.PackageHash, [artifact.BlobHash], "Word", "逐页检查长表、图片和页眉。"), Human());
        Assert.True(attested.IsSuccess, attested.Message);
        var current = attested.Value!;
        Assert.True(current.VisualQaAvailable);
        Assert.NotEqual(pkg.PackageHash, current.PackageHash);

        var approved = await _review.ApproveAndPublishAsync(new HostApprovalCommand(current.Id, current.PackageHash,
            draft.Id, [], current.QaManifestHash!, current.PublicationPlanHash, current.PreparedArtifactManifestHash),
            Human());
        Assert.True(approved.IsSuccess, approved.Message);
        Assert.Equal(PublicationAttemptStatus.Completed, approved.Value!.Attempt.Status);

        var latest = await _review.GetLatestPublicationAttemptAsync(current.Id);
        Assert.True(latest.IsSuccess, latest.Message);
        Assert.Equal(approved.Value.Attempt.Id, latest.Value!.Id);
        Assert.Equal(PublicationAttemptStatus.Completed, latest.Value.Status);

        var finalPath = Path.Combine(_output.AuthorizedPath,
            approved.Value.Attempt.Artifacts.Single().FinalRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(finalPath));
        Assert.Equal(artifact.BlobHash, ByteHash.Sha256File(finalPath));

        await using var db = _factory.Create();
        Assert.Equal(1, await db.Manuals.CountAsync());
        Assert.Equal(1, await db.Snapshots.CountAsync());
        Assert.Contains("正式版", (await db.Snapshots.SingleAsync()).Note);
        Assert.Equal(1, await db.PublicationSnapshotLinks.CountAsync());

        var again = await _review.ApproveAndPublishAsync(new HostApprovalCommand(current.Id, current.PackageHash,
            draft.Id, [], current.QaManifestHash!, current.PublicationPlanHash, current.PreparedArtifactManifestHash),
            Human());
        Assert.True(again.IsSuccess);
        Assert.Equal(approved.Value.Attempt.Id, again.Value!.Attempt.Id);
        await using var check = _factory.Create();
        Assert.Equal(1, await check.Manuals.CountAsync());
        Assert.Equal(1, await check.Snapshots.CountAsync());
        Assert.Equal(1, await check.PublicationAttempts.CountAsync());
    }

    [Fact]
    public async Task Tampered_review_artifact_is_rejected_and_creates_no_visible_publication()
    {
        var (package, run) = await SeedTaskAndDraft();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var artifact = prepared.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            prepared.Id, prepared.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;
        var staged = Path.Combine(_paths.Root, artifact.StagedRelativePath.Replace('/', Path.DirectorySeparatorChar));
        await using (var stream = new FileStream(staged, FileMode.Append, FileAccess.Write)) stream.WriteByte(1);

        var result = await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            draft.Id, [], attested.QaManifestHash!, attested.PublicationPlanHash, attested.PreparedArtifactManifestHash),
            Human());
        Assert.False(result.IsSuccess);
        Assert.Equal(AutomationErrorCodes.PublicationArtifactMismatch, result.ErrorCode);
        await using var db = _factory.Create();
        Assert.Equal(0, await db.PublicationAttempts.CountAsync());
        Assert.Equal(0, await db.Manuals.CountAsync());
    }

    [Fact]
    public async Task Recovery_completes_file_moves_from_the_ledger_without_rerunning_ai()
    {
        var (package, run) = await SeedTaskAndDraft();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var artifact = prepared.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            prepared.Id, prepared.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;
        var approved = (await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            draft.Id, [], attested.QaManifestHash!, attested.PublicationPlanHash, attested.PreparedArtifactManifestHash),
            Human())).Value!;
        var finalPath = Path.Combine(_output.AuthorizedPath,
            approved.Attempt.Artifacts.Single().FinalRelativePath.Replace('/', Path.DirectorySeparatorChar));

        // Simulate a crash after DB commit and after this file was copied but before the ledger was updated.
        await using (var db = _factory.Create())
        {
            var attempt = await db.PublicationAttempts.SingleAsync();
            attempt.Status = nameof(PublicationAttemptStatus.RecoveryRequired);
            attempt.CompletedAtUtc = null;
            attempt.LastError = "simulated crash";
            await db.PublicationArtifacts.ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, nameof(PublicationArtifactState.Planned)));
            await db.SaveChangesAsync();
        }
        File.Delete(finalPath);

        var status = await _review.GetPublicationStatusAsync(approved.Attempt.Id);
        var reconciled = await _review.ReconcilePublicationAsync(approved.Attempt.Id, status.Value!.Status == PublicationAttemptStatus.RecoveryRequired
            ? (await AttemptVersion(approved.Attempt.Id)) : (await AttemptVersion(approved.Attempt.Id)));
        Assert.True(reconciled.IsSuccess, reconciled.Message);
        Assert.Equal(PublicationAttemptStatus.Completed, reconciled.Value!.Status);
        Assert.True(File.Exists(finalPath));
        Assert.Equal(artifact.BlobHash, ByteHash.Sha256File(finalPath));
        await using var check = _factory.Create();
        Assert.Equal(1, await check.Snapshots.CountAsync());
    }

    [Fact]
    public async Task Existing_target_file_with_different_bytes_is_not_overwritten()
    {
        var (package, run) = await SeedTaskAndDraft();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var artifact = prepared.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            prepared.Id, prepared.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;
        var planJson = await _blobs.ReadJsonAsync("review-plan",
            (await PlanBlobHash(prepared.Id)), default);
        var plan = JsonSerializer.Deserialize<PublicationPlanDto>(planJson!)!;
        var final = Path.Combine(_output.AuthorizedPath, plan.Entries[0].FinalRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        await File.WriteAllTextAsync(final, "competitor");

        var result = await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            draft.Id, [], attested.QaManifestHash!, attested.PublicationPlanHash, attested.PreparedArtifactManifestHash),
            Human());
        Assert.False(result.IsSuccess);
        Assert.Equal(AutomationErrorCodes.PublicationPathConflict, result.ErrorCode);
        Assert.Equal("competitor", await File.ReadAllTextAsync(final));
    }

    [Fact]
    public async Task Rejected_description_is_reverted_and_blocks_publication_until_the_content_is_fixed()
    {
        var (package, run) = await SeedScreenTask();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var filled = draft.Changes.Single(c => c.Kind == ChangeOperationKind.FillElementDescription);
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var artifact = prepared.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            prepared.Id, prepared.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;
        var operation = attested.Operations.Single(o => o.OperationId == filled.OperationId);

        // A person rejects the auto-filled explanation; the recorded decision alone must not publish the old bytes.
        var rejected = await _review.ReviewOperationsAsync(new ReviewDecisionRequest(attested.Id, attested.PackageHash,
            [new ReviewDecisionItem(operation.OperationId, ReviewDecisionAction.Reject, null, "与现场不符")], "测试"), Human());
        Assert.True(rejected.IsSuccess, rejected.Message);
        var blocked = await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            draft.Id, [], attested.QaManifestHash!, attested.PublicationPlanHash, attested.PreparedArtifactManifestHash),
            Human());
        Assert.False(blocked.IsSuccess);
        Assert.Equal(AutomationErrorCodes.ReviewBlocked, blocked.ErrorCode);

        // Applying the decision rebuilds a revision without the rejected text; the manual is now incomplete, so publishing
        // the rebuilt package is still refused until the content is fixed — the rejection never silently disappears.
        var rebuilt = await _review.ApplyDecisionsAsync(attested.Id, attested.PackageHash, Human());
        Assert.True(rebuilt.IsSuccess, rebuilt.Message);
        Assert.NotEqual(attested.Id, rebuilt.Value!.Id);
        Assert.NotEqual(attested.PackageHash, rebuilt.Value.PackageHash);
        var reloaded = (await _drafts.LoadAsync(rebuilt.Value.DraftRevisionId)).Value!;
        var element = reloaded.Document.Roots.Single().Children.Single().Content!.Blocks.OfType<ScreenBlock>()
            .Single().Elements.Single();
        Assert.Equal("", element.Description);
        Assert.DoesNotContain(reloaded.Changes, c => c.Kind == ChangeOperationKind.FillElementDescription);

        var newArtifact = rebuilt.Value.Artifacts.Single();
        var newAttested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            rebuilt.Value.Id, rebuilt.Value.PackageHash, [newArtifact.BlobHash], "Word", "重建后已检查"), Human())).Value!;
        var stillBlocked = await _review.ApproveAndPublishAsync(new HostApprovalCommand(newAttested.Id, newAttested.PackageHash,
            newAttested.DraftRevisionId, [], newAttested.QaManifestHash!, newAttested.PublicationPlanHash,
            newAttested.PreparedArtifactManifestHash), Human());
        Assert.False(stillBlocked.IsSuccess);
        Assert.Equal(AutomationErrorCodes.ReviewBlocked, stillBlocked.ErrorCode);
        await using var db = _factory.Create();
        Assert.Equal(0, await db.PublicationAttempts.CountAsync());
    }

    [Fact]
    public async Task Edited_description_replaces_the_proposal_and_is_the_delivered_word()
    {
        var (package, run) = await SeedScreenTask();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var filled = draft.Changes.Single(c => c.Kind == ChangeOperationKind.FillElementDescription);
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var artifact = prepared.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            prepared.Id, prepared.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;
        var operation = attested.Operations.Single(o => o.OperationId == filled.OperationId);

        var edited = await _review.ReviewOperationsAsync(new ReviewDecisionRequest(attested.Id, attested.PackageHash,
            [new ReviewDecisionItem(operation.OperationId, ReviewDecisionAction.AcceptEdited,
                "現場確認：按此鍵使右列橫移伺服前進。", "现场已确认")], "测试"), Human());
        Assert.True(edited.IsSuccess, edited.Message);

        var rebuilt = await _review.ApplyDecisionsAsync(attested.Id, attested.PackageHash, Human());
        Assert.True(rebuilt.IsSuccess, rebuilt.Message);
        var reloaded = (await _drafts.LoadAsync(rebuilt.Value!.DraftRevisionId)).Value!;
        var element = reloaded.Document.Roots.Single().Children.Single().Content!.Blocks.OfType<ScreenBlock>()
            .Single().Elements.Single();
        Assert.Equal("現場確認：按此鍵使右列橫移伺服前進。", element.Description);
        var carried = Assert.Single(rebuilt.Value.Operations);
        Assert.Equal(OperationReviewStatus.AcceptedEdited, carried.Status);

        var newArtifact = rebuilt.Value.Artifacts.Single();
        var newAttested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            rebuilt.Value.Id, rebuilt.Value.PackageHash, [newArtifact.BlobHash], "Word", "重建后已检查"), Human())).Value!;
        var approved = await _review.ApproveAndPublishAsync(new HostApprovalCommand(newAttested.Id, newAttested.PackageHash,
            newAttested.DraftRevisionId, [carried.OperationId], newAttested.QaManifestHash!,
            newAttested.PublicationPlanHash, newAttested.PreparedArtifactManifestHash), Human());
        Assert.True(approved.IsSuccess, approved.Message);
        var final = Path.Combine(_output.AuthorizedPath,
            approved.Value!.Attempt.Artifacts.Single().FinalRelativePath.Replace('/', Path.DirectorySeparatorChar));
        using var document = WordprocessingDocument.Open(final, false);
        var text = document.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.Contains("現場確認：按此鍵使右列橫移伺服前進。", text);
        Assert.DoesNotContain("按此鍵可使右列橫移伺服寸動前進", text);
        await using var db = _factory.Create();
        var snapshot = await db.Snapshots.SingleAsync();
        Assert.Contains("現場確認", snapshot.Content);
        Assert.DoesNotContain("寸動前進", snapshot.Content);
    }

    [Fact]
    public async Task Filling_a_variable_after_prepare_does_not_unlock_the_old_word()
    {
        var (package, run) = await SeedVariableTask();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var artifact = prepared.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            prepared.Id, prepared.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;

        // The machine variable is supplied afterwards, but the prepared DOCX still contains 【待填：…】.
        new SettingsService(_factory).Set("var.MISSING_VARIABLE", "0.5");
        var approved = await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            draft.Id, [], attested.QaManifestHash!, attested.PublicationPlanHash, attested.PreparedArtifactManifestHash),
            Human());
        Assert.False(approved.IsSuccess);
        Assert.Equal(AutomationErrorCodes.DraftStale, approved.ErrorCode);
        await using var db = _factory.Create();
        Assert.Equal(0, await db.PublicationAttempts.CountAsync());
    }

    [Fact]
    public async Task Adding_a_source_after_the_draft_stales_the_prepared_package()
    {
        var (package, run) = await SeedTaskAndDraft();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var artifact = prepared.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            prepared.Id, prepared.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;

        var sources = new SourceStore(_factory, _paths);
        await using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("新增規格 AC110V")))
        {
            var stored = await sources.StoreAsync(package.Id, "late-spec.txt", SourceRole.Spec, "text/plain",
                stream, SourcePrivacyClass.Normal, "{}", Human());
            Assert.True(stored.IsSuccess, stored.Message);
        }
        await using (var db = _factory.Create())
        {
            var row = await db.WorkPackages.AsNoTracking().SingleAsync();
            Assert.NotEqual(draft.SourceSetHash, row.SourceSetHash);
            Assert.Equal(nameof(ReviewPackageStatus.Stale),
                (await db.ReviewPackages.AsNoTracking().SingleAsync(p => p.Id == prepared.Id)).Status);
        }

        var approved = await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            draft.Id, [], attested.QaManifestHash!, attested.PublicationPlanHash, attested.PreparedArtifactManifestHash),
            Human());
        Assert.False(approved.IsSuccess);
        Assert.Equal(AutomationErrorCodes.DraftStale, approved.ErrorCode);
    }

    [Fact]
    public async Task Low_risk_reject_reports_that_a_decision_must_be_applied()
    {
        var (package, run) = await SeedScreenTask();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var operation = prepared.Operations.Single(o => o.Kind == ChangeOperationKind.FillElementDescription);
        Assert.True(operation.CanBatchAccept);
        var before = (await _review.GetReviewPackageAsync(prepared.Id)).Value!;
        Assert.False(before.HasUnappliedDecisions);

        var rejected = await _review.ReviewOperationsAsync(new ReviewDecisionRequest(prepared.Id, prepared.PackageHash,
            [new ReviewDecisionItem(operation.OperationId, ReviewDecisionAction.Reject, null, "低风险但内容不符")], null), Human());
        Assert.True(rejected.IsSuccess, rejected.Message);

        // The apply button must be driven by this flag, not by the absence of high-risk items.
        var after = (await _review.GetReviewPackageAsync(prepared.Id)).Value!;
        Assert.True(after.HasUnappliedDecisions);
        Assert.Contains(after.ApprovalBlockers, b => b.Contains("应用", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Requesting_a_rewrite_starts_the_next_generation_instead_of_parking_the_task()
    {
        var (package, run) = await SeedTaskAndDraft();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        // The task is parked at review when a rewrite is requested; that is the state the command must handle.
        await using (var statusDb = _factory.Create())
        {
            var wp = await statusDb.WorkPackages.SingleAsync();
            wp.Status = nameof(WorkPackageStatus.AwaitingReview);
            await statusDb.SaveChangesAsync();
        }

        var requested = await _review.RequestRevisionAsync(new RequestRevisionCommand(prepared.Id,
            [], "請補上安全注意事項"), Human());
        Assert.True(requested.IsSuccess, requested.Message);
        Assert.Equal(run.RunGeneration + 1, requested.Value!.RunGeneration);
        await using var db = _factory.Create();
        var row = await db.WorkPackages.AsNoTracking().SingleAsync();
        Assert.Equal(nameof(WorkPackageStatus.Running), row.Status);
        Assert.Equal(requested.Value.RunId, row.CurrentRunId);
        Assert.Equal(nameof(ReviewPackageStatus.Stale),
            (await db.ReviewPackages.AsNoTracking().SingleAsync(p => p.Id == prepared.Id)).Status);
    }

    [Fact]
    public async Task Missing_variable_blocks_formal_publication_even_with_no_review_operation()
    {
        var (package, run) = await SeedVariableTask();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName));
        Assert.True(prepared.IsSuccess, prepared.Message);
        var pkg = prepared.Value!;
        Assert.Empty(pkg.Operations);
        var artifact = pkg.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            pkg.Id, pkg.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;

        var approved = await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            draft.Id, [], attested.QaManifestHash!, attested.PublicationPlanHash, attested.PreparedArtifactManifestHash),
            Human());
        Assert.False(approved.IsSuccess);
        Assert.Equal(AutomationErrorCodes.ReviewBlocked, approved.ErrorCode);
        await using var db = _factory.Create();
        Assert.Equal(0, await db.PublicationAttempts.CountAsync());
        Assert.Equal(0, await db.Manuals.CountAsync());
    }

    [Fact]
    public async Task Changing_an_existing_machine_variable_stales_the_prepared_package()
    {
        // Unlike the missing-variable case, the variable has a value at prepare time; N05 regressed because the
        // export hash only covered global variables, so a changed machine parameter published the old value.
        await using (var db = _factory.Create())
        {
            db.Modules.Add(new Module
            {
                Key = "text.machine-var", Title = "变数", Type = ModuleType.Text, Scope = ModuleScope.Builtin,
                Blocks = [new ParagraphBlock { Text = "壓力為 {MACHINE_PRESSURE} MPa。" }],
            });
            db.Templates.Add(new ManualTemplate
            {
                Name = "机型变数模板",
                Nodes = [new TemplateNode { Kind = NodeKind.Chapter, Title = "操作",
                    Children = [new TemplateNode { Kind = NodeKind.Module, ModuleKey = "text.machine-var" }] }],
            });
            db.Machines.Add(new Machine { Code = "MVR-01", Name = "机型变数测试机",
                Variables = new Dictionary<string, string> { ["MACHINE_PRESSURE"] = "0.5" } });
            await db.SaveChangesAsync();
        }
        int machineId, templateId;
        await using (var db = _factory.Create())
        {
            machineId = (await db.Machines.SingleAsync(m => m.Code == "MVR-01")).Id;
            templateId = (await db.Templates.SingleAsync(t => t.Name == "机型变数模板")).Id;
        }
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("机型变数测试", machineId,
            "{\"manualNo\":\"MVR-01-001\"}", ["zh-TW"], templateId, _output.Id, "{}"), ActorContext.System("test"));
        var run = await _tasks.StartFirstRunAsync(created.Value!.Id, created.Value.RowVersion, ActorContext.System("test"));
        var draft = (await _drafts.BuildAsync(created.Value!.Id, run.Value!.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var artifact = prepared.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            prepared.Id, prepared.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;

        await using (var db = _factory.Create())
        {
            var machine = await db.Machines.SingleAsync(m => m.Code == "MVR-01");
            machine.Variables = new Dictionary<string, string> { ["MACHINE_PRESSURE"] = "0.7" };
            await db.SaveChangesAsync();
        }
        var approved = await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            draft.Id, [], attested.QaManifestHash!, attested.PublicationPlanHash, attested.PreparedArtifactManifestHash),
            Human());
        Assert.False(approved.IsSuccess);
        Assert.Equal(AutomationErrorCodes.DraftStale, approved.ErrorCode);
        await using var check = _factory.Create();
        Assert.Equal(0, await check.PublicationAttempts.CountAsync());
        Assert.Equal(0, await check.Manuals.CountAsync());
    }

    [Fact]
    public async Task Pending_text_needs_an_explicit_accept_and_a_rebuild_is_required_for_edited_text()
    {
        var (package, run) = await SeedPendingTask();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var operation = prepared.Operations.Single(o => o.Kind == ChangeOperationKind.ResolveIssue);
        Assert.False(operation.CanBatchAccept);

        // High-risk items cannot be accepted without a recorded justification…
        var noReason = await _review.ReviewOperationsAsync(new ReviewDecisionRequest(prepared.Id, prepared.PackageHash,
            [new ReviewDecisionItem(operation.OperationId, ReviewDecisionAction.Accept)], null), Human());
        Assert.False(noReason.IsSuccess);
        Assert.Equal(AutomationErrorCodes.ReviewBlocked, noReason.ErrorCode);

        // …and an edited acceptance is recorded as a decision that still needs the rebuild step.
        var edited = await _review.ReviewOperationsAsync(new ReviewDecisionRequest(prepared.Id, prepared.PackageHash,
            [new ReviewDecisionItem(operation.OperationId, ReviewDecisionAction.AcceptEdited, "已确认的说明", "现场确认")],
            null), Human());
        Assert.True(edited.IsSuccess, edited.Message);
        // The edited acceptance is not applied yet, so even a fully attested package must be refused.
        var approved = await _review.ApproveAndPublishAsync(new HostApprovalCommand(prepared.Id, prepared.PackageHash,
            draft.Id, [], prepared.QaManifestHash ?? "", prepared.PublicationPlanHash,
            prepared.PreparedArtifactManifestHash), Human());
        Assert.False(approved.IsSuccess);
        Assert.Equal(AutomationErrorCodes.ReviewBlocked, approved.ErrorCode);
        Assert.Contains("应用", approved.Message);
    }

    [Fact]
    public async Task Confirming_pending_text_with_a_reason_is_enough_to_publish()
    {
        var (package, run) = await SeedPendingTask();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var operation = prepared.Operations.Single(o => o.Kind == ChangeOperationKind.ResolveIssue);
        var accepted = await _review.ReviewOperationsAsync(new ReviewDecisionRequest(prepared.Id, prepared.PackageHash,
            [new ReviewDecisionItem(operation.OperationId, ReviewDecisionAction.Accept, null, "现场已确认此说明")], null),
            Human());
        Assert.True(accepted.IsSuccess, accepted.Message);

        // The confirmation must be materialized into the draft before publication: approving without the rebuild
        // would deliver a formal Word that still says 【待確認】.
        var unmaterialized = await _review.ApproveAndPublishAsync(new HostApprovalCommand(prepared.Id,
            prepared.PackageHash, draft.Id, [operation.OperationId], prepared.QaManifestHash!,
            prepared.PublicationPlanHash, prepared.PreparedArtifactManifestHash), Human());
        Assert.False(unmaterialized.IsSuccess);

        var applied = await _review.ApplyDecisionsAsync(prepared.Id, prepared.PackageHash, Human());
        Assert.True(applied.IsSuccess, applied.Message);
        var confirmed = applied.Value!;
        Assert.NotEqual(draft.Id, confirmed.DraftRevisionId);
        var artifact = confirmed.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            confirmed.Id, confirmed.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;
        var approvedIds = confirmed.Operations
            .Where(o => o.Status is OperationReviewStatus.Accepted or OperationReviewStatus.AcceptedEdited)
            .Select(o => o.OperationId).ToList();
        var approved = await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            confirmed.DraftRevisionId, approvedIds, attested.QaManifestHash!, attested.PublicationPlanHash,
            attested.PreparedArtifactManifestHash), Human());
        Assert.True(approved.IsSuccess, approved.Message);

        var finalPath = Path.Combine(_output.AuthorizedPath,
            approved.Value!.Attempt.Artifacts.Single().FinalRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var text = string.Join("\n", ManualStudio.Import.Word.WordDocumentReader.Read(finalPath).Select(b => b switch
        {
            ManualStudio.Import.DocParagraph paragraph => paragraph.Text,
            ManualStudio.Import.DocTable table => string.Join("\n", table.Rows.SelectMany(row => row)),
            _ => "",
        }));
        Assert.DoesNotContain("【待確認】", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Snapshot_json_in_staging_is_not_the_history_of_the_approved_word()
    {
        var (package, run) = await SeedTaskAndDraft();
        var draft = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(draft.Id, draft.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, draft.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var artifact = prepared.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            prepared.Id, prepared.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;
        var staged = Path.Combine(_paths.Root,
            Path.ChangeExtension(artifact.StagedRelativePath, ".snapshot.json").Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(staged));
        await File.WriteAllTextAsync(staged, "{\"tampered\":true}");

        var approved = await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            draft.Id, [], attested.QaManifestHash!, attested.PublicationPlanHash, attested.PreparedArtifactManifestHash),
            Human());
        Assert.True(approved.IsSuccess, approved.Message);
        await using var db = _factory.Create();
        var snapshot = await db.Snapshots.SingleAsync();
        Assert.DoesNotContain("tampered", snapshot.Content);
        Assert.Contains("正式版", snapshot.Note);
    }

    [Fact]
    public async Task Older_package_cannot_publish_after_a_newer_draft_revision_exists()
    {
        var (package, run) = await SeedTaskAndDraft();
        var first = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        var prepared = (await _review.PrepareReviewAsync(first.Id, first.ContentHash,
            new ExportPlan(["zh-TW"], _output.Id, first.Document.Version, OverwritePolicy.VersionedName))).Value!;
        var artifact = prepared.Artifacts.Single();
        var attested = (await _review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(
            prepared.Id, prepared.PackageHash, [artifact.BlobHash], "Word", "已检查"), Human())).Value!;
        var second = (await _drafts.BuildAsync(package.Id, run.RunId, ["zh-TW"])).Value!;
        Assert.NotEqual(first.Id, second.Id);

        var approved = await _review.ApproveAndPublishAsync(new HostApprovalCommand(attested.Id, attested.PackageHash,
            first.Id, [], attested.QaManifestHash!, attested.PublicationPlanHash, attested.PreparedArtifactManifestHash),
            Human());
        Assert.False(approved.IsSuccess);
        Assert.Equal(AutomationErrorCodes.DraftStale, approved.ErrorCode);
        await using var db = _factory.Create();
        Assert.Equal(0, await db.PublicationAttempts.CountAsync());
    }

    private async Task<(WorkPackageSummary Package, RunHandle Run)> SeedVariableTask()
    {
        await using (var db = _factory.Create())
        {
            db.Modules.Add(new Module
            {
                Key = "text.variable", Title = "变数", Type = ModuleType.Text, Scope = ModuleScope.Builtin,
                Blocks = [new ParagraphBlock { Text = "壓力為 {MISSING_VARIABLE} MPa。" }],
            });
            db.Templates.Add(new ManualTemplate
            {
                Name = "变数模板",
                Nodes = [new TemplateNode { Kind = NodeKind.Chapter, Title = "操作",
                    Children = [new TemplateNode { Kind = NodeKind.Module, ModuleKey = "text.variable" }] }],
            });
            db.Machines.Add(new Machine { Code = "VAR-01", Name = "变数测试机" });
            await db.SaveChangesAsync();
        }
        int machineId, templateId;
        await using (var db = _factory.Create())
        {
            machineId = (await db.Machines.SingleAsync(m => m.Code == "VAR-01")).Id;
            templateId = (await db.Templates.SingleAsync(t => t.Name == "变数模板")).Id;
        }
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("变数测试", machineId,
            "{\"manualNo\":\"VAR-01-001\"}", ["zh-TW"], templateId, _output.Id, "{}"), ActorContext.System("test"));
        var run = await _tasks.StartFirstRunAsync(created.Value!.Id, created.Value.RowVersion, ActorContext.System("test"));
        return (created.Value, run.Value!);
    }

    private async Task<(WorkPackageSummary Package, RunHandle Run)> SeedPendingTask()
    {
        await using (var db = _factory.Create())
        {
            db.Modules.Add(new Module
            {
                Key = "text.pending", Title = "待确认", Type = ModuleType.Text, Scope = ModuleScope.Builtin,
                Blocks = [new ParagraphBlock { Text = "按此鍵可清除。【待確認】" }],
            });
            db.Templates.Add(new ManualTemplate
            {
                Name = "待确认模板",
                Nodes = [new TemplateNode { Kind = NodeKind.Chapter, Title = "操作",
                    Children = [new TemplateNode { Kind = NodeKind.Module, ModuleKey = "text.pending" }] }],
            });
            db.Machines.Add(new Machine { Code = "PND-01", Name = "待确认测试机" });
            await db.SaveChangesAsync();
        }
        int machineId, templateId;
        await using (var db = _factory.Create())
        {
            machineId = (await db.Machines.SingleAsync(m => m.Code == "PND-01")).Id;
            templateId = (await db.Templates.SingleAsync(t => t.Name == "待确认模板")).Id;
        }
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("待确认测试", machineId,
            "{\"manualNo\":\"PND-01-001\"}", ["zh-TW"], templateId, _output.Id, "{}"), ActorContext.System("test"));
        var run = await _tasks.StartFirstRunAsync(created.Value!.Id, created.Value.RowVersion, ActorContext.System("test"));
        return (created.Value, run.Value!);
    }

    private async Task<(WorkPackageSummary Package, RunHandle Run)> SeedScreenTask()
    {
        Directory.CreateDirectory(_paths.AssetsDir);
        // A real 1x1 PNG, so the screenshot requirement and the exporter are exercised rather than bypassed.
        await File.WriteAllBytesAsync(Path.Combine(_paths.AssetsDir, "shot.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg=="));
        await using (var db = _factory.Create())
        {
            db.Modules.Add(new Module
            {
                Key = "screen.jog", Title = "主畫面", Type = ModuleType.Screen, Scope = ModuleScope.Builtin,
                Blocks =
                [
                    new ScreenBlock
                    {
                        Asset = "shot.png",
                        Caption = "主畫面",
                        Elements = [new ScreenElement { Label = "JOG+", Group = "平台機構", Description = "" }],
                    },
                ],
            });
            db.Templates.Add(new ManualTemplate
            {
                Name = "画面模板",
                Nodes = [new TemplateNode { Kind = NodeKind.Chapter, Title = "操作",
                    Children = [new TemplateNode { Kind = NodeKind.Module, ModuleKey = "screen.jog" }] }],
            });
            db.Machines.Add(new Machine { Code = "SCR-01", Name = "画面测试机" });
            var release = new KnowledgeReleaseRow
            {
                Version = 1, Status = nameof(KnowledgeReleaseStatus.Published), ManifestHash = "seed",
            };
            var entry = new KnowledgeEntryRow { Kind = "Label" };
            db.KnowledgeReleases.Add(release);
            db.KnowledgeEntries.Add(entry);
            db.KnowledgeEntryRevisions.Add(new KnowledgeEntryRevisionRow
            {
                EntryId = entry.Id, RevisionNo = 1, RawLabel = "JOG+", Description = "按此鍵可使右列橫移伺服寸動前進",
                LabelKey = ManualStudio.Language.TextMatching.Normalize("JOG+"), ScopeOwnerKey = "builtin",
                Language = "zh-TW", VerificationState = nameof(KnowledgeVerificationState.Approved),
                Origin = nameof(KnowledgeOrigin.CandidateReview), ContentHash = "seed-hash",
            });
            await db.SaveChangesAsync();
            var revision = await db.KnowledgeEntryRevisions.SingleAsync();
            db.KnowledgeReleaseEntries.Add(new KnowledgeReleaseEntryRow
                { ReleaseId = release.Id, EntryId = entry.Id, EntryRevisionId = revision.Id });
            db.KnowledgeChannels.Add(new KnowledgeChannelRow { Name = "default", ActiveReleaseId = release.Id });
            await db.SaveChangesAsync();
        }
        int machineId, templateId;
        await using (var db = _factory.Create())
        {
            machineId = (await db.Machines.SingleAsync(m => m.Code == "SCR-01")).Id;
            templateId = (await db.Templates.SingleAsync(t => t.Name == "画面模板")).Id;
        }
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("画面测试", machineId,
            "{\"manualNo\":\"SCR-01-001\"}", ["zh-TW"], templateId, _output.Id, "{}"), ActorContext.System("test"));
        var run = await _tasks.StartFirstRunAsync(created.Value!.Id, created.Value.RowVersion, ActorContext.System("test"));
        return (created.Value, run.Value!);
    }

    private async Task<long> AttemptVersion(Guid id)
    {
        await using var db = _factory.Create();
        return await db.PublicationAttempts.Where(a => a.Id == id).Select(a => a.RowVersion).SingleAsync();
    }

    private async Task<string> PlanBlobHash(Guid packageId)
    {
        await using var db = _factory.Create();
        return await db.ReviewPackages.Where(p => p.Id == packageId).Select(p => p.PublicationPlanBlobHash).SingleAsync();
    }

    private static ActorContext Human() => new(ActorKind.Human, "reviewer", "审核员");

    private async Task<(WorkPackageSummary Package, RunHandle Run)> SeedTaskAndDraft()
    {
        await using (var db = _factory.Create())
        {
            db.Modules.Add(new Module
            {
                Key = "text.intro", Title = "前言", Type = ModuleType.Text, Scope = ModuleScope.Builtin,
                Blocks = [new ParagraphBlock { Text = "這是正式手冊的前言。" }],
            });
            db.Templates.Add(new ManualTemplate
            {
                Name = "发布模板",
                Nodes = [new TemplateNode
                {
                    Kind = NodeKind.Chapter, Title = "操作",
                    Children = [new TemplateNode { Kind = NodeKind.Module, ModuleKey = "text.intro" }],
                }],
            });
            db.Machines.Add(new Machine { Code = "PUB-01", Name = "发布測試機" });
            await db.SaveChangesAsync();
        }
        int machineId, templateId;
        await using (var db = _factory.Create())
        {
            machineId = (await db.Machines.SingleAsync(m => m.Code == "PUB-01")).Id;
            templateId = (await db.Templates.SingleAsync(t => t.Name == "发布模板")).Id;
        }
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("发布测试", machineId,
            "{\"manualNo\":\"PUB-01-001\",\"title\":\"測試手冊\"}", ["zh-TW"], templateId, _output.Id, "{}"),
            ActorContext.System("test"));
        var run = await _tasks.StartFirstRunAsync(created.Value!.Id, created.Value.RowVersion, ActorContext.System("test"));
        return (created.Value, run.Value!);
    }
}
