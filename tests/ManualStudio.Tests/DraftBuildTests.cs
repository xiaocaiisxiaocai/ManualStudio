using System.Text.Json;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Automation.Contracts.Stages;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Automation;
using ManualStudio.Data.Knowledge;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ManualStudio.Tests;

public sealed class DraftBuildTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-draft-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly TaskStore _tasks;
    private readonly WorkflowBlobStore _blobs;

    public DraftBuildTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _tasks = new TaskStore(_factory);
        _blobs = new WorkflowBlobStore(_paths);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Approved_unique_knowledge_fills_empty_descriptions_and_binds_revision()
    {
        await SeedKnowledge("JOG+", "按此鍵可使右列橫移伺服寸動前進", "平台機構", KnowledgeVerificationState.Approved);
        var (package, run) = await SeedTaskAndStart(ScreenModule("JOG+", "", "平台機構"));
        var service = NewDraftService();
        var built = await service.BuildAsync(package.Id, run.RunId, ["zh-TW"]);
        Assert.True(built.IsSuccess, built.Message);
        var draft = built.Value!;
        var element = draft.Document.Roots.Single().Children.Single().Content!.Blocks.OfType<ScreenBlock>()
            .Single().Elements.Single();
        Assert.Equal("按此鍵可使右列橫移伺服寸動前進", element.Description);
        var change = draft.Changes.Single(c => c.Kind == ChangeOperationKind.FillElementDescription);
        Assert.Equal(OperationReviewStatus.AutoAcceptedForDraft, change.Status);
        Assert.DoesNotContain(change.RiskCodes, r => r == RiskCodes.ManualContentProtected);
        await using var db = _factory.Create();
        var binding = await db.ElementKnowledgeBindings.SingleAsync(b => b.DraftRevisionId == draft.Id);
        Assert.Equal(nameof(OperationReviewStatus.AutoAcceptedForDraft), binding.ReviewState);
    }

    [Fact]
    public async Task Existing_manual_description_is_never_overwritten_and_diff_is_needs_review()
    {
        await SeedKnowledge("JOG+", "库中新说明", null, KnowledgeVerificationState.Approved);
        var (package, run) = await SeedTaskAndStart(ScreenModule("JOG+", "人工已修改说明", null));
        var built = await NewDraftService().BuildAsync(package.Id, run.RunId, ["zh-TW"]);
        var draft = built.Value!;
        var element = draft.Document.Roots.Single().Children.Single().Content!.Blocks.OfType<ScreenBlock>()
            .Single().Elements.Single();
        Assert.Equal("人工已修改说明", element.Description);
        var change = draft.Changes.Single(c => c.Kind == ChangeOperationKind.FillElementDescription);
        Assert.Equal(OperationReviewStatus.NeedsReview, change.Status);
        Assert.Contains(RiskCodes.ManualContentProtected, change.RiskCodes);
        await using var db = _factory.Create();
        Assert.Equal(0, await db.ElementKnowledgeBindings.CountAsync(b => b.DraftRevisionId == draft.Id));
    }

    [Fact]
    public async Task Legacy_unreviewed_knowledge_fills_draft_but_stays_needs_review()
    {
        await SeedKnowledge("JOG+", "旧库说明", null, KnowledgeVerificationState.UnreviewedLegacy);
        var (package, run) = await SeedTaskAndStart(ScreenModule("JOG+", "", null));
        var built = await NewDraftService().BuildAsync(package.Id, run.RunId, ["zh-TW"]);
        var draft = built.Value!;
        var element = draft.Document.Roots.Single().Children.Single().Content!.Blocks.OfType<ScreenBlock>()
            .Single().Elements.Single();
        Assert.Equal("旧库说明", element.Description);
        Assert.Equal(OperationReviewStatus.NeedsReview,
            draft.Changes.Single(c => c.Kind == ChangeOperationKind.FillElementDescription).Status);
        await using var db = _factory.Create();
        Assert.Equal(nameof(OperationReviewStatus.NeedsReview),
            (await db.ElementKnowledgeBindings.SingleAsync(b => b.DraftRevisionId == draft.Id)).ReviewState);
    }

    [Fact]
    public async Task Machine_override_wins_and_rebuild_reuses_unchanged_node_keys()
    {
        await SeedKnowledge("JOG+", "说明", null, KnowledgeVerificationState.Approved);
        var (package, run) = await SeedTaskAndStart(ScreenModule("JOG+", "", null));
        var service = NewDraftService();
        var first = await service.BuildAsync(package.Id, run.RunId, ["zh-TW"]);
        Assert.True(first.IsSuccess, first.Message);

        await using (var db = _factory.Create())
        {
            var machineId = package.TargetMachineId;
            var builtin = await db.Modules.SingleAsync(m => m.Key == "screen.main");
            var overrideModule = new Module
            {
                Key = builtin.Key, Title = "机型专用画面", Type = ModuleType.Screen, Scope = ModuleScope.Machine,
                MachineId = machineId,
                Blocks = [new ScreenBlock { Elements = [new ScreenElement { Label = "JOG+", Group = "平台機構" }] }],
            };
            db.Modules.Add(overrideModule);
            await db.SaveChangesAsync();
        }

        var second = await service.BuildAsync(package.Id, run.RunId, ["zh-TW"]);
        Assert.True(second.IsSuccess, second.Message);
        Assert.Equal(2, second.Value!.RevisionNo);
        var firstModuleNode = first.Value!.Document.Roots.Single().Children.Single();
        var secondModuleNode = second.Value.Document.Roots.Single().Children.Single();
        Assert.Equal("机型专用画面", secondModuleNode.Title);
        Assert.Equal(firstModuleNode.NodeKey, secondModuleNode.NodeKey);
        Assert.Equal(first.Value.Document.Roots.Single().NodeKey, second.Value.Document.Roots.Single().NodeKey);
        Assert.Equal(package.TargetMachineId, second.Value.Document.TargetMachineId);
    }

    [Fact]
    public async Task The_same_screen_module_referenced_twice_keeps_two_independent_instances()
    {
        await SeedKnowledge("JOG+", "庫中說明", null, KnowledgeVerificationState.Approved);
        var (package, run) = await SeedTaskAndStart(ScreenModule("JOG+", "", null), duplicateModule: true);
        var service = NewDraftService();
        var built = await service.BuildAsync(package.Id, run.RunId, ["zh-TW"]);
        Assert.True(built.IsSuccess, built.Message);
        var draft = built.Value!;
        await using (var db = _factory.Create())
            Assert.Equal(2, await db.ElementKnowledgeBindings.CountAsync(b => b.DraftRevisionId == draft.Id));

        var operations = draft.Changes.Where(c => c.Kind == ChangeOperationKind.FillElementDescription).ToList();
        Assert.Equal(2, operations.Count);
        var first = operations[0];
        var operationDtos = operations.Select(o => new ReviewOperationDto(o.OperationId, o.Kind, o.Title ?? "",
            o.BeforePreview, o.AfterPreview, o.EvidenceIds, o.RiskCodes, o.ReviewRequirement, o.Status)).ToList();
        var decisions = new Dictionary<Guid, ReviewDecisionItem>
        {
            [first.OperationId] = new ReviewDecisionItem(first.OperationId, ReviewDecisionAction.Reject, null, "其一不符"),
        };

        var applied = await service.ApplyDecisionsAsync(draft.Id, draft.ContentHash, operationDtos, decisions);
        Assert.True(applied.IsSuccess, applied.Message);
        var elements = applied.Value!.Document.Roots.Single().Children
            .SelectMany(child => child.Content!.Blocks.OfType<ScreenBlock>())
            .SelectMany(block => block.Elements).ToList();
        Assert.Equal(2, elements.Count);
        Assert.Equal("", elements[0].Description);
        Assert.Equal("庫中說明", elements[1].Description);
    }

    [Fact]
    public void Conflicting_voltages_stay_pending_unless_human_verified_uses_are_supplied()
    {
        var claims = new List<TypedClaim>
        {
            new("voltage", "220", "V", SemanticRole.Unknown, "{}", [Guid.NewGuid()], "regex", "未说明用途"),
            new("voltage", "380", "V", SemanticRole.Unknown, "{}", [Guid.NewGuid()], "regex", "未说明用途"),
        };
        var unresolved = ProfileStage.Resolve(claims, "{}", "CSLF-200HC");
        Assert.Contains(unresolved.Issues, i => i.Code == AutomationErrorCodes.FactConflict && i.Blocking);
        Assert.Equal(2, unresolved.Facts.Count(f => f.Field == "voltage"));

        var verifiedSpec = JsonSerializer.Serialize(new
        {
            targetModel = "CSLF-200HC",
            facts = new object[]
            {
                new { field = "voltage", value = "220", unit = "V", role = "MainsSupply", verified = true },
                new { field = "voltage", value = "380", unit = "V", role = "ControlSupply", verified = true },
            },
        });
        var resolved = ProfileStage.Resolve(claims, verifiedSpec, "CSLF-200HC");
        Assert.DoesNotContain(resolved.Issues, i => i.Code == AutomationErrorCodes.FactConflict && i.Blocking);
        Assert.Contains(resolved.Facts, f => f.Role == SemanticRole.MainsSupply && f.Verification == VerificationState.HumanVerified);
        Assert.Contains(resolved.Facts, f => f.Role == SemanticRole.ControlSupply && f.Verification == VerificationState.HumanVerified);
    }

    [Fact]
    public void Model_mapping_requires_explicit_targets_and_keeps_composite_and_th_suffix()
    {
        var claims = new List<TypedClaim>
        {
            new("model", "CSL/UF-2200HD", null, SemanticRole.TargetModel, "{}", [Guid.NewGuid()], "regex", null),
            new("model", "CSLF-200HD", null, SemanticRole.TargetModel, "{}", [Guid.NewGuid()], "regex", null),
            new("model", "CSUF-200HD", null, SemanticRole.TargetModel, "{}", [Guid.NewGuid()], "regex", null),
            new("model", "CSLR-6606(TH)", null, SemanticRole.TargetModel, "{}", [Guid.NewGuid()], "regex", null),
        };
        var spec = JsonSerializer.Serialize(new
        {
            targetModel = "CSLF-200HC+CSUF-200HC",
            mappings = new Dictionary<string, string>
            {
                ["CSL/UF-2200HD"] = "CSLF-200HC+CSUF-200HC",
                ["CSLF-200HD"] = "CSLF-200HC",
                ["CSUF-200HD"] = "CSUF-200HC",
                ["CSLR-6606(TH)"] = "CSLR-605C",
            },
        });
        var profile = ProfileStage.Resolve(claims, spec, "CSLF-200HC+CSUF-200HC");
        Assert.Equal(4, profile.Mappings.Count);
        Assert.Contains(profile.Mappings, m => m.SourceModel == "CSLF-200HD" && m.TargetModel == "CSLF-200HC");
        Assert.Contains(profile.Mappings, m => m.SourceModel == "CSLR-6606(TH)" && m.TargetModel == "CSLR-605C");
        Assert.Equal("CSLF-200HC+CSUF-200HC", profile.TargetModel);
    }

    [Fact]
    public void Ai_changes_to_safety_sections_are_blocking()
    {
        var nodeKey = Guid.NewGuid();
        var document = new DraftDocument(1, "手冊", "NO", "1.0", null, ["zh-TW"],
        [
            new DraftNodeDto(nodeKey, NodeKind.Module, "安全說明", true, 0, null, "safety.basic", null, null,
                NodeMode.Reference, new DraftModuleContent("safety.basic", "安全說明", ModuleType.Text,
                    [new ParagraphBlock { Text = "安全內容" }]), []),
        ], new Dictionary<string, string>(), "{}", null, null, null);
        var change = new ChangeOperationDto(Guid.NewGuid(), ChangeOperationKind.ReplaceBlock, "{}", null,
            JsonSerializer.Serialize(new { NodeKey = nodeKey }), [], ChangeOrigin.Ai, ReviewRequirement.NeedsReview,
            [], OperationReviewStatus.Proposed);
        var report = DraftValidator.Validate(Guid.NewGuid(), document, [change]);
        Assert.Contains(report.Issues, i => i.Code == AutomationErrorCodes.ReviewBlocked && i.Blocking);
    }

    [Fact]
    public void Translation_stage_only_uses_reviewed_entries_and_preserves_tokens_and_numbers()
    {
        var source = new[] { "壓力 {設定值} 為 0.5 MPa", "未翻译句子" };
        var memory = new Dictionary<string, string>
        {
            [source[0]] = "Pressure {設定值} is 0.5 MPa",
            [source[1]] = "TOO LATE",
        };
        var snapshot = TranslationStage.Build("en", source, memory, new HashSet<string> { source[0] }, ["{設定值}"]);
        Assert.Equal("Pressure {設定值} is 0.5 MPa", snapshot.ReviewedBySource[source[0]]);
        Assert.DoesNotContain(source[1], snapshot.ReviewedBySource.Keys);
        Assert.Contains(snapshot.Issues, i => i.Code == "translation.missing");

        var broken = TranslationStage.Build("en", [source[0]], new Dictionary<string, string>
        {
            [source[0]] = "Pressure is 0.6 MPa",
        }, new HashSet<string> { source[0] }, ["{設定值}"]);
        Assert.Contains(broken.Issues, i => i.Blocking);
    }

    private DraftBuildService NewDraftService() =>
        new(_factory, new KnowledgeReleaseService(_factory, _blobs));

    private async Task<(WorkPackageSummary Package, RunHandle Run)> SeedTaskAndStart(Module module,
        bool duplicateModule = false)
    {
        await using (var db = _factory.Create())
        {
            db.Modules.Add(module);
            var template = new ManualTemplate
            {
                Name = "测试模板",
                Nodes = [new TemplateNode
                {
                    Kind = NodeKind.Chapter, Title = "操作",
                    Children = duplicateModule
                        ?
                        [
                            new TemplateNode { Kind = NodeKind.Module, ModuleKey = module.Key },
                            new TemplateNode { Kind = NodeKind.Module, ModuleKey = module.Key },
                        ]
                        : [new TemplateNode { Kind = NodeKind.Module, ModuleKey = module.Key }],
                }],
            };
            db.Templates.Add(template);
            db.Machines.Add(new Machine { Code = "T-01", Name = "測試機", Features = ["Robot"], Mechanisms = ["手臂"] });
            await db.SaveChangesAsync();
        }
        int machineId, templateId;
        await using (var db = _factory.Create())
        {
            machineId = (await db.Machines.SingleAsync(m => m.Code == "T-01")).Id;
            templateId = (await db.Templates.SingleAsync(t => t.Name == "测试模板")).Id;
        }
        var output = await _tasks.EnsureOutputRootAsync("输出", Path.Combine(_root, "exports"));
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("草稿测试", machineId, "{}", ["zh-TW"],
            templateId, output.Id, "{}"), ActorContext.System("test"));
        Assert.True(created.IsSuccess, created.Message);
        var started = await _tasks.StartFirstRunAsync(created.Value!.Id, created.Value.RowVersion, ActorContext.System("test"));
        Assert.True(started.IsSuccess, started.Message);
        return (created.Value, started.Value!);
    }

    private static Module ScreenModule(string label, string description, string? group) => new()
    {
        Key = "screen.main", Title = "主畫面", Type = ModuleType.Screen, Scope = ModuleScope.Builtin,
        Blocks = [new ScreenBlock { Caption = "主畫面", Elements = [new ScreenElement { Label = label, Group = group, Description = description }] }],
    };

    private async Task SeedKnowledge(string label, string description, string? group, KnowledgeVerificationState verification)
    {
        await using var db = _factory.Create();
        var release = new KnowledgeReleaseRow
        {
            Version = 1, Status = nameof(KnowledgeReleaseStatus.Published), ManifestHash = "seed",
        };
        var entry = new KnowledgeEntryRow { Kind = "Label" };
        var context = group is null ? null : JsonSerializer.Serialize(new { group });
        var revision = new KnowledgeEntryRevisionRow
        {
            EntryId = entry.Id, RevisionNo = 1, RawLabel = label,
            LabelKey = ManualStudio.Language.TextMatching.Normalize(label), Description = description,
            ScopeOwnerKey = "builtin", Language = "zh-TW", ContextRuleJson = context,
            VerificationState = verification.ToString(), Origin = nameof(KnowledgeOrigin.CandidateReview),
            ContentHash = CanonicalJson.Hash(new { label, description, context }),
        };
        db.KnowledgeReleases.Add(release);
        db.KnowledgeEntries.Add(entry);
        db.KnowledgeEntryRevisions.Add(revision);
        db.KnowledgeReleaseEntries.Add(new KnowledgeReleaseEntryRow
            { ReleaseId = release.Id, EntryId = entry.Id, EntryRevisionId = revision.Id });
        db.KnowledgeChannels.Add(new KnowledgeChannelRow { Name = "default", ActiveReleaseId = release.Id });
        await db.SaveChangesAsync();
    }

}
