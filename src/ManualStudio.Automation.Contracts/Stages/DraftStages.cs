using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Identity;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;

namespace ManualStudio.Automation.Contracts.Stages;

/// <summary>Deterministic profile facts. The model may propose model codes, but only explicit mappings or verified facts resolve them.</summary>
public static class ProfileStage
{
    public static ProfileResolution Resolve(IReadOnlyList<TypedClaim> claims, string? targetSpecJson, string fallbackTargetModel)
    {
        var issues = new List<ValidationIssue>();
        var facts = new List<ProfileFact>();
        var mappings = new List<ModelMappingFact>();
        var targetModel = fallbackTargetModel;
        var suppliedFacts = new List<ProfileFact>();
        var explicitMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!string.IsNullOrWhiteSpace(targetSpecJson))
            {
                using var doc = JsonDocument.Parse(targetSpecJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("targetModel", out var target) && target.ValueKind == JsonValueKind.String)
                    targetModel = target.GetString() ?? targetModel;
                if (root.TryGetProperty("mappings", out var maps))
                {
                    if (maps.ValueKind == JsonValueKind.Object)
                        foreach (var p in maps.EnumerateObject())
                            if (p.Value.ValueKind == JsonValueKind.String)
                                explicitMappings[p.Name] = p.Value.GetString()!;
                    if (maps.ValueKind == JsonValueKind.Array)
                        foreach (var item in maps.EnumerateArray())
                            if (item.TryGetProperty("source", out var s) && item.TryGetProperty("target", out var t))
                                explicitMappings[s.GetString() ?? ""] = t.GetString() ?? "";
                }
                if (root.TryGetProperty("facts", out var factArray) && factArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in factArray.EnumerateArray())
                    {
                        var field = item.TryGetProperty("field", out var f) ? f.GetString() ?? "" : "";
                        var value = item.TryGetProperty("value", out var v) ? v.GetString() : null;
                        var unit = item.TryGetProperty("unit", out var u) ? u.GetString() : null;
                        var role = item.TryGetProperty("role", out var r) && Enum.TryParse<SemanticRole>(r.GetString(), true, out var sr)
                            ? sr : SemanticRole.Unknown;
                        var verified = !item.TryGetProperty("verified", out var ver) || ver.ValueKind != JsonValueKind.False;
                        suppliedFacts.Add(new ProfileFact(field, value, unit, role, "{}", null,
                            verified ? VerificationState.HumanVerified : VerificationState.Unverified, null));
                    }
                }
            }
        }
        catch (JsonException)
        {
            issues.Add(new ValidationIssue(AutomationErrorCodes.SourceInvalid, "Error", "任务目标配置不是有效 JSON。", Blocking: true));
        }
        facts.AddRange(suppliedFacts);

        var voltageClaims = claims.Where(c => c.Field == "voltage" && c.Value is not null).ToList();
        foreach (var claim in voltageClaims)
        {
            facts.Add(new ProfileFact("voltage", claim.Value, claim.Unit, claim.SemanticRole, claim.ScopeJson,
                claim.SourceEvidenceIds.FirstOrDefault(), VerificationState.SourceSupported, claim.UnresolvedReason));
        }
        var distinctVoltages = voltageClaims.Select(c => c.Value!).Distinct(StringComparer.Ordinal).ToList();
        var suppliedVoltageRoles = suppliedFacts.Where(f => f.Field == "voltage" && f.Verification == VerificationState.HumanVerified)
            .Select(f => f.Role).Where(r => r != SemanticRole.Unknown).Distinct().ToList();
        if (distinctVoltages.Count > 1 && suppliedVoltageRoles.Count < 2)
        {
            issues.Add(new ValidationIssue(AutomationErrorCodes.FactConflict, "Warning",
                $"发现多个电压值（{string.Join("、", distinctVoltages)}），原件未说明用途；保留原文并等待人工核实，不能自动统一。",
                Blocking: true));
        }

        foreach (var claim in claims.Where(c => c.Field == "model" && c.Value is not null))
        {
            var source = claim.Value!;
            if (explicitMappings.TryGetValue(source, out var mapped))
            {
                if (!string.Equals(source, mapped, StringComparison.Ordinal))
                    mappings.Add(new ModelMappingFact(source, mapped,
                        JsonSerializer.Serialize(new { claim.ScopeJson, evidence = claim.SourceEvidenceIds }), null));
            }
            else if (!string.Equals(source, targetModel, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new ValidationIssue(AutomationErrorCodes.FactConflict, "Warning",
                    $"来源型号「{source}」没有明确的目标映射；不能自行替换。", Blocking: false));
            }
        }
        if (mappings.Count == 0 && claims.Any(c => c.Field == "model"))
            issues.Add(new ValidationIssue(AutomationErrorCodes.EvidenceCoverageIncomplete, "Info",
                "本任务没有明确的型号映射；目标型号仅来自任务设置。"));
        if (string.IsNullOrWhiteSpace(targetModel))
            issues.Add(new ValidationIssue(AutomationErrorCodes.EvidenceMissing, "Error", "缺少目标机型。", Blocking: true));
        return new ProfileResolution(facts, mappings, issues, targetModel);
    }
}

