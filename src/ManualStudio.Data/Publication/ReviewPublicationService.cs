using System.Text.Json;
using ManualStudio.Assembly;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Publication;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Automation.Contracts.Schemas;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Automation;
using ManualStudio.Data.Services;
using ManualStudio.Export;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Publication;

/// <summary>
/// Prepares the exact DOCX bytes for review, binds approval to those hashes, and publishes by promoting the
/// approved bytes. The file system and database are reconciled through a durable publication ledger.
/// Decisions are materialised in a new draft revision first; a package whose decisions are not applied can never be
/// published, and the release gate (missing variables/pictures/translations, unconfirmed pending text) is enforced here.
/// </summary>
public sealed class ReviewPublicationService : IReviewService
{
    private static readonly JsonSerializerOptions JsonWebOptions = new(JsonSerializerDefaults.Web);

    private readonly DataContextFactory _factory;
    private readonly AppPaths _paths;
    private readonly WorkflowBlobStore _blobs;
    private readonly DraftBuildService _drafts;
    private readonly SettingsService _settings;
    private readonly AssetStore _assets;
    private readonly Func<Task>? _faultInjector;

    public ReviewPublicationService(DataContextFactory factory, AppPaths paths, WorkflowBlobStore blobs,
        DraftBuildService drafts, Func<Task>? faultInjector = null)
    {
        _factory = factory;
        _paths = paths;
        _blobs = blobs;
        _drafts = drafts;
        _settings = new SettingsService(factory);
        _assets = new AssetStore(paths);
        _faultInjector = faultInjector;
    }

    public async Task<CommandResult<ReviewPackageDto>> PrepareReviewAsync(Guid draftRevisionId, string expectedContentHash,
        ExportPlan plan, CancellationToken ct = default)
    {
        var draftResult = await _drafts.LoadAsync(draftRevisionId, ct);
        if (!draftResult.IsSuccess) return FailPackage(draftResult.ErrorCode!, draftResult.Message!);
        var draft = draftResult.Value!;
        if (draft.ContentHash != expectedContentHash)
            return FailPackage(AutomationErrorCodes.DraftStale, "草稿内容已变化，请重新准备审核包。");
        if (string.IsNullOrWhiteSpace(draft.Document.ManualNo))
            return FailPackage(AutomationErrorCodes.ReviewBlocked, "缺少手册编号，无法准备正式审核文件。");
        var languages = plan.Languages.Distinct(StringComparer.Ordinal).ToList();
        if (languages.Count == 0) languages = ["zh-TW"];
        if (languages.Count > 4 || languages.Any(l => l is not ("zh-TW" or "en" or "th" or "vi")))
            return FailPackage(AutomationErrorCodes.SourceInvalid, "语言必须属于 zh-TW/en/th/vi，最多四种。");
        await using var db = _factory.Create();
        var root = await db.OutputRoots.AsNoTracking().SingleOrDefaultAsync(r => r.Id == plan.OutputRootId, ct);
        if (root is null) return FailPackage(AutomationErrorCodes.NotFound, "找不到授权输出目录。");
        // The draft pins its own source set; preparing from it after the task gained or lost a source would freeze a Word
        // that no longer represents the task's inputs.
        if (await WorkPackageOfDraftAsync(db, draft.DraftId, ct) is Guid packageIdForSources)
        {
            var currentPackage = await db.WorkPackages.AsNoTracking().SingleAsync(p => p.Id == packageIdForSources, ct);
            if (currentPackage.SourceSetHash != draft.SourceSetHash)
                return FailPackage(AutomationErrorCodes.DraftStale,
                    "任务的来源集已变化，当前草稿基于旧来源；请重新生成草稿后再准备审核包。");
        }

        var packageId = Guid.NewGuid();
        var packageShort = packageId.ToString("N")[..8];
        var render = DraftRendering.Render(draft.Document, languages, _factory, _settings, _assets);
        var gate = ReleaseGate.Evaluate(draft.Document.ManualNo, draft.Issues, render.Issues);
        var rendererHash = DraftRendering.RendererIdentityHash();
        var stagingRelative = Path.Combine("workflow", "staging", "review", packageId.ToString("N"));
        var stagingFull = Path.Combine(_paths.Root, stagingRelative);
        Directory.CreateDirectory(stagingFull);
        var artifacts = new List<ReviewArtifactDto>();
        var snapshotHashes = new List<(Guid ArtifactId, string SnapshotHash)>();
        var template = _settings.Get(SettingKeys.WordTemplate);
        var logo = _settings.Get(SettingKeys.CoverLogo);
        foreach (var (language, rendered) in render.Documents)
        {
            var artifactId = Guid.NewGuid();
            var fileName = language + ".docx";
            var path = Path.Combine(stagingFull, fileName);
            DocxExporter.Export(rendered, path, new ExportOptions
            {
                Language = language,
                TemplatePath = !string.IsNullOrWhiteSpace(template) && File.Exists(template) ? template : null,
                CoverLogoPath = !string.IsNullOrWhiteSpace(logo) && _assets.Exists(logo) ? _assets.GetPath(logo!) : null,
                ResolveAsset = _assets.GetPath,
            });
            var bytes = await File.ReadAllBytesAsync(path, ct);
            var hash = ByteHash.Sha256Hex(bytes);
            var snapshotJson = ManualSnapshotContent.Serialize(rendered);
            var snapshotPath = Path.Combine(stagingFull, language + ".snapshot.json");
            await File.WriteAllTextAsync(snapshotPath, snapshotJson, ct);
            var snapshotHash = ByteHash.Sha256Hex(snapshotJson);
            // The snapshot is also kept content-addressed: publishing reads it by hash, so a rewritten file in the mutable
            // staging folder can never become the business history of an approved Word.
            var snapshotBlob = await _blobs.PutJsonAsync("review-snapshot", snapshotJson, ct);
            var qaHash = CanonicalJson.Hash(new { status = "Unavailable", artifactHash = hash, renderer = rendererHash });
            var stagedRelative = Path.GetRelativePath(_paths.Root, path).Replace('\\', '/');
            artifacts.Add(new ReviewArtifactDto(artifactId, language, "docx", hash, bytes.LongLength, qaHash,
                rendererHash, stagedRelative, false, "未配置 Word/PDF 页面渲染引擎；结构检查完成，逐页视觉 QA 未执行。",
                snapshotBlob));
            snapshotHashes.Add((artifactId, snapshotHash));
        }
        var qa = new
        {
            schemaVersion = 1,
            status = "Unavailable",
            reason = "未配置 Word/PDF 页面渲染引擎；不能用 OpenXML 结构合法代替逐页排版通过。",
            artifacts = artifacts.Select(a => new
            {
                a.ArtifactId, a.Language, a.BlobHash, a.ByteLength, a.RendererIdentityHash, a.QaManifestHash,
                snapshotHash = snapshotHashes.First(s => s.ArtifactId == a.ArtifactId).SnapshotHash,
            }).ToList(),
        };
        var qaJson = JsonSerializer.Serialize(qa);
        var qaHashCombined = CanonicalJson.HashJson(qaJson);
        var qaBlob = await _blobs.PutJsonAsync("review-qa", qaJson, ct);

        const OverwritePolicy policy = OverwritePolicy.VersionedName;
        var safeNo = SafeSegment(draft.Document.ManualNo);
        var versionSegment = "v" + SafeSegment(draft.Document.Version) + "-" + packageShort;
        var planEntries = artifacts.Select(a =>
        {
            var final = $"{safeNo}/{versionSegment}/{safeNo}-{a.Language}.docx";
            return new PublicationPlanEntry(a.ArtifactId, a.Language, "docx", final, policy,
                ExpectedExistingState.Absent, null);
        }).ToList();
        var publicationPlan = new PublicationPlanDto(plan.OutputRootId, policy, planEntries);
        var planJson = JsonSerializer.Serialize(publicationPlan);
        var planHash = CanonicalJson.Hash(publicationPlan);
        var planBlob = await _blobs.PutJsonAsync("review-plan", planJson, ct);

        var prepared = new PreparedArtifactManifestDto(draftRevisionId, draft.ContentHash,
            ExportOptionsHash(languages, plan, template, logo, draft.Document.TargetMachineId, db), artifacts);
        var preparedJson = JsonSerializer.Serialize(prepared);
        var preparedHash = CanonicalJson.Hash(prepared);
        var preparedBlob = await _blobs.PutJsonAsync("review-artifacts", preparedJson, ct);
        var validationHash = CanonicalJson.Hash(new { draft.Issues, draft.ChangeSetHash, draft.SourceSetHash });
        var packageHash = PackageHash(draft, preparedHash, planHash, qaHashCombined, prepared.ExportOptionsHash, artifacts);

        var operations = BuildOperations(draft);
        var packageJson = JsonSerializer.Serialize(operations);
        var gateIssues = gate.Blockers.Concat(gate.Confirmations)
            .GroupBy(i => (i.Code, i.Message, i.NodeKey)).Select(g => g.First()).ToList();
        var packageIssues = draft.Issues.Concat(gateIssues)
            .GroupBy(i => (i.Code, i.Message, i.NodeKey)).Select(g => g.First()).ToList();
        var existing = await db.ReviewPackages.AsNoTracking().FirstOrDefaultAsync(p => p.PackageHash == packageHash, ct);
        if (existing is not null)
        {
            // This preparation already produced a full staging tree before the duplicate was detected.
            DeleteStaging(stagingFull);
            return CommandResult<ReviewPackageDto>.Already(await PackageDtoAsync(db, existing, ct));
        }

        var row = new ReviewPackageRow
        {
            Id = packageId,
            DraftRevisionId = draftRevisionId,
            PackageHash = packageHash,
            ValidationReportHash = validationHash,
            PreparedArtifactManifestBlobHash = preparedBlob,
            PreparedArtifactManifestHash = preparedHash,
            PublicationPlanBlobHash = planBlob,
            PublicationPlanHash = planHash,
            QaManifestBlobHash = qaBlob,
            QaManifestHash = qaHashCombined,
            Status = nameof(ReviewPackageStatus.Ready),
            OperationsJson = packageJson,
            IssuesJson = JsonSerializer.Serialize(packageIssues),
            ArtifactsJson = JsonSerializer.Serialize(artifacts),
        };
        db.ReviewPackages.Add(row);
        await db.SaveChangesAsync(ct);
        return CommandResult<ReviewPackageDto>.Ok(await PackageDtoAsync(db, row, ct));
    }


