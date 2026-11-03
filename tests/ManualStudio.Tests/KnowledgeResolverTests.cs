using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Core.Model;
using Xunit;

namespace ManualStudio.Tests;

public sealed class KnowledgeResolverTests
{
    private static readonly Guid ReleaseId = Guid.NewGuid();

    private static KnowledgeEntryRevisionDto Rev(string label, string description, string scope = "builtin",
        string? context = null, KnowledgeVerificationState verification = KnowledgeVerificationState.Approved,
        IReadOnlyList<string>? aliases = null, KnowledgeEntryKind kind = KnowledgeEntryKind.Label,
        string? parameters = null, ElementKind elementKind = ElementKind.Button)
    {
        var id = Guid.NewGuid();
        var entryId = Guid.NewGuid();
        return new KnowledgeEntryRevisionDto(id, entryId, 1, kind, label,
            ManualStudio.Language.TextMatching.Normalize(label), aliases ?? [], description, elementKind,
            "zh-TW", scope, context, parameters, KnowledgeOrigin.CandidateReview, verification,
            CanonicalJson.Hash(new { label, description, scope, context, aliases, parameters }), DateTime.UtcNow);
    }

    private static LabelQuery Query(string label, Guid? release = null, string? group = null, string? lineage = null,
        IReadOnlyList<string>? features = null) => new(label, null, null, lineage, null, null, group, [], features ?? [],
        null, release ?? ReleaseId);

    [Fact]
    public void Same_scope_and_context_with_two_descriptions_is_ambiguous_and_not_resolved_by_id()
    {
        var smaller = Rev("JOG+", "按此鍵向右前進", context: "{\"group\":\"平台機構\"}");
        var larger = Rev("JOG+", "按此鍵向左前進", context: "{\"group\":\"平台機構\"}");
        var resolution = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(
            Query("JOG+", group: "平台機構"), [smaller, larger]);
        Assert.Equal(LabelResolutionStatus.Ambiguous, resolution.Status);
        Assert.Null(resolution.Description);
        Assert.Equal(2, resolution.Candidates!.Count);
        Assert.False(resolution.CanAutoApply);
    }

    [Fact]
    public void Specific_context_wins_but_missing_context_never_falls_back_to_generic()
    {
        var generic = Rev("JOG+", "泛用說明");
        var specific = Rev("JOG+", "平台機構說明", context: "{\"group\":\"平台機構\"}");
        var withGroup = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(
            Query("JOG+", group: "平台機構"), [generic, specific]);
        Assert.Equal(LabelResolutionStatus.Unique, withGroup.Status);
        Assert.Equal("平台機構說明", withGroup.Description);

        var withoutGroup = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(Query("JOG+"), [generic, specific]);
        Assert.Equal(LabelResolutionStatus.Ambiguous, withoutGroup.Status);
        Assert.Contains(AutomationErrorCodes.KnowledgeMissingContext, withoutGroup.RiskCodes!);

        var otherGroup = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(
            Query("JOG+", group: "手臂機構"), [generic, specific]);
        Assert.Equal(LabelResolutionStatus.Unique, otherGroup.Status);
        Assert.Equal("泛用說明", otherGroup.Description);
    }

    [Fact]
    public void Opposite_direction_is_never_auto_applied_and_never_matches_the_other_sign()
    {
        var plus = Rev("JOG+", "按此鍵可使右列橫移伺服寸動後退");
        var minus = Rev("JOG-", "按此鍵可使右列橫移伺服寸動後退");
        var resolution = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(Query("JOG+"), [plus, minus]);
        Assert.Equal(LabelResolutionStatus.Conflict, resolution.Status);
        Assert.False(resolution.CanAutoApply);
        Assert.Contains(RiskCodes.OppositeAction, resolution.RiskCodes!);

        var noMinus = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(Query("JOG+"), [minus]);
        Assert.Equal(LabelResolutionStatus.NoMatch, noMinus.Status);
        Assert.DoesNotContain(minus.Description, noMinus.Description ?? "");
    }

    [Fact]
    public void Unreviewed_legacy_is_unique_but_not_auto_accepted_while_approved_is()
    {
        var legacy = Rev("吸真空", "按此鍵可使手臂進入真空狀態", verification: KnowledgeVerificationState.UnreviewedLegacy);
        var legacyResult = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(Query("吸真空"), [legacy]);
        Assert.Equal(LabelResolutionStatus.Unique, legacyResult.Status);
        Assert.False(legacyResult.CanAutoApply);

        var approved = Rev("吸真空", "按此鍵可使手臂進入真空狀態");
        var approvedResult = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(Query("吸真空"), [approved]);
        Assert.Equal(LabelResolutionStatus.Unique, approvedResult.Status);
        Assert.True(approvedResult.CanAutoApply);
    }

    [Fact]
    public void Machine_scope_unknown_lineage_is_ambiguous_like_an_unresolved_specific_variant()
    {
        var machine = Rev("JOG+", "機器專用", scope: "machine:7");
        var generic = Rev("JOG+", "通用說明");
        var unknownLineage = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(Query("JOG+"), [machine, generic]);
        Assert.Equal(LabelResolutionStatus.Ambiguous, unknownLineage.Status);

        var rightMachine = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(
            Query("JOG+", lineage: "{\"machineIds\":[7],\"seriesId\":3}"), [machine, generic]);
        Assert.Equal("機器專用", rightMachine.Description);

        var otherMachine = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(
            Query("JOG+", lineage: "{\"machineIds\":[8],\"seriesId\":3}"), [machine, generic]);
        Assert.Equal("通用說明", otherMachine.Description);
    }

    [Fact]
    public void Pattern_requires_full_parameters_and_does_not_default_a_missing_group()
    {
        var pattern = Rev("^(左|右)橫移$", "按此鍵可使{group}向{1}橫移", kind: KnowledgeEntryKind.Pattern,
            parameters: "{\"regex\":\"^(左|右)橫移$\",\"template\":\"按此鍵可使{group}向{1}橫移\"}",
            context: "{\"group\":\"平台機構\"}");
        var withoutGroup = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(Query("左橫移"), [pattern]);
        Assert.NotEqual(LabelResolutionStatus.Unique, withoutGroup.Status);
        Assert.False(withoutGroup.CanAutoApply);

        var withGroup = Automation.Contracts.Knowledge.KnowledgeResolver.Resolve(Query("左橫移", group: "平台機構"), [pattern]);
        Assert.Equal(LabelResolutionStatus.Unique, withGroup.Status);
        Assert.Equal("按此鍵可使平台機構向左橫移", withGroup.Description);
        Assert.True(withGroup.CanAutoApply);
        Assert.Contains(withGroup.BoundParameters!, p => p.Value == "左");
    }
}