/// <summary>
/// Assembled draft plus review operations. Screen labels stay verbatim; only empty descriptions are auto-filled.
/// Existing human descriptions are never overwritten; a proposed update is only a NeedsReview diff.
/// </summary>
public sealed record DraftAssemblyRequest(
    Manual Manual,
    Machine Machine,
    MachineLineage Lineage,
    IModuleSource Source,
    IReadOnlyList<string> Languages,
    Guid? KnowledgeReleaseId,
    ProfileResolution Profile,
    DraftDocument? Previous = null,
    string? Title = null,
    string? ManualNo = null);

public sealed record DraftAssemblyResult(
    DraftDocument Document,
    IReadOnlyList<ChangeOperationDto> Changes,
    IReadOnlyList<DraftKnowledgeBinding> Bindings,
    IReadOnlyList<ValidationIssue> Issues,
    NodeIdentityMap BaseIdentity);

public static class DraftAssembler
{
    public static async Task<DraftAssemblyResult> AssembleAsync(DraftAssemblyRequest request, IKnowledgeCatalog catalog,
        CancellationToken ct = default)
    {
        var changes = new List<ChangeOperationDto>();
        var bindings = new List<DraftKnowledgeBinding>();
        var issues = new List<ValidationIssue>(request.Profile.Issues);
        var previous = Flatten(request.Previous).ToDictionary(x => x.Path, x => x.Node, StringComparer.Ordinal);
        var variables = request.Lineage.MergedVariables();
        var nodes = new List<DraftNodeDto>();

        foreach (var modelMapping in request.Profile.Mappings)
        {
            changes.Add(Operation(ChangeOperationKind.MapModel, $"model:{modelMapping.SourceModel}",
                null, modelMapping, [], ChangeOrigin.Rule, ReviewRequirement.AutoAcceptedForDraft,
                [], OperationReviewStatus.AutoAcceptedForDraft, $"型号映射 {modelMapping.SourceModel} → {modelMapping.TargetModel}",
                modelMapping.SourceModel, modelMapping.TargetModel));
        }
        foreach (var fact in request.Profile.Facts.Where(f => f.Value is not null))
        {
            changes.Add(Operation(ChangeOperationKind.SetProfileFact, $"fact:{fact.Field}:{fact.Role}",
                null, fact, fact.EvidenceId is Guid id ? [id] : [],
                fact.Verification == VerificationState.HumanVerified ? ChangeOrigin.UserVerifiedFact : ChangeOrigin.Rule,
                fact.Verification == VerificationState.HumanVerified ? ReviewRequirement.AutoAcceptedForDraft : ReviewRequirement.NeedsReview,
                fact.Role == SemanticRole.Unknown && fact.Field == "voltage" ? [RiskCodes.VoltageAmbiguity] : [],
                fact.Verification == VerificationState.HumanVerified ? OperationReviewStatus.AutoAcceptedForDraft : OperationReviewStatus.NeedsReview,
                $"机型事实：{fact.Field} {fact.Value} {fact.Unit}".Trim(), null, $"{fact.Value} {fact.Unit}".Trim()));
        }

        var roots = request.Manual.Roots.ToList();
        for (var i = 0; i < roots.Count; i++)
        {
            var node = await ConvertNodeAsync(roots[i], i.ToString(), request, catalog, changes, bindings, issues, previous, ct);
            nodes.Add(node);
        }

        var document = new DraftDocument(request.Machine.Id, request.Title ?? request.Manual.Title,
            request.ManualNo ?? request.Manual.ManualNo, request.Manual.Version, request.Manual.TemplateId,
            request.Languages, nodes, variables,
            JsonSerializer.Serialize(new
            {
                Code = request.Machine.Code, Name = request.Machine.Name,
                Features = request.Machine.Features, Mechanisms = request.Machine.Mechanisms,
                Variables = request.Lineage.MergedVariables(),
            }),
            request.KnowledgeReleaseId, request.Manual.Id == 0 ? null : request.Manual.Id,
            ManualNodeMap.Capture(request.Manual, request.Source,
                variablesHash: CanonicalJson.Hash(variables)));
        return new DraftAssemblyResult(document, changes, bindings, issues, document.BaseIdentity!);
    }