    public async Task<CommandResult<ReviewPackageDto>> FindForDraftAsync(Guid draftRevisionId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var row = await db.ReviewPackages.AsNoTracking().Where(p => p.DraftRevisionId == draftRevisionId)
            .OrderByDescending(p => p.CreatedAtUtc).FirstOrDefaultAsync(ct);
        return row is null
            ? FailPackage(AutomationErrorCodes.NotFound, "该草稿还没有审核包。")
            : CommandResult<ReviewPackageDto>.Ok(await PackageDtoAsync(db, row, ct));
    }

    public async Task<CommandResult<ReviewWorkspaceDto>> GetReviewPackageAsync(Guid packageId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var row = await db.ReviewPackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == packageId, ct);
        if (row is null) return CommandResult<ReviewWorkspaceDto>.Rejected(AutomationErrorCodes.NotFound, "找不到审核包。");
        var package = await PackageDtoAsync(db, row, ct);
        var approval = await db.ManualFinalApprovals.AsNoTracking().Where(a => a.ReviewPackageId == packageId)
            .OrderByDescending(a => a.CreatedAtUtc).FirstOrDefaultAsync(ct);
        var revoked = approval is not null && await db.ManualApprovalRevocations.AnyAsync(r => r.ApprovalId == approval.Id, ct);
        var blockers = new List<string>();
        if (row.Status == nameof(ReviewPackageStatus.Stale))
            blockers.Add("审核包已过期（草稿或决定已变化），请应用决定并重建审核包。");
        if (!package.VisualQaAvailable) blockers.Add("逐页视觉 QA 尚未由人工确认。");
        foreach (var issue in package.Issues.Where(i => i.Blocking && i.Code != ReleaseGate.PendingCode))
            blockers.Add("正式版不完整：" + issue.Message);
        foreach (var issue in package.Issues.Where(i => i.Code == ReleaseGate.PendingCode))
            if (!ReleaseGate.IsConfirmed(issue, package.Operations))
                blockers.Add("待确认内容未获人工确认：" + issue.Message);
        foreach (var op in package.Operations.Where(o => o.Status is OperationReviewStatus.NeedsReview or OperationReviewStatus.Proposed))
            blockers.Add($"待审核操作：{op.Title}");
        var unapplied = await HasUnappliedDecisionsAsync(db, packageId, ct);
        if (unapplied is not null) blockers.Add(unapplied);
        blockers = blockers.Distinct(StringComparer.Ordinal).ToList();
        return CommandResult<ReviewWorkspaceDto>.Ok(new ReviewWorkspaceDto(package, package.Artifacts,
            approval is null ? null : ToDto(approval), revoked, blockers.Count == 0, blockers, unapplied is not null));
    }

    public async Task<CommandResult<IReadOnlyList<ReviewOperationDecisionDto>>> ReviewOperationsAsync(
        ReviewDecisionRequest request, ActorContext actor, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await db.ReviewPackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == request.ReviewPackageId, ct);
        if (row is null) return DecisionFail(AutomationErrorCodes.NotFound, "找不到审核包。");
        if (row.PackageHash != request.ExpectedPackageHash)
            return DecisionFail(AutomationErrorCodes.ReviewPackageMismatch, "审核包哈希已变化，请刷新。");
        if (row.Status == nameof(ReviewPackageStatus.Stale))
            return DecisionFail(AutomationErrorCodes.ReviewConflict, "审核包已过期（草稿已重建），请在最新审核包上重新决定。");
        if (row.Status is nameof(ReviewPackageStatus.Approved) or nameof(ReviewPackageStatus.Published))
            return DecisionFail(AutomationErrorCodes.ReviewConflict, "审核包已批准，不能继续局部决定。");
        var operations = JsonSerializer.Deserialize<List<ReviewOperationDto>>(row.OperationsJson) ?? [];
        var editedHashes = new Dictionary<Guid, string>();
        foreach (var decision in request.Decisions)
        {
            var index = operations.FindIndex(o => o.OperationId == decision.OperationId);
            if (index < 0) return DecisionFail(AutomationErrorCodes.NotFound, "找不到审核操作。");
            var operation = operations[index];
            var needsJustification = !operation.CanBatchAccept;
            if (decision.Action is ReviewDecisionAction.Accept or ReviewDecisionAction.AcceptEdited
                && needsJustification && string.IsNullOrWhiteSpace(decision.Comment))
                return DecisionFail(AutomationErrorCodes.ReviewBlocked,
                    $"高风险操作「{operation.Title}」必须逐项确认并写明依据，不能批量接受。");
            if (decision.Action == ReviewDecisionAction.AcceptEdited)
            {
                if (string.IsNullOrWhiteSpace(decision.EditedPayloadJson))
                    return DecisionFail(AutomationErrorCodes.SourceInvalid, "修改后接受必须提供修改内容。");
                // The edited payload is kept content-addressed; the decision row stores only its hash.
                editedHashes[decision.OperationId] = await _blobs.PutJsonAsync("review-edit",
                    decision.EditedPayloadJson, ct);
            }
            operations[index] = operation with
            {
                Status = decision.Action switch
                {
                    ReviewDecisionAction.Accept => OperationReviewStatus.Accepted,
                    ReviewDecisionAction.AcceptEdited => OperationReviewStatus.AcceptedEdited,
                    ReviewDecisionAction.Reject => OperationReviewStatus.Rejected,
                    ReviewDecisionAction.Defer => OperationReviewStatus.NeedsReview,
                    _ => operation.Status,
                },
            };
        }
        var rows = new List<ReviewOperationDecisionRow>();
        foreach (var decision in request.Decisions)
        {
            var rowDecision = new ReviewOperationDecisionRow
            {
                ReviewPackageId = row.Id, PackageHash = row.PackageHash, Action = decision.Action.ToString(),
                SelectedOperationIdsJson = JsonSerializer.Serialize(new[] { decision.OperationId }),
                EditedPayloadHash = editedHashes.GetValueOrDefault(decision.OperationId),
                ActorIdentity = actor.ActorId, ActorDisplayName = actor.DisplayName, Comment = decision.Comment,
            };
            db.ReviewOperationDecisions.Add(rowDecision);
            rows.Add(rowDecision);
        }
        var operationsJson = JsonSerializer.Serialize(operations);
        var affected = await db.ReviewPackages
            .Where(p => p.Id == row.Id && p.RowVersion == row.RowVersion && p.PackageHash == request.ExpectedPackageHash)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.OperationsJson, operationsJson)
                .SetProperty(p => p.RowVersion, p => p.RowVersion + 1), ct);
        if (affected == 0)
        {
            await tx.RollbackAsync(ct);
            return DecisionFail(AutomationErrorCodes.ReviewConflict, "审核包已被其他窗口修改，请刷新。");
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return CommandResult<IReadOnlyList<ReviewOperationDecisionDto>>.Ok(rows.Select(ToDto).ToList());
    }

    public async Task<CommandResult<ReviewPackageDto>> RecordVisualCheckAsync(VisualCheckAttestationCommand command,
        ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Kind != ActorKind.Human)
            return FailPackage(AutomationErrorCodes.Forbidden, "视觉核验只能由真实用户确认。");
        await using var db = _factory.Create();
        var row = await db.ReviewPackages.SingleOrDefaultAsync(p => p.Id == command.ReviewPackageId, ct);
        if (row is null) return FailPackage(AutomationErrorCodes.NotFound, "找不到审核包。");
        if (row.PackageHash != command.ExpectedPackageHash)
            return FailPackage(AutomationErrorCodes.ReviewPackageMismatch, "审核包哈希已变化。");
        if (row.Status == nameof(ReviewPackageStatus.Stale))
            return FailPackage(AutomationErrorCodes.ReviewConflict, "审核包已过期，请先应用决定并重建审核包再核验。");
        if (row.Status is nameof(ReviewPackageStatus.Approved) or nameof(ReviewPackageStatus.Published))
            return FailPackage(AutomationErrorCodes.ReviewConflict, "审核包已批准，不能再改写视觉核验记录。");
        var draftHeader = await db.DraftRevisions.AsNoTracking().Where(r => r.Id == row.DraftRevisionId)
            .Select(r => new { r.DraftId, r.SourceSetHash }).SingleAsync(ct);
        if (await WorkPackageOfDraftAsync(db, draftHeader.DraftId, ct) is Guid sourcePackage)
        {
            var currentPackage = await db.WorkPackages.AsNoTracking().SingleAsync(p => p.Id == sourcePackage, ct);
            if (currentPackage.SourceSetHash != draftHeader.SourceSetHash)
                return FailPackage(AutomationErrorCodes.DraftStale,
                    "任务的来源集已变化，当前审核文件基于旧来源；请重新生成草稿并准备审核包。");
        }
        var artifacts = JsonSerializer.Deserialize<List<ReviewArtifactDto>>(row.ArtifactsJson) ?? [];
        var supplied = command.ArtifactHashes.OrderBy(h => h, StringComparer.Ordinal).ToList();
        var expected = artifacts.Select(a => a.BlobHash).OrderBy(h => h, StringComparer.Ordinal).ToList();
        if (!supplied.SequenceEqual(expected, StringComparer.Ordinal))
            return FailPackage(AutomationErrorCodes.ReviewPackageMismatch, "人工核验的文件哈希与当前候选 DOCX 不一致。");
        if (string.IsNullOrWhiteSpace(command.Note) || string.IsNullOrWhiteSpace(command.Method))
            return FailPackage(AutomationErrorCodes.SourceInvalid, "必须说明实际检查方式和发现。");
        var preparedOldJson = await _blobs.ReadJsonAsync("review-artifacts", row.PreparedArtifactManifestBlobHash, ct)
            ?? throw new InvalidDataException("已准备清单缺失。");
        var preparedOld = JsonSerializer.Deserialize<PreparedArtifactManifestDto>(preparedOldJson)
            ?? throw new InvalidDataException("已准备清单无法读取。");
        var qaOldJson = await _blobs.ReadJsonAsync("review-qa", row.QaManifestBlobHash ?? "", ct)
            ?? throw new InvalidDataException("QA manifest 缺失。");
        using var qaOld = JsonDocument.Parse(qaOldJson);
        var snapshotHashes = new Dictionary<Guid, string>();
        foreach (var a in qaOld.RootElement.GetProperty("artifacts").EnumerateArray())
            snapshotHashes[Guid.Parse(a.GetProperty("ArtifactId").GetString()!)] = a.GetProperty("snapshotHash").GetString()!;

        var updated = artifacts.Select(a => a with
        {
            QaManifestHash = CanonicalJson.Hash(new { status = "HumanAttested", artifactHash = a.BlobHash, a.RendererIdentityHash }),
            VisualQaAvailable = true,
            VisualQaNote = $"{command.Method}：{command.Note}",
        }).ToList();
        var qa = new
        {
            schemaVersion = 1, status = "HumanAttested", method = command.Method, note = command.Note,
            actor = actor.ActorId, checkedAtUtc = DateTime.UtcNow,
            artifacts = updated.Select(a => new
            {
                a.ArtifactId, a.Language, a.BlobHash, a.ByteLength, a.RendererIdentityHash, a.QaManifestHash,
                snapshotHash = snapshotHashes.GetValueOrDefault(a.ArtifactId, ""),
            }).ToList(),
        };
        var qaJson = JsonSerializer.Serialize(qa);
        var qaHash = CanonicalJson.HashJson(qaJson);
        var qaBlob = await _blobs.PutJsonAsync("review-qa", qaJson, ct);
        var prepared = preparedOld with { Artifacts = updated };
        var preparedJson = JsonSerializer.Serialize(prepared);
        var preparedHash = CanonicalJson.Hash(prepared);
        var preparedBlob = await _blobs.PutJsonAsync("review-artifacts", preparedJson, ct);
        var draftResult = await _drafts.LoadAsync(row.DraftRevisionId, ct);
        if (!draftResult.IsSuccess) return FailPackage(draftResult.ErrorCode!, draftResult.Message!);
        var newPackageHash = PackageHash(draftResult.Value!, preparedHash, row.PublicationPlanHash, qaHash,
            prepared.ExportOptionsHash, updated);
        row.ArtifactsJson = JsonSerializer.Serialize(updated);
        row.QaManifestHash = qaHash;
        row.QaManifestBlobHash = qaBlob;
        row.PreparedArtifactManifestHash = preparedHash;
        row.PreparedArtifactManifestBlobHash = preparedBlob;
        row.PackageHash = newPackageHash;
        row.RowVersion++;
        await db.SaveChangesAsync(ct);
        return CommandResult<ReviewPackageDto>.Ok(await PackageDtoAsync(db, row, ct));
    }

    /// <summary>
    /// Turns the recorded decisions into a new draft revision (rejected text reverted, edited text applied) and prepares a
    /// fresh review package from it. The previous package becomes stale; publishing it is refused.
    /// </summary>
    public async Task<CommandResult<ReviewPackageDto>> ApplyDecisionsAsync(Guid reviewPackageId, string expectedPackageHash,
        ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Kind != ActorKind.Human)
            return FailPackage(AutomationErrorCodes.Forbidden, "应用审核决定必须由真实用户确认。");
        await using var db = _factory.Create();
        var row = await db.ReviewPackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == reviewPackageId, ct);
        if (row is null) return FailPackage(AutomationErrorCodes.NotFound, "找不到审核包。");
        if (row.PackageHash != expectedPackageHash)
            return FailPackage(AutomationErrorCodes.ReviewPackageMismatch, "审核包哈希已变化，请刷新。");
        if (row.Status is nameof(ReviewPackageStatus.Approved) or nameof(ReviewPackageStatus.Published))
            return FailPackage(AutomationErrorCodes.ReviewConflict, "审核包已批准或已发布，不能再应用决定。");
        var operations = JsonSerializer.Deserialize<List<ReviewOperationDto>>(row.OperationsJson) ?? [];
        var decisions = await LatestDecisionsAsync(db, reviewPackageId, ct);
        if (decisions.Count == 0)
            return FailPackage(AutomationErrorCodes.SourceInvalid, "还没有审核决定可应用。");
        var draft = await _drafts.LoadAsync(row.DraftRevisionId, ct);
        if (!draft.IsSuccess) return FailPackage(draft.ErrorCode!, draft.Message!);
        var applied = await _drafts.ApplyDecisionsAsync(row.DraftRevisionId, draft.Value!.ContentHash, operations, decisions, ct);
        if (!applied.IsSuccess) return FailPackage(applied.ErrorCode!, applied.Message!);
        var planJson = await _blobs.ReadJsonAsync("review-plan", row.PublicationPlanBlobHash, ct)
            ?? throw new InvalidDataException("发布计划 blob 缺失。");
        var plan = JsonSerializer.Deserialize<PublicationPlanDto>(planJson)!;
        var languages = applied.Value!.Document.Languages.Distinct(StringComparer.Ordinal).ToList();
        if (languages.Count == 0) languages = ["zh-TW"];
        var exportPlan = new ExportPlan(languages, plan.OutputRootId, applied.Value.Document.Version, plan.OverwritePolicy);
        var workPackageId = await WorkPackageOfDraftAsync(db, draft.Value.DraftId, ct);
        if (workPackageId is Guid package)
            await new TaskStore(_factory).AppendEventAsync(package, Guid.Empty, "review.decisions-applied",
                $"已应用 {decisions.Count} 项审核决定，草稿修订 v{applied.Value.RevisionNo}，需重新核验新审核包。", null, ct);
        var prepared = await PrepareReviewAsync(applied.Value.Id, applied.Value.ContentHash, exportPlan, ct);
        return prepared;
    }

    /// <summary>
    /// Records a request for another draft round. The current package is made stale (durably), so the same old bytes can
    /// never be approved after the instruction was given.
    /// </summary>
    public async Task<CommandResult<RunHandle>> RequestRevisionAsync(RequestRevisionCommand request, ActorContext actor,
        CancellationToken ct = default)
    {
        if (actor.Kind != ActorKind.Human)
            return CommandResult<RunHandle>.Rejected(AutomationErrorCodes.Forbidden, "请求重写必须由真实用户发起。");
        if (string.IsNullOrWhiteSpace(request.UserInstruction))
            return CommandResult<RunHandle>.Rejected(AutomationErrorCodes.SourceInvalid, "必须写明修改要求。");
        await using var db = _factory.Create();
        var row = await db.ReviewPackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == request.ReviewPackageId, ct);
        if (row is null) return CommandResult<RunHandle>.Rejected(AutomationErrorCodes.NotFound, "找不到审核包。");
        var stale = await _drafts.MarkStaleAsync(row.DraftRevisionId, request.UserInstruction, ct);
        if (!stale.IsSuccess) return CommandResult<RunHandle>.Rejected(stale.ErrorCode!, stale.Message!);
        var workPackageId = await WorkPackageOfDraftAsync(db, stale.Value!.DraftId, ct);
        if (workPackageId is not Guid packageId)
            return CommandResult<RunHandle>.Rejected(AutomationErrorCodes.NotFound, "找不到任务。");
        // Really start the next generation: leaving the task at AwaitingReview made the request a dead end and no later
        // start command accepted that state.
        return await new TaskStore(_factory).StartNextRunAsync(packageId, request.UserInstruction, actor,
            request.OperationIds, ct);
    }

    public async Task<CommandResult<ApproveAndPublishResult>> ApproveAndPublishAsync(HostApprovalCommand command,
        ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Kind != ActorKind.Human)
            return ApproveFail(AutomationErrorCodes.Forbidden, "正式发布必须由真实用户确认。");
        await using var db = _factory.Create();
        var row = await db.ReviewPackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == command.ReviewPackageId, ct);
        if (row is null) return ApproveFail(AutomationErrorCodes.NotFound, "找不到审核包。");
        if (row.PackageHash != command.ExpectedPackageHash || row.DraftRevisionId != command.ExpectedDraftRevisionId
            || row.QaManifestHash != command.QaManifestHash || row.PublicationPlanHash != command.PublicationPlanHash
            || row.PreparedArtifactManifestHash != command.PreparedArtifactManifestHash)
            return ApproveFail(AutomationErrorCodes.ReviewPackageMismatch, "批准字段与当前审核包不一致。");
        if (row.Status == nameof(ReviewPackageStatus.Stale))
            return ApproveFail(AutomationErrorCodes.DraftStale, "审核包已过期（草稿已重建），请使用最新审核包。");
        var draftHeader = await db.DraftRevisions.AsNoTracking().Where(r => r.Id == row.DraftRevisionId)
            .Select(r => new { r.DraftId, r.SourceSetHash }).SingleAsync(ct);
        var workPackageId = await WorkPackageOfDraftAsync(db, draftHeader.DraftId, ct);
        if (workPackageId is not Guid wpId)
            return ApproveFail(AutomationErrorCodes.DraftStale, "审核包指向的草稿修订已不属于任何任务。");
        var wpRow = await db.WorkPackages.AsNoTracking().SingleAsync(p => p.Id == wpId, ct);
        if (wpRow.CurrentDraftRevisionId is Guid head && head != row.DraftRevisionId)
            return ApproveFail(AutomationErrorCodes.DraftStale,
                "审核包指向的草稿修订已不是任务当前版本，请重新准备审核包后再批准。");
        if (wpRow.SourceSetHash != draftHeader.SourceSetHash)
            return ApproveFail(AutomationErrorCodes.DraftStale,
                "任务的来源集已变化，审核包基于旧来源；请重新生成草稿并准备审核包。");
        if (await HasUnappliedDecisionsAsync(db, row.Id, ct) is { } unapplied)
            return ApproveFail(AutomationErrorCodes.ReviewBlocked, unapplied);
        var qaJson = await _blobs.ReadJsonAsync("review-qa", row.QaManifestBlobHash!, ct);
        if (qaJson is null || (JsonDocument.Parse(qaJson).RootElement.TryGetProperty("status", out var qaStatus)
                ? qaStatus.GetString() : null) != "HumanAttested")
            return ApproveFail(AutomationErrorCodes.ReviewBlocked,
                "逐页视觉 QA 未完成。可由人工在 Word 中实际检查候选 DOCX 并记录哈希，不能用结构合法代替。");
        var artifacts = JsonSerializer.Deserialize<List<ReviewArtifactDto>>(row.ArtifactsJson) ?? [];
        var operations = JsonSerializer.Deserialize<List<ReviewOperationDto>>(row.OperationsJson) ?? [];
        if (operations.Any(o => o.Status is OperationReviewStatus.NeedsReview or OperationReviewStatus.Proposed))
            return ApproveFail(AutomationErrorCodes.ReviewBlocked, "仍有未解决的审核操作。");
        var accepted = operations.Where(o => o.Status is OperationReviewStatus.Accepted or OperationReviewStatus.AcceptedEdited)
            .Select(o => o.OperationId).ToHashSet();
        if (!accepted.SetEquals(command.ApprovedOperationIds))
            return ApproveFail(AutomationErrorCodes.ReviewConflict, "批准的操作集合与当前审核状态不一致。");
        foreach (var artifact in artifacts)
        {
            var staged = FullDataPath(artifact.StagedRelativePath);
            if (!File.Exists(staged) || ByteHash.Sha256File(staged) != artifact.BlobHash)
                return ApproveFail(AutomationErrorCodes.PublicationArtifactMismatch, $"候选 DOCX 缺失或被修改：{artifact.Language}。");
            if (artifact.SnapshotBlobHash is null)
                return ApproveFail(AutomationErrorCodes.PublicationArtifactMismatch,
                    $"审核包缺少快照内容寻址记录，请重新准备审核包：{artifact.Language}。");
            var snapshot = await _blobs.ReadJsonAsync("review-snapshot", artifact.SnapshotBlobHash, ct);
            if (snapshot is null || ByteHash.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(snapshot)) != artifact.SnapshotBlobHash)
                return ApproveFail(AutomationErrorCodes.PublicationArtifactMismatch,
                    $"审核快照缺失或被修改：{artifact.Language}。");
        }
        var idempotency = CanonicalJson.Hash(new { row.PackageHash, row.PublicationPlanHash, row.PreparedArtifactManifestHash });
        var existing = await db.PublicationAttempts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.IdempotencyKey == idempotency && a.Status != nameof(PublicationAttemptStatus.Failed)
                && a.Status != nameof(PublicationAttemptStatus.Cancelled), ct);
        if (existing is not null)
        {
            var existingApproval = await db.ManualFinalApprovals.AsNoTracking().SingleAsync(a => a.Id == existing.ManualFinalApprovalId, ct);
            return CommandResult<ApproveAndPublishResult>.Already(new ApproveAndPublishResult(ToDto(existingApproval),
                await AttemptDtoAsync(db, existing, ct)));
        }
        var draftResult = await _drafts.LoadAsync(row.DraftRevisionId, ct);
        if (!draftResult.IsSuccess) return ApproveFail(draftResult.ErrorCode!, draftResult.Message!);
        var draft = draftResult.Value!;
        var planJson = await _blobs.ReadJsonAsync("review-plan", row.PublicationPlanBlobHash, ct)
            ?? throw new InvalidDataException("发布计划 blob 缺失。");
        var plan = JsonSerializer.Deserialize<PublicationPlanDto>(planJson)!;
        var preparedJsonForGate = await _blobs.ReadJsonAsync("review-artifacts", row.PreparedArtifactManifestBlobHash, ct)
            ?? throw new InvalidDataException("已准备清单缺失。");
        var preparedManifest = JsonSerializer.Deserialize<PreparedArtifactManifestDto>(preparedJsonForGate)!;
        var preparedLanguages = preparedManifest.Artifacts.Select(a => a.Language).Distinct(StringComparer.Ordinal).ToList();
        var currentExportHash = ExportOptionsHash(preparedLanguages,
            new ExportPlan(preparedLanguages, plan.OutputRootId, draft.Document.Version, plan.OverwritePolicy),
            _settings.Get(SettingKeys.WordTemplate), _settings.Get(SettingKeys.CoverLogo), draft.Document.TargetMachineId, db);
        if (currentExportHash != preparedManifest.ExportOptionsHash)
            return ApproveFail(AutomationErrorCodes.DraftStale,
                "渲染输入（模板、机型变量或译文）已变化；请重新准备审核包，不能发布按旧输入生成的 Word。");
        // The gate result belongs to the prepared bytes. Recomputing it from live data would let a later variable or
        // translation edit unlock a document that still contains the missing value.
        var gateIssues = JsonSerializer.Deserialize<List<ValidationIssue>>(row.IssuesJson) ?? [];
        var hardBlockers = gateIssues.Where(i => i.Blocking && i.Code != ReleaseGate.PendingCode).ToList();
        if (hardBlockers.Count > 0)
            return ApproveFail(AutomationErrorCodes.ReviewBlocked,
                "正式版不完整，不能发布：" + string.Join("；",
                    hardBlockers.Select(i => i.Message).Distinct(StringComparer.Ordinal).Take(6)));
        foreach (var confirmation in gateIssues.Where(i => i.Code == ReleaseGate.PendingCode))
            if (!ReleaseGate.IsConfirmed(confirmation, operations))
                return ApproveFail(AutomationErrorCodes.ReviewBlocked,
                    "待确认内容未获人工确认，不能发布：" + confirmation.Message);
        var root = await db.OutputRoots.AsNoTracking().SingleAsync(r => r.Id == plan.OutputRootId, ct);
        foreach (var entry in plan.Entries)
        {
            var final = ResolveUnderRoot(root.AuthorizedPath, entry.FinalRelativePath);
            if (entry.ExpectedExistingState == ExpectedExistingState.Absent && File.Exists(final))
                return ApproveFail(AutomationErrorCodes.PublicationPathConflict, $"目标文件已存在，拒绝静默覆盖：{entry.FinalRelativePath}");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var approval = new ManualFinalApprovalRow
        {
            ReviewPackageId = row.Id, PackageHash = row.PackageHash, DraftRevisionId = row.DraftRevisionId,
            ApprovedOperationIdsJson = JsonSerializer.Serialize(command.ApprovedOperationIds),
            PreparedArtifactManifestHash = row.PreparedArtifactManifestHash,
            PublicationPlanHash = row.PublicationPlanHash, QaManifestHash = row.QaManifestHash,
            ActorIdentity = actor.ActorId, ActorDisplayName = actor.DisplayName,
        };
        db.ManualFinalApprovals.Add(approval);
        var attempt = new PublicationAttemptRow
        {
            IdempotencyKey = idempotency, ReviewPackageId = row.Id, ManualFinalApprovalId = approval.Id,
            ApprovedPackageHash = row.PackageHash, PreparedArtifactManifestBlobHash = row.PreparedArtifactManifestBlobHash,
            PreparedArtifactManifestHash = row.PreparedArtifactManifestHash,
            PublicationPlanBlobHash = row.PublicationPlanBlobHash, PublicationPlanHash = row.PublicationPlanHash,
            ReleaseVersion = draft.Document.Version, Status = nameof(PublicationAttemptStatus.Staged),
        };
        db.PublicationAttempts.Add(attempt);
        foreach (var artifact in artifacts)
        {
            var entry = plan.Entries.Single(e => e.ArtifactId == artifact.ArtifactId);
            db.PublicationArtifacts.Add(new PublicationArtifactRow
            {
                Id = artifact.ArtifactId, AttemptId = attempt.Id, Language = artifact.Language, Format = artifact.Format,
                StagedRelativePath = artifact.StagedRelativePath, ArchiveBlobHash = artifact.BlobHash,
                FinalRelativePath = entry.FinalRelativePath, ApprovedArtifactHash = artifact.BlobHash,
                ExpectedExistingState = entry.ExpectedExistingState.ToString(),
                ExpectedExistingHash = entry.ExpectedExistingHash, Length = artifact.ByteLength, State = "Planned",
            });
        }
        try
        {
            var manual = await CreateBusinessManualAsync(db, draft, attempt.Id, artifacts, ct);
            attempt.ManualId = manual.Id;
            attempt.DbCommittedAtUtc = DateTime.UtcNow;
            attempt.Status = nameof(PublicationAttemptStatus.DbCommitted);
            var packageRow = await db.ReviewPackages.SingleAsync(p => p.Id == row.Id, ct);
            packageRow.Status = nameof(ReviewPackageStatus.Approved);
            packageRow.RowVersion++;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two approvals of the same prepared package can race between the lookup above and the unique
            // IdempotencyKey insert; the loser must return the winner's attempt instead of surfacing a database error.
            await tx.RollbackAsync(ct);
            await using var raced = _factory.Create();
            var existingAttempt = await raced.PublicationAttempts.AsNoTracking()
                .FirstOrDefaultAsync(a => a.IdempotencyKey == idempotency, ct);
            if (existingAttempt is null)
                throw;
            var racedApproval = await raced.ManualFinalApprovals.AsNoTracking()
                .SingleAsync(a => a.Id == existingAttempt.ManualFinalApprovalId, ct);
            return CommandResult<ApproveAndPublishResult>.Already(new ApproveAndPublishResult(
                ToDto(racedApproval), await AttemptDtoAsync(raced, existingAttempt, ct)));
        }

        // File promotion is a short all-or-nothing step after the database commit. Cancelling halfway would leave a
        // partial delivery and force recovery, so it deliberately ignores the caller's token.
        var promoted = await PromoteFilesAsync(attempt.Id, CancellationToken.None);
        var attemptDto = await GetAttemptAsync(attempt.Id, ct);
        if (!promoted.IsSuccess)
            return CommandResult<ApproveAndPublishResult>.Unknown(
                AutomationErrorCodes.PublicationRecoveryRequired, promoted.Message!, attempt.Id.ToString("D"));
        return CommandResult<ApproveAndPublishResult>.Ok(new ApproveAndPublishResult(ToDto(approval), attemptDto));
    }

    public async Task<CommandResult<PublicationAttemptDto>> GetLatestPublicationAttemptAsync(Guid reviewPackageId,
        CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var attempt = await db.PublicationAttempts.AsNoTracking()
            .Where(a => a.ReviewPackageId == reviewPackageId)
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);
        return attempt is null
            ? CommandResult<PublicationAttemptDto>.Rejected(AutomationErrorCodes.NotFound, "这个审核包还没有发布记录。")
            : CommandResult<PublicationAttemptDto>.Ok(await AttemptDtoAsync(db, attempt, ct));
    }

    public async Task<CommandResult<PublicationStatusDto>> GetPublicationStatusAsync(Guid attemptId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var attempt = await db.PublicationAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == attemptId, ct);
        if (attempt is null) return CommandResult<PublicationStatusDto>.Rejected(AutomationErrorCodes.NotFound, "找不到发布记录。");
        var artifacts = await db.PublicationArtifacts.AsNoTracking().Where(a => a.AttemptId == attemptId).ToListAsync(ct);
        return CommandResult<PublicationStatusDto>.Ok(new PublicationStatusDto(attemptId,
            Enum.TryParse<PublicationAttemptStatus>(attempt.Status, out var status) ? status : PublicationAttemptStatus.Staged,
            artifacts.Count(a => a.State == nameof(PublicationArtifactState.Completed)), artifacts.Count,
            status == PublicationAttemptStatus.Completed, attempt.LastError, attempt.Status == nameof(PublicationAttemptStatus.RecoveryRequired)
                ? attemptId.ToString("D") : null,
            artifacts.Select(ToDto).ToList()));
    }

    public async Task<CommandResult<PublicationStatusDto>> ReconcilePublicationAsync(Guid attemptId, long expectedVersion,
        CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var attempt = await db.PublicationAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == attemptId, ct);
        if (attempt is null) return CommandResult<PublicationStatusDto>.Rejected(AutomationErrorCodes.NotFound, "找不到发布记录。");
        if (attempt.RowVersion != expectedVersion)
            return CommandResult<PublicationStatusDto>.Conflict(AutomationErrorCodes.ReviewConflict, "发布记录已变化。", attempt.RowVersion);
        if (attempt.Status is nameof(PublicationAttemptStatus.DbCommitted) or nameof(PublicationAttemptStatus.RecoveryRequired)
            or nameof(PublicationAttemptStatus.Staged))
        {
            var promoted = await PromoteFilesAsync(attemptId, CancellationToken.None);
            if (!promoted.IsSuccess)
                return CommandResult<PublicationStatusDto>.Ok((await GetPublicationStatusAsync(attemptId, ct)).Value!);
        }
        return await GetPublicationStatusAsync(attemptId, ct);
    }

    /// <summary>
    /// Automated precheck of the staged candidate Word files: objective properties a machine can verify before the human
    /// looks at a single page. Failures here tell the reviewer exactly which pages/differences to inspect.
    /// </summary>
    public async Task<CommandResult<IReadOnlyList<string>>> MachineQaPrecheckAsync(Guid reviewPackageId,
        CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var row = await db.ReviewPackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == reviewPackageId, ct);
        if (row is null) return CommandResult<IReadOnlyList<string>>.Rejected(AutomationErrorCodes.NotFound, "找不到审核包。");
        var artifacts = JsonSerializer.Deserialize<List<ReviewArtifactDto>>(row.ArtifactsJson) ?? [];
        if (artifacts.Count == 0)
            return CommandResult<IReadOnlyList<string>>.Rejected(AutomationErrorCodes.SourceInvalid, "审核包还没有候选文件。");
        var draft = await db.DraftRevisions.AsNoTracking().Where(r => r.Id == row.DraftRevisionId)
            .Select(r => r.DocumentJson).SingleOrDefaultAsync(ct);
        DraftDocument? document = null;
        if (draft is { Length: > 0 })
        {
            try
            {
                document = JsonSerializer.Deserialize<DraftDocument>(draft, JsonWebOptions);
            }
            catch (JsonException)
            {
                document = null;
            }
        }
        var lines = new List<string>();
        foreach (var artifact in artifacts)
        {
            var staged = FullDataPath(artifact.StagedRelativePath);
            if (!File.Exists(staged))
            {
                lines.Add($"✗ {artifact.Language} · 候选文件存在：文件缺失（{artifact.StagedRelativePath}）。");
                continue;
            }
            foreach (var item in QaPrecheck.Evaluate(staged, document))
                lines.Add($"{(item.Passed ? "✓" : "✗")} {artifact.Language} · {item.Name}：{item.Detail}");
        }
        return CommandResult<IReadOnlyList<string>>.Ok(lines);
    }

    public async Task<CommandResult<HumanVerifiedAssertionDto>> RecordVerifiedFactAsync(Guid packageId,
        HumanVerifiedFactCommand fact, ActorContext actor, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        if (!await db.ReviewPackages.AnyAsync(p => p.Id == packageId, ct))
            return CommandResult<HumanVerifiedAssertionDto>.Rejected(AutomationErrorCodes.NotFound, "找不到审核包。");
        var row = new HumanVerifiedAssertionRow
        {
            ReviewPackageId = packageId, FactKind = fact.FactKind, ValueJson = fact.ValueJson,
            ScopeJson = fact.ScopeJson, Justification = fact.Justification,
            SupportingEvidenceIdsJson = JsonSerializer.Serialize(fact.SupportingEvidenceIds),
            ActorIdentity = actor.ActorId,
        };
        db.HumanVerifiedAssertions.Add(row);
        await db.SaveChangesAsync(ct);
        return CommandResult<HumanVerifiedAssertionDto>.Ok(new HumanVerifiedAssertionDto(row.Id, null,
            row.FactKind, row.ValueJson, row.ScopeJson, row.Justification, fact.SupportingEvidenceIds,
            row.ActorIdentity, row.CreatedAtUtc));
    }

    private async Task<IReadOnlyDictionary<Guid, ReviewDecisionItem>> LatestDecisionsAsync(ManualStudioDbContext db,
        Guid packageId, CancellationToken ct)
    {
        var rows = await db.ReviewOperationDecisions.AsNoTracking()
            .Where(d => d.ReviewPackageId == packageId).OrderBy(d => d.CreatedAtUtc).ToListAsync(ct);
        var map = new Dictionary<Guid, ReviewDecisionItem>();
        foreach (var row in rows)
        {
            if (!Enum.TryParse<ReviewDecisionAction>(row.Action, out var action)) continue;
            var ids = JsonSerializer.Deserialize<List<Guid>>(row.SelectedOperationIdsJson) ?? [];
            if (ids.Count == 0) continue;
            var edited = row.EditedPayloadHash is null
                ? null
                : await _blobs.ReadJsonAsync("review-edit", row.EditedPayloadHash, ct);
            map[ids[0]] = new ReviewDecisionItem(ids[0], action, edited, row.Comment);
        }
        return map;
    }

    /// <summary>Rejected or edited decisions change the document, so the old bytes must never be promoted.</summary>
    private static async Task<string?> HasUnappliedDecisionsAsync(ManualStudioDbContext db, Guid packageId,
        CancellationToken ct)
    {
        var rows = await db.ReviewOperationDecisions.AsNoTracking()
            .Where(d => d.ReviewPackageId == packageId).ToListAsync(ct);
        if (rows.Count == 0) return null;
        var latest = rows.GroupBy(r => r.SelectedOperationIdsJson, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(r => r.CreatedAtUtc).First()).ToList();
        var unapplied = latest.Count(r => r.Action is nameof(ReviewDecisionAction.Reject)
            or nameof(ReviewDecisionAction.AcceptEdited) or nameof(ReviewDecisionAction.RequestRewrite));
        if (unapplied > 0)
            return $"有 {unapplied} 项拒绝或修改后接受的决定尚未应用到草稿；请先「应用决定并重建审核包」，旧审核包不能发布。";
        // A plain accept of a pending-content confirmation only counts when its result exists as draft content:
        // the delivered Word must not still carry the 【待確認】 marker after a person confirmed the text.
        var package = await db.ReviewPackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == packageId, ct);
        if (package is not null
            && JsonSerializer.Deserialize<List<ReviewOperationDto>>(package.OperationsJson) is { } operations
            && operations.Any(o => o.Kind == ChangeOperationKind.ResolveIssue))
        {
            var resolveIssueIds = operations.Where(o => o.Kind == ChangeOperationKind.ResolveIssue)
                .Select(o => o.OperationId).ToHashSet();
            var confirmed = latest.Any(r => r.Action == nameof(ReviewDecisionAction.Accept)
                && JsonSerializer.Deserialize<List<Guid>>(r.SelectedOperationIdsJson) is { } ids
                && ids.Any(resolveIssueIds.Contains));
            if (confirmed)
            {
                var draftId = await db.DraftRevisions.AsNoTracking().Where(r => r.Id == package.DraftRevisionId)
                    .Select(r => (Guid?)r.DraftId).SingleOrDefaultAsync(ct);
                var head = draftId is Guid id ? await db.AutomationDrafts.AsNoTracking()
                    .Where(d => d.Id == id).Select(d => d.CurrentRevisionId ?? Guid.Empty).SingleOrDefaultAsync(ct)
                    : Guid.Empty;
                if (head == package.DraftRevisionId)
                    return "已确认的待确认内容尚未写入草稿；请先「应用决定并重建审核包」，正式发布不能仍带【待確認】标记。";
            }
        }
        return null;
    }

    private static async Task<Guid?> WorkPackageOfDraftAsync(ManualStudioDbContext db, Guid draftId, CancellationToken ct)
    {
        var id = await db.AutomationDrafts.AsNoTracking().Where(d => d.Id == draftId)
            .Select(d => (Guid?)d.WorkPackageId).SingleOrDefaultAsync(ct);
        return id;
    }

    private async Task<CommandResult> PromoteFilesAsync(Guid attemptId, CancellationToken ct)
    {
        await using var db = _factory.Create();
        var attempt = await db.PublicationAttempts.AsNoTracking().SingleAsync(a => a.Id == attemptId, ct);
        if (attempt.Status == nameof(PublicationAttemptStatus.Completed))
            return CommandResult.Already();
        if (attempt.ManualId is null || attempt.DbCommittedAtUtc is null)
            return CommandResult.Permanent(AutomationErrorCodes.PublicationDbCommitted, "发布尚未完成数据库提交。");
        var planJson = await _blobs.ReadJsonAsync("review-plan", attempt.PublicationPlanBlobHash, ct)
            ?? throw new InvalidDataException("发布计划缺失。");
        var plan = JsonSerializer.Deserialize<PublicationPlanDto>(planJson)!;
        var root = await db.OutputRoots.AsNoTracking().SingleAsync(r => r.Id == plan.OutputRootId, ct);
        var artifacts = await db.PublicationArtifacts.Where(a => a.AttemptId == attemptId).ToListAsync(ct);
        foreach (var artifact in artifacts.Where(a => a.State != nameof(PublicationArtifactState.Completed)))
        {
            try
            {
                var staged = FullDataPath(artifact.StagedRelativePath);
                if (!File.Exists(staged) || ByteHash.Sha256File(staged) != artifact.ApprovedArtifactHash)
                    throw new InvalidDataException($"已审 DOCX 缺失或被修改：{artifact.Language}");
                var final = ResolveUnderRoot(root.AuthorizedPath, artifact.FinalRelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(final)!);
                if (File.Exists(final))
                {
                    if (ByteHash.Sha256File(final) == artifact.ApprovedArtifactHash)
                    {
                        artifact.State = nameof(PublicationArtifactState.Completed);
                        await db.SaveChangesAsync(ct);
                        continue;
                    }
                    artifact.State = nameof(PublicationArtifactState.Failed);
                    artifact.LastError = "目标文件已存在且与批准字节不同；保留旧/新两份并进入恢复处理。";
                    await FailAttempt(db, attempt, artifact.LastError, ct);
                    return CommandResult.Permanent(AutomationErrorCodes.PublicationPathConflict, artifact.LastError);
                }
                var temp = final + "." + Guid.NewGuid().ToString("N") + ".part";
                try
                {
                    File.Copy(staged, temp, overwrite: false);
                    if (ByteHash.Sha256File(temp) != artifact.ApprovedArtifactHash)
                        throw new InvalidDataException($"复制后哈希不一致：{artifact.Language}");
                    try
                    {
                        File.Move(temp, final);
                    }
                    catch (IOException) when (File.Exists(final))
                    {
                        if (ByteHash.Sha256File(final) != artifact.ApprovedArtifactHash)
                        {
                            await FailAttempt(db, attempt, "目标文件被其他进程创建且字节不同，保留两份并进入恢复处理。", ct);
                            return CommandResult.Permanent(AutomationErrorCodes.PublicationPathConflict, attempt.LastError!);
                        }
                    }
                }
                finally
                {
                    // Any failure (hash mismatch, sharing violation, cancellation) must not leave a partial file in the
                    // user's output folder; a successful Move has already removed it.
                    if (File.Exists(temp))
                    {
                        try
                        {
                            File.Delete(temp);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // Reported through the attempt below; a leftover .part never becomes a delivered file.
                        }
                    }
                }
                artifact.State = nameof(PublicationArtifactState.Completed);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                artifact.State = nameof(PublicationArtifactState.Failed);
                artifact.LastError = ex.Message;
                await FailAttempt(db, attempt, ex.Message, ct);
                return CommandResult.Transient(AutomationErrorCodes.PublicationRecoveryRequired, ex.Message);
            }
        }
        await using var finish = _factory.Create();
        var row = await finish.PublicationAttempts.SingleAsync(a => a.Id == attemptId, ct);
        row.Status = nameof(PublicationAttemptStatus.Completed);
        row.CompletedAtUtc = DateTime.UtcNow;
        row.RowVersion++;
        var package = await finish.ReviewPackages.SingleAsync(p => p.Id == row.ReviewPackageId, ct);
        package.Status = nameof(ReviewPackageStatus.Published);
        package.RowVersion++;
        // Only now are the bytes really delivered, so only now may the history claim a formal release.
        var snapshotIds = await finish.PublicationSnapshotLinks.AsNoTracking()
            .Where(l => l.AttemptId == attemptId).Select(l => l.ManualSnapshotId).ToListAsync(ct);
        foreach (var snapshotId in snapshotIds)
        {
            var snapshot = await finish.Snapshots.SingleOrDefaultAsync(s => s.Id == snapshotId, ct);
            if (snapshot?.Note is { } note && note.StartsWith(ReleaseRules.PendingFormalNotePrefix, StringComparison.Ordinal))
                snapshot.Note = ReleaseRules.FormalNotePrefix + note[ReleaseRules.PendingFormalNotePrefix.Length..];
        }
        await finish.SaveChangesAsync(ct);
        return CommandResult.Ok();
    }

    /// <summary>A duplicate preparation leaves a complete staging tree that no package refers to; drop it.</summary>
    private static void DeleteStaging(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover staging folder is harmless and must not turn a duplicate into an error.
        }
    }

    private static async Task FailAttempt(ManualStudioDbContext db, PublicationAttemptRow attempt, string message,
        CancellationToken ct)
    {
        attempt.Status = nameof(PublicationAttemptStatus.RecoveryRequired);
        attempt.LastError = message;
        attempt.RowVersion++;
        await db.SaveChangesAsync(ct);
    }

    private async Task<Manual> CreateBusinessManualAsync(ManualStudioDbContext db, DraftRevisionDto draft,
        Guid attemptId, IReadOnlyList<ReviewArtifactDto> artifacts, CancellationToken ct)
    {
        var manual = new Manual
        {
            MachineId = draft.Document.TargetMachineId, Title = draft.Document.Title,
            ManualNo = draft.Document.ManualNo, Version = draft.Document.Version,
            TemplateId = draft.Document.TemplateId, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now,
        };
        db.Manuals.Add(manual);
        await db.SaveChangesAsync(ct);
        var changedNodeKeys = draft.Changes.Select(PayloadNodeKey).Where(k => k is not null).Select(k => k!.Value).ToHashSet();
        var modules = new List<Module>();
        foreach (var node in Flatten(draft.Document.Roots))
        {
            if (node.Content is null) continue;
            var content = node.Content;
            var changed = changedNodeKeys.Contains(node.NodeKey);
            if (!changed && content.LibraryModuleId is int libraryId && await db.Modules.AnyAsync(m => m.Id == libraryId, ct))
            {
                continue;
            }
            var module = new Module
            {
                Key = content.Key + ".auto." + attemptId.ToString("N")[..8],
                Title = content.Title, Type = content.Type, Scope = ModuleScope.Machine, MachineId = manual.MachineId,
                BaseModuleId = content.LibraryModuleId, BaseVersion = content.LibraryVersion,
                Blocks = content.Blocks.Select(b => b.Clone()).ToList(), Condition = content.Condition?.Clone(),
                Version = 1, UpdatedAt = DateTime.Now, UpdatedBy = "automation",
            };
            db.Modules.Add(module);
            modules.Add(module);
        }
        await db.SaveChangesAsync(ct);
        var moduleByNode = modules.ToDictionary(m => m.Key, m => m);
        var moduleIds = new Dictionary<Guid, int>();
        foreach (var node in Flatten(draft.Document.Roots))
        {
            if (node.Content is null) continue;
            if (node.Content.LibraryModuleId is int libraryId && !changedNodeKeys.Contains(node.NodeKey)
                && await db.Modules.AnyAsync(m => m.Id == libraryId, ct))
                moduleIds[node.NodeKey] = libraryId;
            else
                moduleIds[node.NodeKey] = moduleByNode[node.Content.Key + ".auto." + attemptId.ToString("N")[..8]].Id;
        }
        ManualNode? Build(DraftNodeDto node, ManualNode? parent)
        {
            var row = new ManualNode
            {
                ManualId = manual.Id, Parent = parent, ParentId = parent?.Id,
                Kind = node.Kind, Title = node.Title, Numbered = node.Numbered, SortOrder = node.SortOrder,
                Mode = node.Content is null ? NodeMode.Reference
                    : node.Content.LibraryModuleId is not null && !changedNodeKeys.Contains(node.NodeKey)
                        ? NodeMode.Reference : NodeMode.Override,
                ModuleId = moduleIds.GetValueOrDefault(node.NodeKey),
                PinnedVersion = node.Content is null ? null
                    : node.Content.LibraryModuleId is not null && !changedNodeKeys.Contains(node.NodeKey)
                        ? node.Content.LibraryVersion : null,
            };
            db.ManualNodes.Add(row);
            foreach (var child in node.Children.OrderBy(c => c.SortOrder)) row.Children.Add(Build(child, row)!);
            return row;
        }
        foreach (var root in draft.Document.Roots.OrderBy(r => r.SortOrder)) Build(root, null);
        await db.SaveChangesAsync(ct);

        foreach (var artifact in artifacts)
        {
            if (artifact.SnapshotBlobHash is null)
                throw new InvalidDataException($"审核快照缺少内容寻址记录：{artifact.Language}");
            var content = await _blobs.ReadJsonAsync("review-snapshot", artifact.SnapshotBlobHash, ct)
                ?? throw new InvalidDataException($"审核快照缺失：{artifact.Language}");
            if (ByteHash.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(content)) != artifact.SnapshotBlobHash)
                throw new InvalidDataException($"审核快照哈希不一致：{artifact.Language}");
            // Not a formal release yet: the note only becomes 正式版 after the files are promoted (see PromoteFilesAsync).
            var snapshot = new ManualSnapshot
            {
                ManualId = manual.Id, Version = draft.Document.Version, Content = content,
                Note = $"{ReleaseRules.PendingFormalNotePrefix} 自動制冊 {attemptId:D} {artifact.Language}",
            };
            db.Snapshots.Add(snapshot);
            await db.SaveChangesAsync(ct);
            db.PublicationSnapshotLinks.Add(new PublicationSnapshotLinkRow
            { AttemptId = attemptId, ManualSnapshotId = snapshot.Id });
        }
        await db.SaveChangesAsync(ct);
        return manual;
    }

    private static Guid? PayloadNodeKey(ChangeOperationDto change)
    {
        try
        {
            var node = JsonDocument.Parse(change.AfterPayloadJson).RootElement;
            return node.TryGetProperty("NodeKey", out var key) && key.TryGetGuid(out var id) ? id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<DraftNodeDto> Flatten(IReadOnlyList<DraftNodeDto> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Flatten(node.Children)) yield return child;
        }
    }

    private static List<ReviewOperationDto> BuildOperations(DraftRevisionDto draft)
    {
        var operations = draft.Changes.Select(change =>
        {
            var nodeKey = PayloadNodeKey(change);
            var highRisk = change.RiskCodes.Any(r => r is RiskCodes.OppositeAction or RiskCodes.NumericUnitChanged
                or RiskCodes.VoltageAmbiguity or RiskCodes.ManualContentProtected or RiskCodes.SafetySection)
                || change.ReviewRequirement == ReviewRequirement.Blocking;
            return new ReviewOperationDto(change.OperationId, change.Kind, change.Title ?? change.Kind.ToString(),
                change.BeforePreview, change.AfterPreview, change.EvidenceIds, change.RiskCodes,
                change.ReviewRequirement, change.Status, nodeKey, null, !highRisk);
        }).ToList();
        foreach (var issue in draft.Issues.Where(i => i.Blocking))
            operations.Add(new ReviewOperationDto(Guid.NewGuid(), ChangeOperationKind.ResolveIssue,
                issue.Message, null, null, issue.EvidenceId is Guid id ? [id] : [], [], ReviewRequirement.Blocking,
                OperationReviewStatus.NeedsReview, issue.NodeKey, null, false));
        return operations;
    }

    /// <summary>
    /// Everything that changes the rendered bytes: export options plus the live variables and translation memory. Storing
    /// this hash makes "the Word was prepared with these inputs" checkable, so a later variable or translation edit cannot
    /// silently unlock an older, still-incomplete document.
    /// </summary>
    private string ExportOptionsHash(IReadOnlyList<string> languages, ExportPlan plan, string? template, string? logo,
        int machineId, ManualStudioDbContext db)
    {
        var variables = new Dictionary<string, string>(_settings.GlobalVariables(), StringComparer.Ordinal);
        // Machine variables and inherited base-machine variables are render inputs just like global variables. Missing
        // them let a changed machine parameter publish a Word that still showed the old value.
        var lineage = DataHelpers.LoadLineage(db, machineId);
        foreach (var (key, value) in lineage.MergedVariables())
            variables["machine:" + key] = value;
        var translations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var language in languages.Where(l => l != ManualLanguages.Source))
        {
            var rows = db.Translations.AsNoTracking().Where(t => t.Language == language)
                .OrderBy(t => t.SourceHash).Select(t => new { t.SourceHash, t.Text, t.Status }).ToList();
            translations[language] = CanonicalJson.Hash(rows);
        }
        var terms = db.Terms.AsNoTracking().OrderBy(t => t.Id)
            .Select(t => new { t.Source, t.Translations }).ToList();
        translations["terms"] = CanonicalJson.Hash(terms);
        // Path changes matter, but so do bytes at the same path: a replaced template or logo must stale the package too.
        var templateInput = !string.IsNullOrWhiteSpace(template) && File.Exists(template)
            ? (Path: template, Hash: ByteHash.Sha256Hex(File.ReadAllBytes(template)))
            : (Path: template, Hash: (string?)null);
        var logoInput = !string.IsNullOrWhiteSpace(logo) && _assets.Exists(logo)
            ? (Path: logo, Hash: ByteHash.Sha256Hex(File.ReadAllBytes(_assets.GetPath(logo!))))
            : (Path: logo, Hash: (string?)null);
        return CanonicalJson.Hash(new
        {
            languages, plan.OutputRootId, plan.OverwritePolicy, machineId, template = templateInput,
            logo = logoInput, exporter = "DocxExporter/3.5.1", variables, translations,
            renderer = DraftRendering.RendererIdentityHash(),
        });
    }

    private static string PackageHash(DraftRevisionDto draft, string preparedHash, string planHash,
        string qaHash, string exportHash, IReadOnlyList<ReviewArtifactDto> artifacts) =>
        CanonicalJson.Hash(new
        {
            schemaVersion = 1, draft.Id, draft.ContentHash, draft.ChangeSetHash, draft.SourceSetHash,
            draft.KnowledgeReleaseId, preparedHash, planHash, qaHash, exportHash,
            artifacts = artifacts.Select(a => new { a.ArtifactId, a.Language, a.BlobHash, a.ByteLength, a.SnapshotBlobHash }).ToList(),
        });

    private static async Task<ReviewPackageDto> PackageDtoAsync(ManualStudioDbContext db, ReviewPackageRow row,
        CancellationToken ct)
    {
        var artifacts = JsonSerializer.Deserialize<List<ReviewArtifactDto>>(row.ArtifactsJson) ?? [];
        var operations = JsonSerializer.Deserialize<List<ReviewOperationDto>>(row.OperationsJson) ?? [];
        var issues = JsonSerializer.Deserialize<List<ValidationIssue>>(row.IssuesJson) ?? [];
        return new ReviewPackageDto(row.Id, row.DraftRevisionId, row.PackageHash, row.ValidationReportHash,
            row.PreparedArtifactManifestHash, row.PublicationPlanHash, row.QaManifestHash,
            Enum.TryParse<ReviewPackageStatus>(row.Status, out var status) ? status : ReviewPackageStatus.Preparing,
            row.RowVersion, operations, issues, artifacts, row.CreatedAtUtc, artifacts.Count > 0,
            artifacts.All(a => a.VisualQaAvailable));
    }

    private async Task<PublicationAttemptDto> GetAttemptAsync(Guid id, CancellationToken ct)
    {
        await using var db = _factory.Create();
        var row = await db.PublicationAttempts.AsNoTracking().SingleAsync(a => a.Id == id, ct);
        return await AttemptDtoAsync(db, row, ct);
    }

    private static async Task<PublicationAttemptDto> AttemptDtoAsync(ManualStudioDbContext db, PublicationAttemptRow row,
        CancellationToken ct)
    {
        var artifacts = await db.PublicationArtifacts.AsNoTracking().Where(a => a.AttemptId == row.Id).ToListAsync(ct);
        var links = await db.PublicationSnapshotLinks.AsNoTracking().Where(l => l.AttemptId == row.Id)
            .Select(l => l.ManualSnapshotId).ToListAsync(ct);
        return new PublicationAttemptDto(row.Id, row.ReviewPackageId, row.ManualFinalApprovalId, row.ApprovedPackageHash,
            row.ManualId, row.ReleaseVersion,
            Enum.TryParse<PublicationAttemptStatus>(row.Status, out var status) ? status : PublicationAttemptStatus.Staged,
            row.RowVersion, row.CreatedAtUtc, row.DbCommittedAtUtc, row.CompletedAtUtc, row.LastError,
            artifacts.Select(ToDto).ToList(), links,
            row.Status == nameof(PublicationAttemptStatus.RecoveryRequired) ? row.Id.ToString("D") : null);
    }

    private static PublicationArtifactDto ToDto(PublicationArtifactRow row) => new(row.Id, row.AttemptId,
        row.Language, row.Format, row.StagedRelativePath, row.ArchiveBlobHash, row.FinalRelativePath,
        row.ApprovedArtifactHash,
        Enum.TryParse<ExpectedExistingState>(row.ExpectedExistingState, out var state) ? state : ExpectedExistingState.Absent,
        row.ExpectedExistingHash, row.Length,
        Enum.TryParse<PublicationArtifactState>(row.State, out var artifactState) ? artifactState : PublicationArtifactState.Planned,
        row.LastError);

    private static ManualFinalApprovalDto ToDto(ManualFinalApprovalRow row) => new(row.Id, row.ReviewPackageId,
        row.PackageHash, row.DraftRevisionId,
        JsonSerializer.Deserialize<List<Guid>>(row.ApprovedOperationIdsJson) ?? [],
        row.PreparedArtifactManifestHash, row.PublicationPlanHash, row.QaManifestHash,
        row.ActorIdentity, row.ActorDisplayName, row.CreatedAtUtc);

    private static ReviewOperationDecisionDto ToDto(ReviewOperationDecisionRow row) => new(row.Id, row.ReviewPackageId,
        row.PackageHash, Enum.TryParse<ReviewDecisionAction>(row.Action, out var action) ? action : ReviewDecisionAction.Defer,
        JsonSerializer.Deserialize<List<Guid>>(row.SelectedOperationIdsJson) ?? [], row.EditedPayloadHash,
        row.ActorIdentity, row.ActorDisplayName, row.Comment, row.CarriedFromDecisionId, row.CreatedAtUtc);

    private string FullDataPath(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(_paths.Root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.GetFullPath(_paths.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("路径越出数据根目录。");
        return full;
    }

    private static string ResolveUnderRoot(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("发布路径越出授权目录。");
        return full;
    }

    private static string SafeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(value.Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim().Trim('.');
        return safe.Length == 0 ? "manual" : safe;
    }

    private static CommandResult<ReviewPackageDto> FailPackage(string code, string message) =>
        CommandResult<ReviewPackageDto>.Rejected(code, message);

    private static CommandResult<IReadOnlyList<ReviewOperationDecisionDto>> DecisionFail(string code, string message) =>
        CommandResult<IReadOnlyList<ReviewOperationDecisionDto>>.Rejected(code, message);

    private static CommandResult<ApproveAndPublishResult> ApproveFail(string code, string message) =>
        CommandResult<ApproveAndPublishResult>.Rejected(code, message);
}
