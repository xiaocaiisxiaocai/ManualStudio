using System.Text.Json;
using System.Text.Json.Nodes;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Schemas;

namespace ManualStudio.Automation.Contracts.Validation;

public sealed record HmiValidationContext(
    string ExpectedInputManifestHash,
    Guid KnowledgeReleaseId,
    IReadOnlySet<Guid> AllowedElementIds,
    IReadOnlySet<Guid> AllowedEntryRevisionIds,
    IReadOnlySet<Guid> AllowedPatternRevisionIds,
    IReadOnlySet<Guid> AllowedEvidenceIds,
    IReadOnlyDictionary<Guid, string> ApprovedEntryDescriptions);

public sealed record HmiValidationResult(bool IsValid, IReadOnlyList<string> Errors, JsonObject? Proposal);

/// <summary>
/// Complete local validation of a model's HMI proposal. JSON schema is not enough: IDs must belong to the host's
/// current whitelist, coverage must match exactly, UseEntry may not silently change the approved wording, and the
/// proposal can never carry approval fields.
/// </summary>
public static class HmiProposalValidator
{
    public static HmiValidationResult Validate(string? json, HmiValidationContext context)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new HmiValidationResult(false, ["模型返回空响应。"], null);
        var schemaErrors = ContractSchemas.Validate(ContractKind.HmiProposal, json);
        if (schemaErrors.Count > 0)
            return new HmiValidationResult(false, schemaErrors, null);
        if (JsonNode.Parse(json) is not JsonObject proposal)
            return new HmiValidationResult(false, ["响应不是 JSON 对象。"], null);

        var errors = new List<string>();
        if ((string?)proposal["inputManifestHash"] != context.ExpectedInputManifestHash)
            errors.Add("输入清单哈希与当前任务不一致。");
        if (!Guid.TryParse((string?)proposal["knowledgeReleaseId"], out var releaseId) || releaseId != context.KnowledgeReleaseId)
            errors.Add("知识版本与当前任务固定的发布不一致。");

        var items = proposal["items"]!.AsArray();
        var itemElementIds = new HashSet<Guid>();
        var itemsByElement = new Dictionary<Guid, JsonObject>();
        foreach (var itemNode in items)
        {
            if (itemNode is not JsonObject item) continue;
            if (!Guid.TryParse((string?)item["elementInstanceId"], out var elementId))
            {
                errors.Add("条目缺少有效 elementInstanceId。");
                continue;
            }
            if (!context.AllowedElementIds.Contains(elementId))
                errors.Add($"元件 {elementId} 不在当前输入白名单。");
            if (!itemElementIds.Add(elementId))
                errors.Add($"元件 {elementId} 在 items 中重复。");
            itemsByElement[elementId] = item;
            ValidateItem(item, context, errors);
        }

        var coverage = proposal["coverage"]!.AsObject();
        var inputIds = coverage["inputElementIds"]!.AsArray().Select(v => Guid.TryParse((string?)v, out var id) ? id : Guid.Empty).ToHashSet();
        var unresolvedIds = coverage["unresolvedElementIds"]!.AsArray().Select(v => Guid.TryParse((string?)v, out var id) ? id : Guid.Empty).ToHashSet();
        if (!inputIds.SetEquals(context.AllowedElementIds))
            errors.Add("coverage.inputElementIds 与输入集合不完全一致。");
        var unresolvedFromItems = itemsByElement.Where(p => (string?)p.Value["decisionKind"] == "Unresolved").Select(p => p.Key).ToHashSet();
        if (!unresolvedIds.SetEquals(unresolvedFromItems))
            errors.Add("coverage.unresolvedElementIds 与实际 Unresolved 条目不一致。");
        if (!itemElementIds.SetEquals(context.AllowedElementIds))
            errors.Add("items 未恰好覆盖所有输入元件。");
        return new HmiValidationResult(errors.Count == 0, errors, proposal);
    }

    private static void ValidateItem(JsonObject item, HmiValidationContext context, List<string> errors)
    {
        var kind = (string?)item["decisionKind"];
        if (kind == "UseEntry")
        {
            if (!Guid.TryParse((string?)item["entryRevisionId"], out var revisionId)
                || !context.AllowedEntryRevisionIds.Contains(revisionId))
            {
                errors.Add("UseEntry 引用了未提供的知识修订。");
            }
            else if (context.ApprovedEntryDescriptions.TryGetValue(revisionId, out var approved)
                     && item["proposedDescription"] is JsonValue proposed
                     && proposed.TryGetValue<string>(out var text)
                     && !string.Equals(text, approved, StringComparison.Ordinal))
            {
                errors.Add("UseEntry 改变了已批准说明，必须作为 Draft 提交并重新审核。");
            }
        }
        else if (kind == "UsePattern")
        {
            if (!Guid.TryParse((string?)item["patternRevisionId"], out var patternId)
                || !context.AllowedPatternRevisionIds.Contains(patternId))
                errors.Add("UsePattern 引用了未提供的句式模板。");
            else if (item["boundParameters"] is not JsonArray { Count: > 0 })
                errors.Add("UsePattern 参数为空，不能把默认词当作精确匹配。");
        }
        else if (kind == "Draft")
        {
            if (item["proposedDescription"] is not JsonValue value || !value.TryGetValue<string>(out var text)
                || string.IsNullOrWhiteSpace(text))
                errors.Add("Draft 缺少非空说明。");
        }

        if (item["evidenceIds"] is JsonArray evidence)
        {
            foreach (var evidenceNode in evidence)
                if (!Guid.TryParse((string?)evidenceNode, out var evidenceId) || !context.AllowedEvidenceIds.Contains(evidenceId))
                    errors.Add($"证据 {evidenceNode} 不在当前任务证据白名单。");
        }
    }
}
