using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Automation;
using ManualStudio.Data.Knowledge;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ManualStudio.Tests;

public sealed class KnowledgeReleaseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-release-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly TaskStore _tasks;
    private readonly SourceStore _sources;
    private readonly WorkflowBlobStore _blobs;
    private readonly KnowledgeImportService _import;
    private readonly WorkPackageSummary _package;

    public KnowledgeReleaseTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _tasks = new TaskStore(_factory);
        _sources = new SourceStore(_factory, _paths);
        _blobs = new WorkflowBlobStore(_paths);
        _import = new KnowledgeImportService(_factory, _sources);
        _package = NewPackage().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Published_release_is_auto_applied_and_projects_label_entries()
    {
        var revision = await StoreExplanation("explanation.docx",
        [
            "平台機構",
            "JOG+：按此鍵可使右列橫移伺服寸動前進",
            "JOG-：按此鍵可使右列橫移伺服寸動後退",
        ]);
        var imported = await _import.ImportAsync(revision.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            revision.BlobHash, ActorContext.System("test"));
        Assert.True(imported.IsSuccess, imported.Message);
        var group = (await _import.GetGroupsAsync(null, null, 50)).Value!.Groups.Single(g => g.LabelKey == "jog+");
        var candidate = group.Candidates.Single();
        var decision = await _import.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, KnowledgeDecisionAction.ApproveVariant, null,
                "{\"scopeOwnerKey\":\"builtin\",\"group\":\"平台機構\"}", "审核通过", [candidate.CandidateId]),
        ], new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        Assert.True(decision.IsSuccess, decision.Message);

        var service = new KnowledgeReleaseService(_factory, _blobs);
        var preview = await service.PrepareReleaseAsync([decision.Value![0].Id], null,
            new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        Assert.True(preview.IsSuccess, preview.Message);
        var approval = await service.ApproveReleaseAsync(preview.Value!.Id, preview.Value.PreviewHash,
            preview.Value.CandidateDecisionManifestHash, null, new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        Assert.True(approval.IsSuccess, approval.Message);
        var release = await service.PublishReleaseAsync(approval.Value!.Id, null, new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        Assert.True(release.IsSuccess, release.Message);
        Assert.Equal(KnowledgeReleaseStatus.Published, release.Value!.Status);

        var active = await service.GetActiveReleaseAsync();
        Assert.Equal(release.Value.Id, active.Value!.Id);
        var resolution = await service.ResolveAsync(new LabelQuery("JOG+", null, null, null, null, null, "平台機構",
            [], [], null, release.Value.Id));
        Assert.Equal(LabelResolutionStatus.Unique, resolution.Value!.Status);
        Assert.True(resolution.Value.CanAutoApply);
        Assert.Contains("前進", resolution.Value.Description);

        var wrongDirection = await service.ResolveAsync(new LabelQuery("JOG-", null, null, null, null, null, "平台機構",
            [], [], null, release.Value.Id));
        Assert.DoesNotContain("前進", wrongDirection.Value!.Description ?? "");

        await using var db = _factory.Create();
        var projected = await db.LabelEntries.SingleAsync(l => l.Label == "JOG+");
        Assert.Contains("前進", projected.Description);
        Assert.Equal(1, await db.KnowledgeReleases.CountAsync(r => r.Status == nameof(KnowledgeReleaseStatus.Published)));
    }

    [Fact]
    public async Task Publish_failure_rolls_back_authority_release_and_projection()
    {
        var revision = await StoreExplanation("explanation.docx", ["機構", "JOG+：按此鍵可使右列橫移伺服寸動前進"]);
        var imported = await _import.ImportAsync(revision.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            revision.BlobHash, ActorContext.System("test"));
        var group = (await _import.GetGroupsAsync(null, null, 50)).Value!.Groups.Single(g => g.LabelKey == "jog+");
        var candidate = group.Candidates.Single();
        var decision = await _import.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, KnowledgeDecisionAction.ApproveVariant, null,
                "{\"scopeOwnerKey\":\"machine:1\",\"group\":\"機構\"}", "审核通过", [candidate.CandidateId]),
        ], new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        var service = new KnowledgeReleaseService(_factory, _blobs);
        var preview = await service.PrepareReleaseAsync([decision.Value![0].Id], null,
            new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        var approval = await service.ApproveReleaseAsync(preview.Value!.Id, preview.Value.PreviewHash,
            preview.Value.CandidateDecisionManifestHash, null, new ActorContext(ActorKind.Human, "reviewer", "审核员"));

        var failing = new KnowledgeReleaseService(_factory, _blobs, () => throw new IOException("模拟数据库提交失败"));
        var failed = await failing.PublishReleaseAsync(approval.Value!.Id, null,
            new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        Assert.False(failed.IsSuccess);

        await using (var db = _factory.Create())
        {
            Assert.Equal(0, await db.KnowledgeReleases.CountAsync());
            Assert.Equal(0, await db.KnowledgeReleaseEntries.CountAsync());
            Assert.Null((await db.KnowledgeChannels.SingleOrDefaultAsync())?.ActiveReleaseId);
            Assert.Equal(0, await db.LabelEntries.CountAsync(l => l.Label == "JOG+"));
        }

        var retry = await new KnowledgeReleaseService(_factory, _blobs)
            .PublishReleaseAsync(approval.Value.Id, null, new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        Assert.True(retry.IsSuccess, retry.Message);
    }

    [Fact]
    public async Task Legacy_import_records_only_known_fields_and_never_fabricates_an_approval()
    {
        await using (var db = _factory.Create())
        {
            db.LabelEntries.Add(new LabelEntry
            {
                Label = "吸真空", Description = "按此鍵可使手臂進入真空狀態", Aliases = ["吸真空"],
                History = [new LabelHistory(new DateTime(2024, 1, 2), "legacy-user", "舊說明")],
            });
            db.LabelPatterns.Add(new LabelPattern { Regex = "^(.+?)伸$", Template = "按此鍵可使{1}伸出。", Kind = ElementKind.Button });
            await db.SaveChangesAsync();
        }

        var service = new KnowledgeReleaseService(_factory, _blobs);
        var imported = await service.ImportLegacyAsync(new ActorContext(ActorKind.Migration, "migration", "迁移"));
        Assert.True(imported.IsSuccess, imported.Message);
        Assert.Equal(KnowledgeReleaseStatus.LegacyImported, imported.Value!.Status);
        Assert.Null(imported.Value.ApprovalId);
        Assert.Null(imported.Value.PublishedBy);

        await using (var db = _factory.Create())
        {
            var revision = await db.KnowledgeEntryRevisions.SingleAsync(r => r.RawLabel == "吸真空");
            Assert.Equal(nameof(KnowledgeVerificationState.UnreviewedLegacy), revision.VerificationState);
            Assert.Equal(nameof(KnowledgeOrigin.LegacyImport), revision.Origin);
            Assert.Contains("legacyHistory", revision.ParametersJson);
            Assert.Equal(0, await db.KnowledgeReleaseApprovals.CountAsync());
            Assert.Null((await db.KnowledgeReleases.SingleAsync()).ApprovalId);
        }

        var resolution = await service.ResolveAsync(new LabelQuery("吸真空", null, null, null, null, null, null, [], [], null,
            imported.Value.Id));
        Assert.Equal(LabelResolutionStatus.Unique, resolution.Value!.Status);
        Assert.False(resolution.Value.CanAutoApply);
    }

    [Fact]
    public async Task Alias_collision_with_active_release_is_rejected()
    {
        var activeRelease = await SeedPublishedEntries(("JOG+", "按此鍵可使右列橫移伺服寸動前進"),
            ("JOG-", "按此鍵可使右列橫移伺服寸動後退"));
        var revision = await StoreExplanation("explanation.docx", ["機構", "JOG-：按此鍵可使右列橫移伺服寸動後退"]);
        await _import.ImportAsync(revision.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            revision.BlobHash, ActorContext.System("test"));
        var group = (await _import.GetGroupsAsync(null, null, 50)).Value!.Groups.Single(g => g.LabelKey == "jog-");
        var candidate = group.Candidates.Single();
        var decision = await _import.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, KnowledgeDecisionAction.AddAlias, "JOG+",
                "{\"scopeOwnerKey\":\"builtin\"}", "加入别名", [candidate.CandidateId]),
        ], new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        Assert.True(decision.IsSuccess, decision.Message);
        var preview = await new KnowledgeReleaseService(_factory, _blobs).PrepareReleaseAsync(
            [decision.Value![0].Id], activeRelease, new ActorContext(ActorKind.Human, "reviewer", "审核员"));
        Assert.False(preview.IsSuccess);
        Assert.Equal(AutomationErrorCodes.KnowledgeAliasConflict, preview.ErrorCode);
    }

    [Fact]
    public async Task A_decision_that_drops_candidate_conditions_cannot_publish_a_generic_entry()
    {
        var revision = await StoreExplanation("ctx.docx", ["平台機構", "JOG+：按此鍵可使右列橫移伺服寸動前進"]);
        await _import.ImportAsync(revision.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            revision.BlobHash, ActorContext.System("test"));
        var group = (await _import.GetGroupsAsync(null, null, 50)).Value!.Groups.Single(g => g.LabelKey == "jog+");

        var bare = await _import.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, KnowledgeDecisionAction.ApproveVariant, null,
                "{\"scopeOwnerKey\":\"builtin\"}", "丢弃来源条件", [group.Candidates.First().CandidateId]),
        ], Human());
        Assert.True(bare.IsSuccess, bare.Message);
        var blocked = await new KnowledgeReleaseService(_factory, _blobs).PrepareReleaseAsync(
            [bare.Value![0].Id], null, Human());
        Assert.False(blocked.IsSuccess);
        Assert.Equal(AutomationErrorCodes.KnowledgeMissingContext, blocked.ErrorCode);

        // The fixed review page merges the candidate conditions (heading→group) into the decision scope.
        var scoped = await _import.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion + 1, KnowledgeDecisionAction.ApproveVariant, null,
                "{\"scopeOwnerKey\":\"builtin\",\"group\":\"平台機構\"}", "保留来源条件", [group.Candidates.First().CandidateId]),
        ], Human());
        Assert.True(scoped.IsSuccess, scoped.Message);
        var preview = await new KnowledgeReleaseService(_factory, _blobs).PrepareReleaseAsync(
            [scoped.Value![0].Id], null, Human());
        Assert.True(preview.IsSuccess, preview.Message);
        var release = await PublishAsync(new KnowledgeReleaseService(_factory, _blobs), null, [scoped.Value![0].Id]);
        var elsewhere = await new KnowledgeReleaseService(_factory, _blobs).ResolveAsync(
            new LabelQuery("JOG+", null, null, null, null, null, "手臂機構", [], [], null, release!.Id));
        Assert.Equal(LabelResolutionStatus.NoMatch, elsewhere.Value!.Status);
    }

    [Fact]
    public async Task Scope_null_and_duplicate_release_versions_are_rejected_by_the_database()
    {
        await using (var db = _factory.Create())
        {
            var entry = new KnowledgeEntryRow { Kind = "Label" };
            db.KnowledgeEntries.Add(entry);
            await db.SaveChangesAsync();
            db.KnowledgeEntryRevisions.Add(new KnowledgeEntryRevisionRow
            {
                EntryId = entry.Id, RevisionNo = 1, RawLabel = "x", LabelKey = "x",
                ScopeOwnerKey = null!, ContentHash = "h",
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        await using (var db = _factory.Create())
        {
            db.KnowledgeReleases.Add(new KnowledgeReleaseRow { Version = 1, Status = "Published" });
            db.KnowledgeReleases.Add(new KnowledgeReleaseRow { Version = 1, Status = "Published" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task Incremental_release_keeps_untouched_entries_and_a_pinned_release_still_resolves()
    {
        var first = await StoreExplanation("first.docx", ["機構", "OLD_A：說明甲", "OLD_B：說明乙"]);
        await _import.ImportAsync(first.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            first.BlobHash, ActorContext.System("test"));
        var decisions = new List<Guid>();
        foreach (var group in (await _import.GetGroupsAsync(null, null, 50)).Value!.Groups
                     .Where(g => g.LabelKey is "old_a" or "old_b"))
        {
            var candidate = group.Candidates.First();
            var decision = await _import.SubmitDecisionsAsync([
                new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, KnowledgeDecisionAction.ApproveVariant, null,
                    "{\"scopeOwnerKey\":\"builtin\",\"group\":\"機構\"}", "接受", [candidate.CandidateId]),
            ], Human());
            Assert.True(decision.IsSuccess, decision.Message);
            decisions.Add(decision.Value![0].Id);
        }
        var service = new KnowledgeReleaseService(_factory, _blobs);
        var releaseOne = await PublishAsync(service, null, decisions);
        Assert.NotNull(releaseOne);

        var second = await StoreExplanation("second.docx", ["機構", "NEW_C：說明丙"]);
        await _import.ImportAsync(second.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            second.BlobHash, ActorContext.System("test"));
        var newGroup = (await _import.GetGroupsAsync(null, null, 50)).Value!.Groups.Single(g => g.LabelKey == "new_c");
        var newDecision = await _import.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(newGroup.GroupId, newGroup.GroupVersion, KnowledgeDecisionAction.ApproveVariant,
                null, "{\"scopeOwnerKey\":\"builtin\",\"group\":\"機構\"}", "接受", [newGroup.Candidates.First().CandidateId]),
        ], Human());
        var releaseTwo = await PublishAsync(service, releaseOne!.Id, [newDecision.Value![0].Id]);
        Assert.NotNull(releaseTwo);

        // The second release is a delta: entries it did not touch are still published.
        var revisions = (await service.GetRevisionsAsync(releaseTwo!.Id)).Value!;
        Assert.Contains(revisions, r => r.LabelKey == "old_a");
        Assert.Contains(revisions, r => r.LabelKey == "old_b");
        Assert.Contains(revisions, r => r.LabelKey == "new_c");

        // A task pinned to the first release must still resolve within it, not against the newer active release.
        var pinned = await service.ResolveAsync(new LabelQuery("OLD_A", null, null, null, null, null, "機構", [], [], null,
            releaseOne.Id));
        Assert.Equal(LabelResolutionStatus.Unique, pinned.Value!.Status);
    }

    [Fact]
    public async Task Linking_an_existing_entry_binds_evidence_without_rewriting_the_explanation()
    {
        var activeRelease = await SeedPublishedEntries(("JOG+", "舊說明：前進"));
        var revision = await StoreExplanation("link.docx", ["機構", "JOG+：新說明：後退"]);
        await _import.ImportAsync(revision.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            revision.BlobHash, ActorContext.System("test"));
        var group = (await _import.GetGroupsAsync(null, null, 50)).Value!.Groups.Single(g => g.LabelKey == "jog+");
        var decision = await _import.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, KnowledgeDecisionAction.LinkExisting, null,
                "{\"scopeOwnerKey\":\"builtin\"}", "只绑定来源", [group.Candidates.First().CandidateId]),
        ], Human());
        Assert.True(decision.IsSuccess, decision.Message);
        var service = new KnowledgeReleaseService(_factory, _blobs);
        var published = await PublishAsync(service, activeRelease, [decision.Value![0].Id]);
        Assert.NotNull(published);

        var revisions = (await service.GetRevisionsAsync(published!.Id)).Value!;
        var jog = revisions.Single(r => r.RawLabel == "JOG+");
        Assert.Equal("舊說明：前進", jog.Description);
        await using var db = _factory.Create();
        Assert.True(await db.KnowledgeEvidenceBindings.AnyAsync(b => b.EntryRevisionId == jog.Id));
    }

    [Fact]
    public async Task Reuse_requires_the_same_privacy_class_and_authority_scope()
    {
        var path = Path.Combine(_root, "same.docx");
        CreateDocx(path, ["機構", "X：說明"]);

        async Task<SourceRevisionSummary> Store(SourcePrivacyClass privacy, string name)
        {
            await using var stream = File.OpenRead(path);
            var stored = await _sources.StoreAsync(_package.Id, name, SourceRole.ExplanationSource,
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document", stream, privacy, "{}",
                ActorContext.System("test"));
            Assert.True(stored.IsSuccess, stored.Message);
            return stored.Value!;
        }

        var normal = await Store(SourcePrivacyClass.Normal, "same-normal.docx");
        var sameNormal = await Store(SourcePrivacyClass.Normal, "same-normal-again.docx");
        Assert.Equal(normal.SourceRevisionId, sameNormal.SourceRevisionId);

        // Raising the privacy class must never inherit the earlier Normal revision.
        var restricted = await Store(SourcePrivacyClass.Restricted, "same-restricted.docx");
        Assert.NotEqual(normal.SourceRevisionId, restricted.SourceRevisionId);
        await using var db = _factory.Create();
        Assert.Equal(nameof(SourcePrivacyClass.Restricted),
            (await db.SourceRevisions.SingleAsync(r => r.Id == restricted.SourceRevisionId)).PrivacyClass);
    }

    [Fact]
    public async Task A_context_only_release_never_falls_back_to_the_unscoped_compatibility_row()
    {
        var revision = await StoreExplanation("ctx.docx", ["機構", "JOG-：按此鍵可使右列橫移伺服寸動後退"]);
        await _import.ImportAsync(revision.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            revision.BlobHash, ActorContext.System("test"));
        var group = (await _import.GetGroupsAsync(null, null, 50)).Value!.Groups.Single(g => g.LabelKey == "jog-");
        var decision = await _import.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, KnowledgeDecisionAction.ApproveVariant, null,
                "{\"scopeOwnerKey\":\"builtin\",\"group\":\"手臂機構\"}", "只适用该机构", [group.Candidates.First().CandidateId]),
        ], Human());
        Assert.True(decision.IsSuccess, decision.Message);
        var service = new KnowledgeReleaseService(_factory, _blobs);
        var published = await PublishAsync(service, null, [decision.Value![0].Id]);
        Assert.NotNull(published);

        await using var db = _factory.Create();
        Assert.True(await db.LabelEntries.AnyAsync(l => l.Label == "JOG-"));
        // The compatibility table holds the projection, but the legacy matcher must not present a machine-specific
        // explanation as a generic one.
        var matcher = new ManualStudio.Data.Services.LabelService(_factory).Matcher();
        Assert.Null(matcher.FindExact("JOG-", null));
    }

    [Fact]
    public async Task Decision_read_back_is_scoped_to_the_selected_source()
    {
        var first = await StoreExplanation("first-source.docx", ["機構", "AAA：說明甲"]);
        await _import.ImportAsync(first.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            first.BlobHash, ActorContext.System("test"));
        var groupA = (await _import.GetGroupsAsync(null, null, 50)).Value!.Groups.Single(g => g.LabelKey == "aaa");
        var decisionA = await _import.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(groupA.GroupId, groupA.GroupVersion, KnowledgeDecisionAction.ApproveVariant, null,
                "{\"scopeOwnerKey\":\"builtin\",\"group\":\"機構\"}", "接受甲", [groupA.Candidates.First().CandidateId]),
        ], Human());

        var second = await StoreExplanation("second-source.docx", ["機構", "BBB：說明乙"]);
        await _import.ImportAsync(second.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            second.BlobHash, ActorContext.System("test"));
        var groupB = (await _import.GetGroupsAsync(null, null, 50)).Value!.Groups.Single(g => g.LabelKey == "bbb");
        await _import.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(groupB.GroupId, groupB.GroupVersion, KnowledgeDecisionAction.ApproveVariant, null,
                "{\"scopeOwnerKey\":\"builtin\",\"group\":\"機構\"}", "接受乙", [groupB.Candidates.First().CandidateId]),
        ], Human());

        var scoped = await _import.GetDecisionsAsync(
            "{\"publishableOnly\":true,\"sourceRevisionId\":\"" + first.SourceRevisionId + "\"}", null, 50);
        Assert.True(scoped.IsSuccess, scoped.Message);
        var only = Assert.Single(scoped.Value!.Decisions);
        Assert.Equal(decisionA.Value![0].Id, only.DecisionId);

        var all = await _import.GetDecisionsAsync("{\"publishableOnly\":true}", null, 50);
        Assert.Equal(2, all.Value!.Decisions.Count);
    }

    private static async Task<KnowledgeReleaseDto?> PublishAsync(KnowledgeReleaseService service, Guid? expectedActive,
        IReadOnlyList<Guid> decisionIds)
    {
        var actor = new ActorContext(ActorKind.Human, "reviewer", "审核员");
        var preview = await service.PrepareReleaseAsync(decisionIds, expectedActive, actor);
        Assert.True(preview.IsSuccess, preview.Message);
        var approval = await service.ApproveReleaseAsync(preview.Value!.Id, preview.Value.PreviewHash,
            preview.Value.CandidateDecisionManifestHash, expectedActive, actor);
        Assert.True(approval.IsSuccess, approval.Message);
        var release = await service.PublishReleaseAsync(approval.Value!.Id, expectedActive, actor);
        Assert.True(release.IsSuccess, release.Message);
        return release.Value;
    }

    private static ActorContext Human() => new(ActorKind.Human, "reviewer", "审核员");

    private async Task<Guid> SeedPublishedEntries(params (string Label, string Description)[] entries)
    {
        await using var db = _factory.Create();
        var release = new KnowledgeReleaseRow
        {
            Version = 1, Status = nameof(KnowledgeReleaseStatus.Published), ManifestHash = "seed",
        };
        db.KnowledgeReleases.Add(release);
        foreach (var (label, description) in entries)
        {
            var entry = new KnowledgeEntryRow { Kind = "Label" };
            var revision = new KnowledgeEntryRevisionRow
            {
                EntryId = entry.Id, RevisionNo = 1, RawLabel = label, LabelKey = ManualStudio.Language.TextMatching.Normalize(label),
                Description = description, ScopeOwnerKey = "builtin", Language = "zh-TW",
                VerificationState = nameof(KnowledgeVerificationState.Approved),
                Origin = nameof(KnowledgeOrigin.CandidateReview),
                ContentHash = CanonicalJson.Hash(new { label, description }),
            };
            db.KnowledgeEntries.Add(entry);
            db.KnowledgeEntryRevisions.Add(revision);
            db.KnowledgeReleaseEntries.Add(new KnowledgeReleaseEntryRow
            {
                ReleaseId = release.Id, EntryId = entry.Id, EntryRevisionId = revision.Id,
            });
        }
        db.KnowledgeChannels.Add(new KnowledgeChannelRow { Name = "default", ActiveReleaseId = release.Id });
        await db.SaveChangesAsync();
        return release.Id;
    }

    [Fact]
    public void Ocr_merger_keeps_duplicate_buttons_at_different_positions()
    {
        var ocr = new List<OcrText>
        {
            new("JOG+", 0.9, new PixelBox(10, 10, 40, 20)),
            new("JOG+", 0.9, new PixelBox(200, 10, 40, 20)),
            new("JOG+", 0.8, new PixelBox(11, 11, 40, 20)),
        };
        var result = ManualStudio.Ocr.ScreenOcrMerger.Merge([], ocr,
            new ManualStudio.Language.LabelMatcher([], []), null, []);
        Assert.Equal(2, result.Candidates.Count);
        Assert.Equal(new[] { 10, 200 }, result.Candidates.Select(c => c.Text.Box.X).OrderBy(x => x));

        var elements = new List<ScreenElement>
        {
            new() { Label = "JOG+" }, new() { Label = "JOG+", Group = "平台機構" },
        };
        var paired = ManualStudio.Ocr.ScreenOcrMerger.Merge(elements, ocr,
            new ManualStudio.Language.LabelMatcher([], []), null, []);
        Assert.Equal(2, paired.Elements.Count);
        Assert.All(paired.Elements, e => Assert.NotNull(e.Box));
        Assert.NotEqual(paired.Elements[0].Box, paired.Elements[1].Box);
    }

    private async Task<WorkPackageSummary> NewPackage()
    {
        await using (var db = _factory.Create())
        {
            db.Machines.Add(new Machine { Code = "T-01", Name = "測試機" });
            await db.SaveChangesAsync();
        }
        var machineId = await MachineId("T-01");
        var output = await _tasks.EnsureOutputRootAsync("输出", Path.Combine(_root, "exports"));
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("知识发布测试", machineId, null, ["zh-TW"], null,
            output.Id, "{}"), ActorContext.System("test"));
        Assert.True(created.IsSuccess, created.Message);
        return created.Value!;
    }

    private async Task<int> MachineId(string code)
    {
        await using var db = _factory.Create();
        return await db.Machines.Where(m => m.Code == code).Select(m => m.Id).SingleAsync();
    }

    private async Task<SourceRevisionSummary> StoreExplanation(string name, IReadOnlyList<string> lines)
    {
        var path = Path.Combine(_root, name);
        CreateDocx(path, lines);
        await using var stream = File.OpenRead(path);
        var stored = await _sources.StoreAsync(_package.Id, name, SourceRole.ExplanationSource,
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document", stream,
            SourcePrivacyClass.Restricted, "{}", ActorContext.System("test"));
        Assert.True(stored.IsSuccess, stored.Message);
        return stored.Value!;
    }

    private static void CreateDocx(string path, IReadOnlyList<string> lines)
    {
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var body = new Body();
        main.Document = new Document(body);
        foreach (var line in lines) body.Append(new Paragraph(new Run(new Text(line))));
        main.Document.Save();
    }
}