    private static async Task<DraftNodeDto> ConvertNodeAsync(ManualNode node, string path, DraftAssemblyRequest request,
        IKnowledgeCatalog catalog, List<ChangeOperationDto> changes, List<DraftKnowledgeBinding> bindings,
        List<ValidationIssue> issues, IReadOnlyDictionary<string, DraftNodeDto> previous, CancellationToken ct)
    {
        var module = node.ModuleId is int id ? request.Source.GetModule(id) : null;
        var revision = module is not null && node.PinnedVersion is int version
            ? request.Source.GetRevision(module.Id, version) : null;
        var blocks = revision?.Blocks.Select(b => b.Clone()).ToList() ?? module?.Blocks.Select(b => b.Clone()).ToList() ?? [];
        var title = revision?.Title ?? module?.Title ?? node.Title ?? "";
        var condition = revision?.Condition ?? module?.Condition;

        if (module is not null)
        {
            foreach (var block in blocks.OfType<ScreenBlock>())
            {
                foreach (var element in block.Elements)
                {
                    var resolution = await ResolveAsync(element, block, module, request, catalog, ct);
                    if (resolution is null) { issues.Add(UnavailableIssue(element, block, module)); continue; }
                    var elementId = element.Id;
                    if (string.IsNullOrWhiteSpace(element.Description))
                    {
                        if (resolution.Status == LabelResolutionStatus.Unique && resolution.Description is { Length: > 0 } description)
                        {
                            var canAuto = resolution.CanAutoApply;
                            element.Description = description;
                            var binding = new DraftKnowledgeBinding(NodeKeyFor(path, node).Value,
                                block.Id, elementId, resolution.KnowledgeReleaseId ?? request.KnowledgeReleaseId ?? Guid.Empty,
                                resolution.EntryRevisionId, resolution.MatchKind?.ToString() ?? "Exact",
                                CanonicalJson.Hash(description),
                                canAuto ? ChangeOrigin.ApprovedKnowledge : ChangeOrigin.Approximate,
                                canAuto ? OperationReviewStatus.AutoAcceptedForDraft : OperationReviewStatus.NeedsReview);
                            bindings.Add(binding);
                            changes.Add(Operation(ChangeOperationKind.FillElementDescription, elementId.ToString("D"),
                                null, new ElementDescriptionPayload(NodeKeyFor(path, node).Value, block.Id, elementId, description,
                                    resolution.EntryRevisionId, resolution.KnowledgeReleaseId, resolution.MatchKind?.ToString() ?? "Exact",
                                    canAuto ? ReviewRequirement.AutoAcceptedForDraft : ReviewRequirement.NeedsReview),
                                resolution.EvidenceIds ?? [], binding.Origin,
                                canAuto ? ReviewRequirement.AutoAcceptedForDraft : ReviewRequirement.NeedsReview,
                                canAuto ? [] : [RiskCodes.MissingEvidence],
                                canAuto ? OperationReviewStatus.AutoAcceptedForDraft : OperationReviewStatus.NeedsReview,
                                $"释义：{element.Label}", null, description, elementId));
                        }
                        else
                        {
                            issues.Add(new ValidationIssue(
                                resolution.Status switch
                                {
                                    LabelResolutionStatus.Ambiguous => AutomationErrorCodes.KnowledgeAmbiguous,
                                    LabelResolutionStatus.Conflict => AutomationErrorCodes.KnowledgeOppositeRisk,
                                    LabelResolutionStatus.NoMatch => AutomationErrorCodes.EvidenceMissing,
                                    _ => AutomationErrorCodes.KnowledgeStale,
                                },
                                "Warning",
                                resolution.Status switch
                                {
                                    LabelResolutionStatus.Ambiguous => $"画面元件「{element.Label}」有多个适用释义，需人工选择。",
                                    LabelResolutionStatus.Conflict => $"画面元件「{element.Label}」存在相反动作风险，未自动填写。",
                                    LabelResolutionStatus.NoMatch => $"画面元件「{element.Label}」没有匹配释义。",
                                    _ => $"画面元件「{element.Label}」的释义服务不可用。",
                                },
                                NodeKeyFor(path, node).Value, block.Id, elementId,
                                resolution.Candidates?.FirstOrDefault()?.EntryRevisionId,
                                Blocking: resolution.Status is LabelResolutionStatus.Ambiguous or LabelResolutionStatus.Conflict));
                        }
                    }
                    else if (resolution.Status == LabelResolutionStatus.Unique
                             && resolution.Description is { Length: > 0 } proposed
                             && CanonicalJson.Hash(proposed) != CanonicalJson.Hash(element.Description))
                    {
                        changes.Add(Operation(ChangeOperationKind.FillElementDescription, elementId.ToString("D"),
                            CanonicalJson.Hash(element.Description),
                            new ElementDescriptionPayload(NodeKeyFor(path, node).Value, block.Id, elementId, proposed,
                                resolution.EntryRevisionId, resolution.KnowledgeReleaseId, resolution.MatchKind?.ToString() ?? "Exact",
                                ReviewRequirement.NeedsReview), resolution.EvidenceIds ?? [], ChangeOrigin.ApprovedKnowledge,
                            ReviewRequirement.NeedsReview, [RiskCodes.ManualContentProtected],
                            OperationReviewStatus.NeedsReview, $"建议更新释义：{element.Label}", element.Description, proposed, elementId));
                        issues.Add(new ValidationIssue(AutomationErrorCodes.KnowledgeStale, "Info",
                            $"画面元件「{element.Label}」已有手工说明，库中说明不同；只生成差异，不覆盖。",
                            NodeKeyFor(path, node).Value, block.Id, elementId, resolution.EntryRevisionId));
                    }
                }
            }
        }

        var children = new List<DraftNodeDto>();
        for (var i = 0; i < node.OrderedChildren.Count(); i++)
        {
            var child = node.OrderedChildren.ElementAt(i);
            children.Add(await ConvertNodeAsync(child, path + "." + i, request, catalog, changes, bindings, issues, previous, ct));
        }

        var key = NodeKeyFor(path, node).Value;
        var content = module is null ? null : new DraftModuleContent(
            module.Key, title, module.Type, blocks, condition, module.Id,
            revision?.Version ?? module.Version, ModuleContentHash(blocks, condition));
        var fingerprint = DraftFingerprint(module?.Key, title ?? "", blocks, condition);
        if (previous.TryGetValue(path, out var prior) && prior.ModuleKey is not null && prior.ModuleKey == module?.Key)
        {
            // The same module slot keeps its identity across generations, and its content too: AI drafts and human
            // edits exist only in the previous revision — the library still has the template text. Without this
            // carry every new generation wiped the draft back to the template and lost the rewrite targets.
            key = prior.NodeKey;
            if (content is not null && prior.Content is { } priorContent
                && DraftFingerprint(prior.ModuleKey, prior.Title ?? "", priorContent.Blocks, prior.Condition) != fingerprint)
                content = priorContent with { Title = title, Condition = condition };
        }
        return new DraftNodeDto(key, node.Kind, title, node.Numbered, node.SortOrder, condition,
            module?.Key, node.ModuleId, node.PinnedVersion, node.Mode, content, children);
    }

