using System.Text.Json;
using ManualStudio.Assembly;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Identity;
using ManualStudio.Automation.Contracts.Schemas;
using ManualStudio.Core.Model;
using Xunit;

namespace ManualStudio.Tests;

public sealed class AutomationContractTests
{
    [Fact]
    public void Canonical_hash_is_independent_of_dictionary_order_and_number_scale()
    {
        var first = new { Name = "設備", Values = new Dictionary<string, object> { ["b"] = 2, ["a"] = 1 }, Number = 1.50m };
        var second = new { Number = 1.5m, Values = new Dictionary<string, object> { ["a"] = 1, ["b"] = 2 }, Name = "設備" };
        Assert.Equal(CanonicalJson.Hash(first), CanonicalJson.Hash(second));
    }

    [Fact]
    public void Canonical_hash_uses_nfc_without_trimming_or_case_folding()
    {
        var composed = new { Text = "é" };
        var decomposed = new { Text = "e\u0301" };
        Assert.Equal(CanonicalJson.Hash(composed), CanonicalJson.Hash(decomposed));

        Assert.NotEqual(CanonicalJson.Hash(new { Text = "JOG+" }), CanonicalJson.Hash(new { Text = "jog+" }));
        Assert.NotEqual(CanonicalJson.Hash(new { Text = "JOG+" }), CanonicalJson.Hash(new { Text = "JOG+ " }));
    }

    [Fact]
    public void Canonical_hash_preserves_array_order_and_changes_with_semantic_fields()
    {
        Assert.NotEqual(
            CanonicalJson.Hash(new { Text = new[] { "甲", "乙" } }),
            CanonicalJson.Hash(new { Text = new[] { "乙", "甲" } }));

        var baseline = CanonicalJson.Hash(new { Version = 1, Image = "a.png", Translation = "Draft" });
        Assert.NotEqual(baseline, CanonicalJson.Hash(new { Version = 2, Image = "a.png", Translation = "Draft" }));
        Assert.NotEqual(baseline, CanonicalJson.Hash(new { Version = 1, Image = "b.png", Translation = "Draft" }));
        Assert.NotEqual(baseline, CanonicalJson.Hash(new { Version = 1, Image = "a.png", Translation = "Reviewed" }));
    }

    [Fact]
    public void Canonical_hash_rejects_duplicate_keys_after_normalization()
    {
        var json = """{"é":1,"e\u0301":2}""";
        Assert.ThrowsAny<Exception>(() => CanonicalJson.HashJson(json));
    }

    [Fact]
    public void Node_identity_survives_database_id_rewrite_but_detects_content_change()
    {
        var store = new InMemoryModuleStore();
        var module = store.Add(TestData.Text("intro", "前言", ModuleScope.Machine, paragraphs: "原始內容"));
        var manual = new Manual { Id = 7, Title = "手冊", MachineId = 1 };
        var chapter = ManualTree.AddChapter(manual, null, "第一章");
        ManualTree.AddModule(manual, chapter, module);

        var map = ManualNodeMap.Capture(manual, store);
        Assert.Equal(2, map.Nodes.Count);

        // SaveStructure deletes and reinserts rows, so every ManualNode.Id changes.
        manual.Nodes[0].Id = 901;
        manual.Nodes[1].Id = 902;
        var unchanged = ManualNodeMap.Diff(map, manual, store);
        Assert.Empty(unchanged);

        store.Update(module, new ManualStudio.Core.Content.ParagraphBlock { Text = "新內容" });
        var changed = ManualNodeMap.Diff(map, manual, store);
        Assert.Contains(changed, d => d.Reason.Contains("内容") || d.Reason.Contains("內容"));
    }

    [Fact]
    public void Node_identity_reuses_keys_only_for_same_path_and_fingerprint()
    {
        var store = new InMemoryModuleStore();
        var module = store.Add(TestData.Text("intro", "前言", ModuleScope.Machine, paragraphs: "內容"));
        var manual = new Manual { Id = 1, Title = "手冊", MachineId = 1 };
        ManualTree.AddModule(manual, null, module);

        var first = ManualNodeMap.Capture(manual, store);
        var second = ManualNodeMap.Capture(manual, store, first);
        Assert.Equal(first.Nodes[0].NodeKey, second.Nodes[0].NodeKey);
        Assert.Equal(first.BaseManualHash, second.BaseManualHash);

        store.Update(module, new ManualStudio.Core.Content.ParagraphBlock { Text = "改" });
        var third = ManualNodeMap.Capture(manual, store, second);
        Assert.NotEqual(second.Nodes[0].NodeKey, third.Nodes[0].NodeKey);
        Assert.NotEqual(second.BaseManualHash, third.BaseManualHash);
    }

    [Theory]
    [InlineData("hmi-proposal.valid.json", ContractKind.HmiProposal, true)]
    [InlineData("hmi-proposal.forged-approval.invalid.json", ContractKind.HmiProposal, false)]
    [InlineData("hmi-proposal.missing-entry.invalid.json", ContractKind.HmiProposal, false)]
    [InlineData("knowledge-approval.valid.json", ContractKind.KnowledgeApproval, true)]
    [InlineData("provider-capability.valid.json", ContractKind.ProviderCapability, true)]
    [InlineData("publication-manifest.valid.json", ContractKind.PublicationManifest, true)]
    [InlineData("review-approval.valid.json", ContractKind.ReviewApproval, true)]
    [InlineData("review-approval.wrong-subject.invalid.json", ContractKind.ReviewApproval, false)]
    [InlineData("review-artifacts.valid.json", ContractKind.ReviewArtifacts, true)]
    public void Handoff_examples_obey_embedded_schemas(string file, ContractKind kind, bool expectedValid)
    {
        var path = Path.Combine(TestRoot(), "docs", "ai-agent-implementation-handoff-v1", "examples", file);
        var errors = ContractSchemas.Validate(kind, File.ReadAllText(path));
        Assert.Equal(expectedValid, errors.Count == 0);
    }

    [Fact]
    public void Schema_rejects_extra_fields_and_unknown_schema_version()
    {
        var path = Path.Combine(TestRoot(), "docs", "ai-agent-implementation-handoff-v1", "examples", "review-approval.valid.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var json = JsonSerializer.Serialize(doc.RootElement);
        var withExtra = json.TrimEnd('}') + ",\"approvedByModel\":true}";
        Assert.NotEmpty(ContractSchemas.Validate(ContractKind.ReviewApproval, withExtra));

        var wrongVersion = json.Replace("\"schemaVersion\":1", "\"schemaVersion\":2");
        Assert.NotEmpty(ContractSchemas.Validate(ContractKind.ReviewApproval, wrongVersion));
    }

    internal static string TestRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ManualStudio.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到项目根目录。");
    }
}
