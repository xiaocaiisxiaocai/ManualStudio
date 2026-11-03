using System.Text.Json;
using System.Text.RegularExpressions;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Model;
using ManualStudio.Language;

namespace ManualStudio.Automation.Contracts.Knowledge;

public sealed record KnowledgeContextRule(
    string? Group,
    string? ScreenTitle,
    ElementKind? Kind,
    IReadOnlyList<string> MechanismTags,
    IReadOnlyList<string> Features,
    IReadOnlyList<string> Directions,
    string? Variant)
{
    public static KnowledgeContextRule FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(null, null, null, [], [], [], null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new KnowledgeContextRule(
                Text(root, "group"), Text(root, "screenTitle"),
                Enum.TryParse<ElementKind>(Text(root, "kind"), true, out var kind) ? kind : null,
                Strings(root, "mechanismTags"), Strings(root, "features"), Strings(root, "direction"),
                Text(root, "variant"));
        }
        catch (JsonException)
        {
            return new(null, null, null, [], [], [], null);
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IReadOnlyList<string> Strings(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return [];
        return value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString()!).ToList(),
            JsonValueKind.String => [value.GetString()!],
            _ => [],
        };
    }
}

public sealed record MachineScopeSnapshot(IReadOnlyList<int> MachineIds, int? SeriesId)
{
    public static MachineScopeSnapshot Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new([], null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var ids = root.TryGetProperty("machineIds", out var machines) && machines.ValueKind == JsonValueKind.Array
                ? machines.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out _)).Select(v => v.GetInt32()).ToList()
                : [];
            var series = root.TryGetProperty("seriesId", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var sid) ? sid : (int?)null;
            return new MachineScopeSnapshot(ids, series);
        }
        catch (JsonException)
        {
            return new MachineScopeSnapshot([], null);
        }
    }
}

/// <summary>
/// Resolves one label against a fixed published release. Ambiguity is never broken by database id; the most
/// specific scope/context wins, and an Unknown applicability in a more specific candidate prevents falling back.
/// </summary>
public static class KnowledgeResolver
{
    public static LabelResolution Resolve(LabelQuery query, IReadOnlyList<KnowledgeEntryRevisionDto> revisions)
    {
        var key = TextMatching.Normalize(query.RawLabel);
        if (key.Length == 0)
            return LabelResolution.NoMatch([], query.KnowledgeReleaseId);

        var lineage = MachineScopeSnapshot.Parse(query.MachineLineageSnapshot);
        var matches = new List<ResolvedMatch>();
        foreach (var revision in revisions)
        {
            var matchKind = MatchKindOf(query, revision, key);
            if (matchKind is null) continue;
            var scope = ScopeApplicability(revision.ScopeOwnerKey, lineage);
            var rule = KnowledgeContextRule.FromJson(revision.ContextRuleJson);
            var context = ContextApplicability(rule, query);
            matches.Add(new ResolvedMatch(revision, matchKind.Value, scope, context, rule));
        }

        if (matches.Count == 0)
            return LabelResolution.NoMatch(CheckedScopes(lineage), query.KnowledgeReleaseId);

        matches = matches.Where(m => m.Scope != ApplicabilityMatch.No).ToList();
        if (matches.Count == 0)
            return LabelResolution.NoMatch(CheckedScopes(lineage), query.KnowledgeReleaseId);

        var bestRank = matches.Min(m => ScopeRank(m.Revision.ScopeOwnerKey));
        var best = matches.Where(m => ScopeRank(m.Revision.ScopeOwnerKey) == bestRank)
            .Where(m => m.Context != ApplicabilityMatch.No).ToList();
        if (best.Count == 0)
            return LabelResolution.NoMatch(CheckedScopes(lineage), query.KnowledgeReleaseId);

        var maxSpecificity = best.Max(m => ContextSpecificity(m.Rule));
        var top = best.Where(m => ContextSpecificity(m.Rule) == maxSpecificity).ToList();
        if (top.Any(m => m.Context == ApplicabilityMatch.Unknown || m.Scope == ApplicabilityMatch.Unknown))
        {
            return new LabelResolution(LabelResolutionStatus.Ambiguous,
                Candidates: top.Select(ToCandidate).ToList(),
                MissingContext: top.Where(m => m.Context == ApplicabilityMatch.Unknown || m.Scope == ApplicabilityMatch.Unknown)
                    .Select(m => m.Scope == ApplicabilityMatch.Unknown ? "机型谱系未知，不能判断该条目是否适用。" : MissingContextText(m.Revision))
                    .Distinct().ToList(),
                RiskCodes: [AutomationErrorCodes.KnowledgeMissingContext],
                CheckedScopes: CheckedScopes(lineage), KnowledgeReleaseId: query.KnowledgeReleaseId);
        }

        best = top.Where(m => m.Context == ApplicabilityMatch.Yes).ToList();
        if (best.Count == 0)
            return LabelResolution.NoMatch(CheckedScopes(lineage), query.KnowledgeReleaseId);

        var distinct = best.Select(m => m.Revision.ContentHash).Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count > 1)
        {
            var opposite = HasOppositeRisk(query, best);
            return new LabelResolution(opposite ? LabelResolutionStatus.Conflict : LabelResolutionStatus.Ambiguous,
                Candidates: best.Select(ToCandidate).ToList(),
                RiskCodes: opposite ? [AutomationErrorCodes.KnowledgeOppositeRisk, RiskCodes.OppositeAction] : [AutomationErrorCodes.KnowledgeAmbiguous],
                CheckedScopes: CheckedScopes(lineage), KnowledgeReleaseId: query.KnowledgeReleaseId);
        }