    private static async Task<LabelResolution?> ResolveAsync(ScreenElement element, ScreenBlock block, Module module,
        DraftAssemblyRequest request, IKnowledgeCatalog catalog, CancellationToken ct)
    {
        if (request.KnowledgeReleaseId is null) return null;
        var lineage = JsonSerializer.Serialize(new
        {
            machineIds = request.Lineage.Chain.Select(m => m.Id).ToArray(),
            seriesId = request.Lineage.SeriesId,
        });
        var query = new LabelQuery(element.Label, element.Id, null, lineage, block.Caption, module.Key,
            element.Group, request.Lineage.Machine.Mechanisms, request.Lineage.Features, element.Kind,
            request.KnowledgeReleaseId.Value);
        var result = await catalog.ResolveAsync(query, ct);
        if (!result.IsSuccess || result.Value is null) return null;
        return result.Value;
    }

    private static ValidationIssue UnavailableIssue(ScreenElement element, ScreenBlock block, Module module) =>
        new(AutomationErrorCodes.KnowledgeStale, "Warning",
            $"知识服务不可用；画面元件「{element.Label}」保留原文，不能视为无匹配。", null, block.Id, element.Id);

    private static ChangeOperationDto Operation(ChangeOperationKind kind, string target, string? beforeHash, object payload,
        IReadOnlyList<Guid> evidenceIds, ChangeOrigin origin, ReviewRequirement requirement, IReadOnlyList<string> risks,
        OperationReviewStatus status, string title, string? before, string? after, Guid? elementId = null)
    {
        return new ChangeOperationDto(Guid.NewGuid(), kind,
            JsonSerializer.Serialize(new { target, elementId }), beforeHash, CanonicalJson.Serialize(payload),
            evidenceIds, origin, requirement, risks, status, title, before, after);
    }

