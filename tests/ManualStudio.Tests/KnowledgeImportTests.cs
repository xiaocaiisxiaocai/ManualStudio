using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Automation;
using ManualStudio.Data.Knowledge;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ManualStudio.Tests;

public sealed class KnowledgeImportTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-knowledge-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly TaskStore _tasks;
    private readonly SourceStore _sources;
    private readonly KnowledgeImportService _knowledge;
    private readonly WorkPackageSummary _package;

    public KnowledgeImportTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _tasks = new TaskStore(_factory);
        _sources = new SourceStore(_factory, _paths);
        _knowledge = new KnowledgeImportService(_factory, _sources);
        _package = NewPackage().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Same_source_hash_reuses_import_run_without_duplicate_candidates()
    {
        var revision = await StoreExplanation("explanation.docx", BaseLines);
        var first = await _knowledge.ImportAsync(revision.SourceRevisionId,
            new KnowledgeImportOptions(false, false, true, null), revision.BlobHash, ActorContext.System("test"));
        Assert.True(first.IsSuccess, first.Message);
        Assert.False(first.Value!.ReusedExisting);
        Assert.True(first.Value!.CandidateCount >= 6, $"候选 {first.Value.CandidateCount}");

        var repeat = await _knowledge.ImportAsync(revision.SourceRevisionId,
            new KnowledgeImportOptions(false, false, true, null), revision.BlobHash, ActorContext.System("test"));
        Assert.Equal(CommandStatus.AlreadyApplied, repeat.Status);
        Assert.True(repeat.Value!.ReusedExisting);
        Assert.Equal(first.Value.Id, repeat.Value.Id);

        await using var db = _factory.Create();
        Assert.Equal(1, await db.KnowledgeImportRuns.CountAsync());
        Assert.Equal(first.Value!.CandidateCount, await db.KnowledgeCandidates.CountAsync());
    }

    [Fact]
    public async Task Incremental_import_keeps_moved_decisions_and_marks_changed_or_deleted_candidates()
    {
        var revision1 = await StoreExplanation("explanation.docx", BaseLines);
        var first = await _knowledge.ImportAsync(revision1.SourceRevisionId,
            new KnowledgeImportOptions(false, false, true, null), revision1.BlobHash, ActorContext.System("test"));
        Assert.True(first.IsSuccess, first.Message);

        var groups = (await _knowledge.GetGroupsAsync(null, null, 200)).Value!;
        var jogPlus = Candidate(groups, "JOG+");
        var received = groups.Groups.SelectMany(g => g.Candidates).Single(c => c.LabelKey == "總產量" && c.Description.Contains("收板"));
        var jogGroup = groups.Groups.Single(g => g.Candidates.Any(c => c.CandidateId == jogPlus.CandidateId));
        var receivedGroup = groups.Groups.Single(g => g.Candidates.Any(c => c.CandidateId == received.CandidateId));

        var decided = await _knowledge.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(jogGroup.GroupId, jogGroup.GroupVersion, KnowledgeDecisionAction.ApproveVariant,
                jogPlus.Description, null, "測試核准", [jogPlus.CandidateId]),
            new KnowledgeDecisionRequest(receivedGroup.GroupId, receivedGroup.GroupVersion,
                KnowledgeDecisionAction.ApproveVariant, received.Description, null, "測試核准", [received.CandidateId]),
        ], new ActorContext(ActorKind.Human, "tester", "测试员"));
        Assert.True(decided.IsSuccess, decided.Message);

        var lines = new List<string>
        {
            "平台機構",
            "JOG-：按此鍵可使右列橫移伺服寸動後退",
            "JOG+：按此鍵可使右列橫移伺服寸動前進", // moved only
            "吸真空：按此鍵可使手臂進入真空狀態，並保持壓力", // changed description
            "總產量：此處顯示機器總共投板片數",
            // 收板 line deleted
        };
        var revision2 = await StoreExplanation("explanation.docx", lines);
        Assert.NotEqual(revision1.SourceRevisionId, revision2.SourceRevisionId);
        var second = await _knowledge.ImportAsync(revision2.SourceRevisionId,
            new KnowledgeImportOptions(false, false, true, null), revision2.BlobHash, ActorContext.System("test"));
        Assert.True(second.IsSuccess, second.Message);
        Assert.False(second.Value!.ReusedExisting);

        await using var db = _factory.Create();
        var jogRow = await db.KnowledgeCandidates.SingleAsync(c => c.Id == jogPlus.CandidateId);
        Assert.Equal(nameof(CandidateStatus.Accepted), jogRow.Status);
        Assert.Contains("前進", jogRow.Description);
        var jogLocations = jsonLocations(jogRow.LocationsJson);
        Assert.True(jogLocations >= 2, $"移动后应保留新旧 locator，实际 {jogLocations}");

        var vacuumRows = await db.KnowledgeCandidates.Where(c => c.LabelKey == "吸真空").OrderBy(c => c.CandidateVersion).ToListAsync();
        Assert.Equal(2, vacuumRows.Count);
        Assert.Equal(nameof(CandidateStatus.Superseded), vacuumRows[0].Status);
        Assert.Equal(nameof(CandidateStatus.ReviewReady), vacuumRows[1].Status);
        Assert.Equal(2, vacuumRows[1].CandidateVersion);

        var receivedRow = await db.KnowledgeCandidates.SingleAsync(c => c.Id == received.CandidateId);
        Assert.Equal(nameof(CandidateStatus.DeprecatedSuggested), receivedRow.Status);
        Assert.Equal(2, await db.KnowledgeImportRuns.CountAsync());
        Assert.True(await db.KnowledgeCandidates.CountAsync() >= first.Value!.CandidateCount);
    }

    [Fact]
    public async Task Shared_candidates_keep_every_source_and_supersede_only_when_all_sources_drop_the_definition()
    {
        var lines = new[] { "平台機構", "JOG+：按此鍵可使右列橫移伺服寸動前進" };
        var a1 = await StoreExplanation("a.docx", lines);
        var b1 = await StoreExplanation("b.docx", lines);
        await ImportAsync(a1);
        await ImportAsync(b1);

        await using (var db = _factory.Create())
        {
            var shared = await db.KnowledgeCandidates.SingleAsync(c => c.LabelKey == "jog+");
            Assert.Equal(nameof(CandidateStatus.ReviewReady), shared.Status);
            using var doc = System.Text.Json.JsonDocument.Parse(shared.LocationsJson);
            var revisionIds = doc.RootElement.EnumerateArray()
                .Select(l => l.GetProperty("Locator").GetProperty("SourceRevisionId").GetString())
                .Distinct().ToList();
            Assert.Equal(2, revisionIds.Count);
        }

        // Source A drops the definition: the candidate keeps source B and stays reviewable.
        var a2 = await ImportAsync(await StoreExplanation("a.docx", ["平台機構", "OTHER：別的說明"]));
        Assert.True(a2.IsSuccess, a2.Message);
        await using (var db = _factory.Create())
        {
            var shared = await db.KnowledgeCandidates.SingleAsync(c => c.LabelKey == "jog+");
            Assert.Equal(nameof(CandidateStatus.ReviewReady), shared.Status);
            Assert.Contains(b1.SourceRevisionId.ToString("D"), shared.LocationsJson);
            Assert.DoesNotContain(a1.SourceRevisionId.ToString("D"), shared.LocationsJson);
        }

        // Source B drops it too: no ghost evidence, zero sources and the candidate is superseded.
        var b2 = await ImportAsync(await StoreExplanation("b.docx", ["平台機構", "OTHER：別的說明"]));
        Assert.True(b2.IsSuccess, b2.Message);
        await using (var db = _factory.Create())
        {
            var shared = await db.KnowledgeCandidates.SingleAsync(c => c.LabelKey == "jog+");
            Assert.Equal(nameof(CandidateStatus.Superseded), shared.Status);
            Assert.Equal(0, jsonLocations(shared.LocationsJson));
        }
    }

    private async Task<CommandResult<KnowledgeImportRun>> ImportAsync(SourceRevisionSummary revision) =>
        await _knowledge.ImportAsync(revision.SourceRevisionId, new KnowledgeImportOptions(false, false, true, null),
            revision.BlobHash, ActorContext.System("test"));

    [Fact]
    public async Task Conflicting_group_requires_individual_selection()
    {
        var revision = await StoreExplanation("explanation.docx", new[]
        {
            "平台機構",
            "JOG+：按此鍵可使右列橫移伺服寸動前進",
            "JOG+：按此鍵可使右列橫移伺服向前寸動",
        });
        var imported = await _knowledge.ImportAsync(revision.SourceRevisionId,
            new KnowledgeImportOptions(false, false, true, null), revision.BlobHash, ActorContext.System("test"));
        Assert.True(imported.IsSuccess, imported.Message);
        var group = (await _knowledge.GetGroupsAsync(null, null, 50)).Value!.Groups.Single(g => g.LabelKey == "jog+");
        Assert.True(group.HasBlockingConflict);

        var bulk = await _knowledge.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, KnowledgeDecisionAction.ApproveVariant,
                "整组批准", null, null, null),
        ], new ActorContext(ActorKind.Human, "tester", "测试员"));
        Assert.Equal(CommandStatus.Rejected, bulk.Status);
        Assert.Equal(AutomationErrorCodes.KnowledgeAmbiguous, bulk.ErrorCode);

        var one = group.Candidates[0];
        var individual = await _knowledge.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, KnowledgeDecisionAction.ApproveVariant,
                one.Description, null, "逐项选择", [one.CandidateId]),
        ], new ActorContext(ActorKind.Human, "tester", "测试员"));
        Assert.True(individual.IsSuccess, individual.Message);

        var stale = await _knowledge.SubmitDecisionsAsync([
            new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, KnowledgeDecisionAction.ApproveVariant,
                one.Description, null, "旧版本", [one.CandidateId]),
        ], new ActorContext(ActorKind.Human, "tester", "测试员"));
        Assert.Equal(CommandStatus.Conflict, stale.Status);
    }

    private static readonly string[] BaseLines =
    [
        "平台機構",
        "JOG+：按此鍵可使右列橫移伺服寸動前進",
        "JOG-：按此鍵可使右列橫移伺服寸動後退",
        "吸真空：按此鍵可使手臂進入真空狀態",
        "總產量：此處顯示機器總共投板片數",
        "總產量：此處顯示機器總共收板片數",
        "：此處為訊號燈顯示，燈亮則為註明解釋的狀態",
        "自動画面      Automatically      โดยอัตโนมัติ",
    ];

    private static KnowledgeCandidateDto Candidate(ReviewGroupPage page, string label) =>
        page.Groups.SelectMany(g => g.Candidates).First(c => c.RawLabel == label);

    private static int jsonLocations(string json) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.GetArrayLength();

    private async Task<WorkPackageSummary> NewPackage()
    {
        await using (var db = _factory.Create())
        {
            db.Machines.Add(new Machine { Code = "T-01", Name = "測試機" });
            await db.SaveChangesAsync();
        }
        var machineId = await MachineId("T-01");
        var output = await _tasks.EnsureOutputRootAsync("输出", Path.Combine(_root, "exports"));
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("知识测试", machineId, null, ["zh-TW"], null,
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
        foreach (var line in lines)
            body.Append(new Paragraph(new Run(new Text(line))));
        main.Document.Save();
    }
}