        var winner = best.OrderBy(m => ContextSpecificity(m.Rule)).First();
        if (winner.Revision.Kind == KnowledgeEntryKind.Pattern && PatternMatch(query, winner.Revision, out var bound))
            winner = winner with { BoundParameters = bound };
        var oppositeRisk = HasOppositeRisk(query, [winner]);
        var auto = !oppositeRisk
                   && winner.Revision.Verification == KnowledgeVerificationState.Approved
                   && winner.Kind is LabelMatchKind.Exact or LabelMatchKind.ApprovedAlias or LabelMatchKind.ApprovedPattern;
        var description = RenderDescription(winner, query);
        if (description is null)
        {
            return new LabelResolution(LabelResolutionStatus.Ambiguous,
                Candidates: best.Select(ToCandidate).ToList(),
                MissingContext: ["句式模板需要机构或画面上下文，当前输入不足。"],
                RiskCodes: [AutomationErrorCodes.KnowledgeMissingContext],
                CheckedScopes: CheckedScopes(lineage), KnowledgeReleaseId: query.KnowledgeReleaseId);
        }

        return new LabelResolution(oppositeRisk ? LabelResolutionStatus.Conflict : LabelResolutionStatus.Unique,
            winner.Revision.Id, winner.Revision.Kind == KnowledgeEntryKind.Pattern ? winner.Revision.Id : null,
            winner.Kind, description, BoundParameters: winner.BoundParameters,
            RiskCodes: oppositeRisk ? [RiskCodes.OppositeAction] : [],
            CheckedScopes: CheckedScopes(lineage), KnowledgeReleaseId: query.KnowledgeReleaseId, CanAutoApply: auto);
    }

    private sealed record ResolvedMatch(KnowledgeEntryRevisionDto Revision, LabelMatchKind Kind, ApplicabilityMatch Scope,
        ApplicabilityMatch Context, KnowledgeContextRule Rule, IReadOnlyList<BoundParameter>? BoundParameters = null);

    private static LabelMatchKind? MatchKindOf(LabelQuery query, KnowledgeEntryRevisionDto revision, string key)
    {
        if (revision.Language != query.Language) return null;
        if (revision.Kind == KnowledgeEntryKind.Pattern)
            return PatternMatch(query, revision, out _) ? LabelMatchKind.ApprovedPattern : null;
        if (TextMatching.Normalize(revision.RawLabel) == key) return LabelMatchKind.Exact;
        return revision.Aliases.Any(a => TextMatching.Normalize(a) == key) ? LabelMatchKind.ApprovedAlias : null;
    }

    private static bool PatternMatch(LabelQuery query, KnowledgeEntryRevisionDto revision,
        out IReadOnlyList<BoundParameter>? parameters)
    {
        parameters = null;
        var json = revision.ParametersJson;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("regex", out var regexElement) ||
                !doc.RootElement.TryGetProperty("template", out var templateElement)) return false;
            var regexText = regexElement.GetString();
            var template = templateElement.GetString();
            if (string.IsNullOrWhiteSpace(regexText) || string.IsNullOrWhiteSpace(template)) return false;
            var regex = new Regex(regexText, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            var match = regex.Match(query.RawLabel.Trim());
            if (!match.Success) return false;
            var list = new List<BoundParameter>();
            for (var i = 1; i < match.Groups.Count; i++)
                if (match.Groups[i].Success) list.Add(new BoundParameter(i.ToString(), match.Groups[i].Value));
            parameters = list;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string? RenderDescription(ResolvedMatch match, LabelQuery query)
    {
        if (match.Revision.Kind != KnowledgeEntryKind.Pattern) return match.Revision.Description;
        if (match.Revision.ParametersJson is null) return null;
        using var doc = JsonDocument.Parse(match.Revision.ParametersJson);
        if (!doc.RootElement.TryGetProperty("template", out var templateElement)) return null;
        var template = templateElement.GetString();
        if (template is null) return null;
        if (template.Contains("{group}", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(query.Group))
            return null; // never fill a mechanism with a default word and call it exact
        var rendered = template;
        if (!string.IsNullOrWhiteSpace(query.Group)) rendered = rendered.Replace("{group}", query.Group);
        rendered = rendered.Replace("{label}", query.RawLabel.Trim());
        if (match.BoundParameters is not null)
            foreach (var parameter in match.BoundParameters)
                rendered = rendered.Replace("{" + parameter.Name + "}", parameter.Value);
        return rendered;
    }

    private static ApplicabilityMatch ScopeApplicability(string scopeOwnerKey, MachineScopeSnapshot lineage)
    {
        if (scopeOwnerKey == KnowledgeScopeKey.Builtin) return ApplicabilityMatch.Yes;
        if (scopeOwnerKey.StartsWith("series:", StringComparison.Ordinal))
        {
            if (lineage.SeriesId is null) return ApplicabilityMatch.Unknown;
            return int.TryParse(scopeOwnerKey.AsSpan(7), out var id) && lineage.SeriesId == id
                ? ApplicabilityMatch.Yes : ApplicabilityMatch.No;
        }
        if (scopeOwnerKey.StartsWith("machine:", StringComparison.Ordinal))
        {
            if (lineage.MachineIds.Count == 0) return ApplicabilityMatch.Unknown;
            return int.TryParse(scopeOwnerKey.AsSpan(8), out var id) && lineage.MachineIds.Contains(id)
                ? ApplicabilityMatch.Yes : ApplicabilityMatch.No;
        }
        return ApplicabilityMatch.Unknown;
    }

    private static ApplicabilityMatch ContextApplicability(KnowledgeContextRule rule, LabelQuery query)
    {
        if (rule.Group is { Length: > 0 })
        {
            if (string.IsNullOrWhiteSpace(query.Group)) return ApplicabilityMatch.Unknown;
            if (TextMatching.Normalize(rule.Group) != TextMatching.Normalize(query.Group)) return ApplicabilityMatch.No;
        }
        if (rule.ScreenTitle is { Length: > 0 })
        {
            if (string.IsNullOrWhiteSpace(query.ScreenTitle)) return ApplicabilityMatch.Unknown;
            if (TextMatching.Normalize(rule.ScreenTitle) != TextMatching.Normalize(query.ScreenTitle)) return ApplicabilityMatch.No;
        }
        if (rule.Kind is { } kind && query.ExpectedKind is { } expected && kind != expected) return ApplicabilityMatch.No;
        foreach (var feature in rule.Features)
        {
            if (query.Features.Count == 0) return ApplicabilityMatch.Unknown;
            if (!query.Features.Contains(feature, StringComparer.OrdinalIgnoreCase)) return ApplicabilityMatch.No;
        }
        foreach (var tag in rule.MechanismTags)
        {
            if (query.MechanismTags.Count == 0) return ApplicabilityMatch.Unknown;
            if (!query.MechanismTags.Contains(tag, StringComparer.OrdinalIgnoreCase)) return ApplicabilityMatch.No;
        }
        foreach (var direction in rule.Directions)
        {
            var evidence = query.RawLabel + " " + (query.Group ?? "");
            if (!evidence.Contains(direction, StringComparison.Ordinal)) return ApplicabilityMatch.No;
        }
        if (rule.Variant is { Length: > 0 })
        {
            if (string.IsNullOrWhiteSpace(query.RawLabel)) return ApplicabilityMatch.Unknown;
            if (!query.RawLabel.Contains(rule.Variant, StringComparison.Ordinal)) return ApplicabilityMatch.No;
        }
        return ApplicabilityMatch.Yes;
    }

    private static int ScopeRank(string scopeOwnerKey) =>
        scopeOwnerKey == KnowledgeScopeKey.Builtin ? 2 : scopeOwnerKey.StartsWith("series:", StringComparison.Ordinal) ? 1 : 0;

    private static int ContextSpecificity(KnowledgeContextRule rule) =>
        (rule.Group is null ? 0 : 1) + (rule.ScreenTitle is null ? 0 : 1) + (rule.Kind is null ? 0 : 1)
        + rule.Features.Count + rule.MechanismTags.Count + rule.Directions.Count + (rule.Variant is null ? 0 : 1);

    private static bool HasOppositeRisk(LabelQuery query, IReadOnlyList<ResolvedMatch> matches)
    {
        var raw = query.RawLabel;
        var key = TextMatching.Normalize(raw);
        var oppositeKey = key.Contains('+') ? key.Replace('+', '-')
            : key.Contains('-') ? key.Replace('-', '+')
            : key.Contains('左') ? key.Replace('左', '右')
            : key.Contains('右') ? key.Replace('右', '左') : null;
        if (oppositeKey is null) return false;
        foreach (var match in matches)
        {
            if (TextMatching.Normalize(match.Revision.RawLabel) == oppositeKey
                || match.Revision.Aliases.Any(a => TextMatching.Normalize(a) == oppositeKey))
                return true;
            var description = match.Revision.Description;
            if (key.Contains('+') && ContainsAny(description, "後退", "后退", "下降", "縮", "缩", "關閉", "关闭")) return true;
            if (key.Contains('-') && ContainsAny(description, "前進", "前进", "上升", "伸", "開啟", "开启")) return true;
            if (key.Contains('左') && description.Contains('右')) return true;
            if (key.Contains('右') && description.Contains('左')) return true;
        }
        return false;
    }

    private static bool ContainsAny(string text, params string[] needles) =>
        needles.Any(n => text.Contains(n, StringComparison.Ordinal));

    private static LabelCandidate ToCandidate(ResolvedMatch match) => new(match.Revision.Id, match.Revision.Description,
        match.Kind, match.Context, [], match.BoundParameters, match.Revision.ScopeOwnerKey,
        match.Revision.Kind == KnowledgeEntryKind.Pattern ? match.Revision.Id : null);

    private static string MissingContextText(KnowledgeEntryRevisionDto revision) =>
        string.IsNullOrWhiteSpace(revision.ContextRuleJson) ? "作用域或上下文未知" : revision.ContextRuleJson;

    private static IReadOnlyList<string> CheckedScopes(MachineScopeSnapshot lineage)
    {
        var scopes = new List<string> { "builtin" };
        scopes.AddRange(lineage.MachineIds.Select(id => KnowledgeScopeKey.Machine(id)));
        if (lineage.SeriesId is int series) scopes.Add(KnowledgeScopeKey.Series(series));
        return scopes;
    }
}