    private static NodeKey NodeKeyFor(string path, ManualNode node)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("node:" + path));
        return new NodeKey(new Guid(bytes.AsSpan(0, 16)));
    }

    private static string ModuleContentHash(IReadOnlyList<Block> blocks, Condition? condition) =>
        CanonicalJson.Hash(new { blocks, condition });

    private static string DraftFingerprint(string? moduleKey, string title, IReadOnlyList<Block> blocks, Condition? condition) =>
        CanonicalJson.Hash(new { moduleKey, title, blocks, condition });

    private static IEnumerable<(string Path, DraftNodeDto Node)> Flatten(DraftDocument? document,
        string prefix = "")
    {
        if (document is null) yield break;
        for (var i = 0; i < document.Roots.Count; i++)
        {
            var path = prefix.Length == 0 ? i.ToString() : prefix + "." + i;
            yield return (path, document.Roots[i]);
            foreach (var child in FlattenNode(document.Roots[i], path)) yield return child;
        }
    }

    private static IEnumerable<(string Path, DraftNodeDto Node)> FlattenNode(DraftNodeDto node, string path)
    {
        for (var i = 0; i < node.Children.Count; i++)
        {
            var childPath = path + "." + i;
            yield return (childPath, node.Children[i]);
            foreach (var nested in FlattenNode(node.Children[i], childPath)) yield return nested;
        }
    }
}

public static class DraftValidator
{
    public static ValidationReport Validate(Guid revisionId, DraftDocument document, IReadOnlyList<ChangeOperationDto> changes,
        DraftDocument? before = null)
    {
        var issues = new List<ValidationIssue>();
        foreach (var change in changes)
        {
            if (change.RiskCodes.Contains(RiskCodes.VoltageAmbiguity))
                issues.Add(new ValidationIssue(AutomationErrorCodes.FactConflict, "Warning",
                    "电压用途未解决；正式发布前必须人工核实。", Blocking: true));
        }
        Visit(document.Roots);
        var aiNodeKeys = changes.Where(c => c.Origin is ChangeOrigin.Ai or ChangeOrigin.Approximate)
            .Select(PayloadNodeKey).Where(k => k is not null).Select(k => k!.Value).ToHashSet();
        foreach (var node in FlattenNodes(document.Roots))
        {
            if (node.ModuleKey?.StartsWith("safety.", StringComparison.Ordinal) == true && aiNodeKeys.Contains(node.NodeKey))
                issues.Add(new ValidationIssue(AutomationErrorCodes.ReviewBlocked, "Error",
                    $"安全模块「{node.ModuleKey}」出现 AI 变更。", node.NodeKey, Blocking: true));
        }

        void Visit(IReadOnlyList<DraftNodeDto> nodes)
        {
            foreach (var node in nodes)
            {
                foreach (var screen in node.Content?.Blocks.OfType<ScreenBlock>() ?? [])
                    foreach (var element in screen.Elements.Where(e => string.IsNullOrWhiteSpace(e.Description)))
                        issues.Add(new ValidationIssue(AutomationErrorCodes.EvidenceMissing, "Warning",
                            $"画面元件「{element.Label}」尚未填写说明。", node.NodeKey, screen.Id, element.Id, Blocking: true));
                if (node.Content is { Blocks.Count: 0 } && node.Kind == NodeKind.Module)
                    issues.Add(new ValidationIssue(AutomationErrorCodes.EvidenceCoverageIncomplete, "Warning",
                        $"模块「{node.Title}」没有内容。", node.NodeKey, Blocking: true));
                if (before is not null)
                {
                    var old = FlattenNodes(before.Roots).FirstOrDefault(n => n.ModuleKey == node.ModuleKey && n.Title == node.Title);
                    if (old?.Content is { } oldContent && node.Content is { } newContent)
                    {
                        var oldLabels = oldContent.Blocks.OfType<ScreenBlock>().SelectMany(b => b.Elements.Select(e => e.Label)).ToList();
                        var newLabels = newContent.Blocks.OfType<ScreenBlock>().SelectMany(b => b.Elements.Select(e => e.Label)).ToList();
                        if (!oldLabels.SequenceEqual(newLabels, StringComparer.Ordinal))
                            issues.Add(new ValidationIssue(AutomationErrorCodes.ModelLiteralChanged, "Error",
                                $"模块「{node.Title}」的 HMI 原文发生变化；原文必须保持。", node.NodeKey, Blocking: true));
                    }
                }
                // Titles and block text both count: the renderer reports pending titles, so the draft validator must own the
                // same issue with the node key, otherwise one pending node produced two un-relatable confirmations.
                var pendingInTitle = new[] { node.Title, node.Content?.Title }
                    .Any(text => text is not null && text.Contains("【待確認】", StringComparison.Ordinal));
                var pendingInBlocks = (node.Content?.Blocks ?? []).SelectMany(b => b.Texts())
                    .Any(text => text.Contains("【待確認】", StringComparison.Ordinal));
                if (pendingInTitle || pendingInBlocks)
                    issues.Add(new ValidationIssue("content.pending", "Warning",
                        $"「{node.Title ?? node.ModuleKey ?? node.NodeKey.ToString("D")}」含有【待確認】内容，正式发布前必须由人工确认。",
                        node.NodeKey, Blocking: true));
                Visit(node.Children);
            }
        }
        return new ValidationReport(revisionId, AutomationLimits.PolicyVersion, issues, DateTime.UtcNow);
    }

    private static Guid? PayloadNodeKey(ChangeOperationDto change)
    {
        try
        {
            var node = JsonNode.Parse(change.AfterPayloadJson) as JsonObject;
            return node?["NodeKey"] is JsonValue value && value.TryGetValue<Guid>(out var id) ? id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<DraftNodeDto> FlattenNodes(IReadOnlyList<DraftNodeDto> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in FlattenNodes(node.Children)) yield return child;
        }
    }
}

public static class TranslationStage
{
    public static TranslationSnapshot Build(string language, IEnumerable<string> sourceTexts,
        IReadOnlyDictionary<string, string> translationMemory, IReadOnlySet<string> reviewed, IReadOnlyList<string> variables)
    {
        var issues = new List<ValidationIssue>();
        var reviewedBySource = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in sourceTexts.Distinct(StringComparer.Ordinal))
        {
            if (!translationMemory.TryGetValue(source, out var translation) || !reviewed.Contains(source))
            {
                issues.Add(new ValidationIssue("translation.missing", "Warning", "缺少已审核译文。"));
                continue;
            }
            var sourceTokens = ProtectedTokens(source).Concat(variables).ToHashSet(StringComparer.Ordinal);
            var translatedTokens = ProtectedTokens(translation).ToHashSet(StringComparer.Ordinal);
            if (!sourceTokens.SetEquals(translatedTokens))
                issues.Add(new ValidationIssue(AutomationErrorCodes.ModelLiteralChanged, "Error", "译文改变了变量或占位符。", Blocking: true));
            var sourceNumbers = Numbers(source);
            var translationNumbers = Numbers(translation);
            if (!sourceNumbers.All(translationNumbers.Contains))
                issues.Add(new ValidationIssue("translation.variable", "Error", "译文缺少原文的数字或单位。", Blocking: true));
            reviewedBySource[source] = translation;
        }
        var hash = CanonicalJson.Hash(new { language, reviewedBySource });
        return new TranslationSnapshot(language, reviewedBySource, issues, hash);
    }

    private static IEnumerable<string> ProtectedTokens(string text) =>
        Regex.Matches(text, @"\{[^}]+\}|【[^】]+】").Select(m => m.Value);

    private static HashSet<string> Numbers(string text) =>
        Regex.Matches(text, @"\d+(?:\.\d+)?").Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
}
