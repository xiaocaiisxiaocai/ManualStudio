using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ManualStudio.Core.Model;
using ManualStudio.Language;

namespace ManualStudio.Import.Automation;

public enum ExplanationClassification
{
    LabelDescription,
    SameLabelVariants,
    MissingLabelDescription,
    GroupHeading,
    NavigationMultilingual,
    TableInstruction,
    ImageAdjacency,
    ScreenNarrative,
}

public sealed record ExplanationLocation(LocatedLocator Locator, string RawText, string RawTextHash);

public sealed record ExplanationTemplateProposal(
    string Regex,
    string Template,
    string Description,
    IReadOnlyList<string> SampleLabels,
    bool BackfillVerified);

public sealed record ExplanationCandidate(
    string Fingerprint,
    string? RawLabel,
    string LabelKey,
    string Description,
    string DescriptionKey,
    string ContextKey,
    string? ContextJson,
    string? GroupHeading,
    string? ScreenTitle,
    ExplanationClassification Classification,
    ElementKind ElementKind,
    IReadOnlyList<ExplanationLocation> Locations,
    IReadOnlyList<string> RiskCodes,
    bool HasImageAdjacencyOnly,
    ExplanationTemplateProposal? TemplateProposal = null)
{
    public bool IsLabelDefinition => Classification is ExplanationClassification.LabelDescription
        or ExplanationClassification.SameLabelVariants or ExplanationClassification.MissingLabelDescription;
}

public sealed record ExplanationGroup(
    string LabelKey,
    string Classification,
    IReadOnlyList<ExplanationCandidate> Candidates,
    bool HasConflict,
    IReadOnlyList<string> RiskCodes,
    ExplanationTemplateProposal? SuggestedTemplate);

public sealed record ExplanationParseStats(
    int Blocks,
    int ColonCandidates,
    int LabelDescriptions,
    int NormalizedLabels,
    int SameLabelVariantGroups,
    int MissingLabelDescriptions,
    int GroupHeadingCandidates,
    int NavigationLines,
    int Tables,
    int ImageOccurrences,
    int UniqueMedia);

public sealed record ExplanationParseResult(
    IReadOnlyList<ExplanationCandidate> Candidates,
    IReadOnlyList<ExplanationGroup> Groups,
    ExplanationParseStats Stats,
    IReadOnlyList<string> Warnings,
    string ParserVersion)
{
    public const string CurrentParserVersion = "explanation-docx-v1";
}

/// <summary>
/// Parses the human explanation DOCX into review candidates. Nothing here is approved knowledge:
/// short headings stay candidates, colon-less text is a screen narrative, navigation lines never become aliases,
/// software guidance tables are recorded but excluded from the button library, and image adjacency never invents OCR or boxes.
/// </summary>
public static class ExplanationParser
{
    private const string ParserVersion = ExplanationParseResult.CurrentParserVersion;
    private static readonly char[] Colons = [':', '：'];

    public static ExplanationParseResult Parse(LocatedDocument document)
    {
        var candidates = new List<ExplanationCandidate>();
        var warnings = new List<string>(document.Warnings);
        var colonCount = 0;
        string? heading = null;
        string? screenTitle = null;
        var blocks = document.Blocks;

        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.Kind == LocatedBlockKind.ImageAnchor)
            {
                var adjacent = AdjacentText(blocks, i, 3);
                if (adjacent.Count > 0)
                    candidates.Add(ImageCandidate(block, adjacent, heading, screenTitle));
                else
                    warnings.Add($"图片 {block.Locator.ImageOccurrenceOrdinal} 没有相邻文字，只能作为图片锚点保留。");
                continue;
            }

            if (block.Kind == LocatedBlockKind.Table)
            {
                var software = IsSoftwareGuide(block);
                candidates.Add(new ExplanationCandidate(
                    Fingerprint("table", block.Locator.TableIndex?.ToString() ?? block.Index.ToString(), block.Text),
                    null, $"__table__:{block.Locator.TableIndex}", block.Text, DescriptionKey(block.Text),
                    $"table|{block.Locator.TableIndex}", JsonSerializer.Serialize(new { table = block.Locator.TableIndex }),
                    heading, screenTitle, ExplanationClassification.TableInstruction, ElementKind.Other,
                    [Location(block)], software ? ["software-settings-table"] : ["table-instruction"],
                    false));
                continue;
            }

            var text = block.Text.Trim();
            if (text.Length == 0) continue;
            if (IsNavigation(text))
            {
                candidates.Add(new ExplanationCandidate(
                    Fingerprint("nav", text, ""), null, "__navigation", text, DescriptionKey(text),
                    "navigation", JsonSerializer.Serialize(new { navigation = true }), heading, screenTitle,
                    ExplanationClassification.NavigationMultilingual, ElementKind.Navigation, [Location(block)],
                    ["language-contrast-not-alias"], false));
                continue;
            }

            var colon = text.IndexOfAny(Colons);
            if (colon >= 0)
            {
                colonCount++;
                var rawLabel = text[..colon].Trim();
                var description = text[(colon + 1)..].Trim();
                if (rawLabel.Length == 0)
                {
                    candidates.Add(new ExplanationCandidate(
                        Fingerprint("missing", description, heading ?? ""), null, $"__missing__:{Hash(DescriptionKey(description))}",
                        description, DescriptionKey(description), ContextKey(heading, null, description),
                        ContextJson(heading, null, description, screenTitle), heading, screenTitle,
                        ExplanationClassification.MissingLabelDescription, GuessKind("", description),
                        [Location(block)], ["missing-label"], false));
                    continue;
                }
                if (description.Length == 0)
                {
                    candidates.Add(HeadingCandidate(block, rawLabel, heading, screenTitle));
                    heading = rawLabel;
                    continue;
                }
                var labelKey = LabelKey(rawLabel);
                var candidate = new ExplanationCandidate(
                    Fingerprint("label", labelKey, DescriptionKey(description), ContextKey(heading, rawLabel, description)),
                    rawLabel, labelKey, description, DescriptionKey(description),
                    ContextKey(heading, rawLabel, description), ContextJson(heading, rawLabel, description, screenTitle),
                    heading, screenTitle, ExplanationClassification.LabelDescription, GuessKind(rawLabel, description),
                    [Location(block)], [], false);
                var existing = candidates.FirstOrDefault(c => c.Fingerprint == candidate.Fingerprint);
                if (existing is null) candidates.Add(candidate);
                else candidates[candidates.IndexOf(existing)] = existing with { Locations = [.. existing.Locations, .. candidate.Locations] };
                continue;
            }

            if (IsHeading(text, block))
            {
                var candidate = HeadingCandidate(block, text, heading, screenTitle);
                candidates.Add(candidate);
                heading = text;
                if (block.StyleName == "3") screenTitle = text;
                continue;
            }

            candidates.Add(new ExplanationCandidate(
                Fingerprint("narrative", text, heading ?? ""), null, $"__narrative__:{Hash(DescriptionKey(text))}", text,
                DescriptionKey(text), ContextKey(heading, null, text), ContextJson(heading, null, text, screenTitle),
                heading, screenTitle, ExplanationClassification.ScreenNarrative, ElementKind.Other,
                [Location(block)], ["screen-narrative-not-label"], false));
        }

        // Identical headings are merged while every occurrence remains traceable.
        var merged = new List<ExplanationCandidate>();
        foreach (var candidate in candidates)
        {
            if (candidate.Classification == ExplanationClassification.GroupHeading)
            {
                var same = merged.FirstOrDefault(c => c.Classification == ExplanationClassification.GroupHeading
                    && c.LabelKey == candidate.LabelKey);
                if (same is not null)
                {
                    merged[merged.IndexOf(same)] = same with { Locations = [.. same.Locations, .. candidate.Locations] };
                    continue;
                }
            }
            merged.Add(candidate);
        }

        var groups = BuildGroups(merged);
        var labels = merged.Where(c => c.IsLabelDefinition && c.RawLabel is { Length: > 0 })
            .Select(c => c.LabelKey).Distinct(StringComparer.Ordinal).Count();
        var variantGroups = groups.Count(g => g.Classification == nameof(ExplanationClassification.SameLabelVariants));
        var stats = new ExplanationParseStats(
            blocks.Count,
            colonCount,
            merged.Count(c => c.Classification == ExplanationClassification.LabelDescription),
            labels,
            variantGroups,
            merged.Count(c => c.Classification == ExplanationClassification.MissingLabelDescription),
            merged.Count(c => c.Classification == ExplanationClassification.GroupHeading),
            merged.Count(c => c.Classification == ExplanationClassification.NavigationMultilingual),
            blocks.Count(b => b.Kind == LocatedBlockKind.Table),
            document.Images.Count,
            document.Images.Select(i => i.ImageHash).Distinct(StringComparer.Ordinal).Count());
        return new ExplanationParseResult(merged, groups, stats, warnings, ParserVersion);
    }

    private static List<ExplanationGroup> BuildGroups(IReadOnlyList<ExplanationCandidate> candidates)
    {
        var groups = new List<ExplanationGroup>();
        foreach (var kind in new[]
                 {
                     ExplanationClassification.LabelDescription, ExplanationClassification.MissingLabelDescription,
                     ExplanationClassification.GroupHeading, ExplanationClassification.NavigationMultilingual,
                     ExplanationClassification.TableInstruction, ExplanationClassification.ImageAdjacency,
                     ExplanationClassification.ScreenNarrative,
                 })
        {
            foreach (var bucket in candidates.Where(c => c.Classification == kind).GroupBy(c => c.LabelKey, StringComparer.Ordinal))
            {
                var list = bucket.ToList();
                var conflict = kind is ExplanationClassification.LabelDescription
                    && list.GroupBy(c => c.ContextKey, StringComparer.Ordinal).Any(g =>
                        g.Select(c => c.DescriptionKey).Distinct(StringComparer.Ordinal).Count() > 1);
                var variants = kind == ExplanationClassification.LabelDescription
                    && list.Select(c => c.DescriptionKey).Distinct(StringComparer.Ordinal).Count() > 1;
                var classification = variants ? nameof(ExplanationClassification.SameLabelVariants) : kind.ToString();
                var risk = new List<string>();
                if (variants) risk.Add("same-label-variant");
                if (conflict) risk.Add("same-label-same-context-conflict");
                if (list.Any(c => c.HasImageAdjacencyOnly)) risk.Add("image-adjacency-only");
                var template = TemplateProposalEngine.Propose(list);
                groups.Add(new ExplanationGroup(bucket.Key, classification, list, conflict, risk, template));
            }
        }
        return groups;
    }

    private static ExplanationCandidate HeadingCandidate(LocatedBlock block, string text, string? heading, string? screenTitle) =>
        new(Fingerprint("heading", LabelKey(text), ""), text, LabelKey(text), "", "", ContextKey(heading, text, ""),
            ContextJson(heading, text, "", screenTitle), heading, screenTitle,
            ExplanationClassification.GroupHeading, ElementKind.Other, [Location(block)],
            ["group-heading-candidate"], false);

    private static ExplanationCandidate ImageCandidate(LocatedBlock block, IReadOnlyList<LocatedBlock> adjacent,
        string? heading, string? screenTitle)
    {
        var description = string.Join("\n", adjacent.Select(a => a.Text)).Trim();
        var locator = block.Locator;
        return new ExplanationCandidate(
            Fingerprint("image", locator.ImageHash ?? "", locator.ImageOccurrenceOrdinal?.ToString() ?? "", DescriptionKey(description)),
            null, $"__image__:{locator.ImageHash}:{locator.ImageOccurrenceOrdinal}", description, DescriptionKey(description),
            ContextKey(heading, null, description), ContextJson(heading, null, description, screenTitle),
            heading, screenTitle, ExplanationClassification.ImageAdjacency, ElementKind.Other,
            [Location(block), .. adjacent.Select(Location)], ["image-adjacency-only", "no-box-no-ocr"],
            HasImageAdjacencyOnly: true);
    }

    private static List<LocatedBlock> AdjacentText(IReadOnlyList<LocatedBlock> blocks, int index, int count)
    {
        var result = new List<LocatedBlock>();
        for (var i = index + 1; i < blocks.Count && result.Count < count; i++)
        {
            var candidate = blocks[i];
            if (candidate.Kind is LocatedBlockKind.ImageAnchor or LocatedBlockKind.Table) break;
            if (string.IsNullOrWhiteSpace(candidate.Text)) continue;
            result.Add(candidate);
        }
        return result;
    }

    private static bool IsSoftwareGuide(LocatedBlock block) =>
        (block.TableRows?.Count ?? 0) == 0
        || block.Text.Contains("Common Settings", StringComparison.OrdinalIgnoreCase)
        || block.Text.Contains("Password", StringComparison.OrdinalIgnoreCase)
        || block.Text.Contains("密码", StringComparison.Ordinal) || block.Text.Contains("密碼", StringComparison.Ordinal)
        || block.Text.Contains("软件", StringComparison.Ordinal) || block.Text.Contains("軟體", StringComparison.Ordinal)
        || block.Text.Contains("設定步驟", StringComparison.Ordinal);

    private static bool IsNavigation(string text) =>
        Regex.IsMatch(text, @"[\u0E00-\u0E7F]") && Regex.IsMatch(text, "[A-Za-z]")
        && !text.Contains(':') && !text.Contains('：');

    private static bool IsHeading(string text, LocatedBlock block)
    {
        if (text.Length > 20) return false;
        if (text.EndsWith('。') || text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('？') || text.EndsWith('?'))
            return false;
        if (Regex.IsMatch(text, @"^\d+[\.、]?$")) return false;
        return true;
    }

    public static string LabelKey(string? raw) => TextMatching.Normalize(raw);

    public static string DescriptionKey(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return "";
        var folded = description.Normalize(NormalizationForm.FormKC);
        return Regex.Replace(folded.Trim(), @"\s+", "");
    }

    public static string ContextKey(string? heading, string? label, string description)
    {
        var tokens = new List<string>();
        foreach (var token in new[] { "左", "右", "上", "下", "前", "後", "后", "升", "降", "伸", "縮", "缩", "取", "放", "投板", "收板", "批次", "清零", "主電源", "控制電源" })
            if ((label ?? "").Contains(token) || description.Contains(token)) tokens.Add(token);
        return $"{LabelKey(heading)}|{string.Join(",", tokens.Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal))}";
    }

    private static string ContextJson(string? heading, string? label, string description, string? screenTitle) =>
        JsonSerializer.Serialize(new
        {
            heading, label, screenTitle,
            direction = new[] { "左", "右", "上", "下", "前", "後", "升", "降", "伸", "縮", "取", "放" }
                .Where(t => (label ?? "").Contains(t) || description.Contains(t)).ToArray(),
            variant = new[] { "投板", "收板", "批次", "清零" }.Where(t => description.Contains(t)).ToArray(),
        });

    private static ElementKind GuessKind(string label, string description)
    {
        if (label.Contains("燈") || label.Contains("灯") || description.Contains("燈亮") || description.Contains("灯亮"))
            return ElementKind.Lamp;
        if (description.Contains("此處顯示") || description.Contains("此处显示") || label.Contains("顯示")
            || label.Contains("显示") || label.Contains("產量") || label.Contains("产量"))
            return ElementKind.Display;
        if (description.Contains("輸入") || description.Contains("输入") || description.Contains("輸入值"))
            return ElementKind.Input;
        if (label.Contains("畫面") || label.Contains("画面") || description.Contains("進入") || description.Contains("进入"))
            return ElementKind.Navigation;
        if (description.Contains("開啟") || description.Contains("开启") || description.Contains("關閉") || description.Contains("关闭"))
            return ElementKind.Toggle;
        return ElementKind.Button;
    }

    private static ExplanationLocation Location(LocatedBlock block) =>
        new(block.Locator, block.Text, Hash(block.Text));

    private static string Fingerprint(params string[] parts) => Hash(string.Join("\u001F", parts));

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}

/// <summary>
/// Proposes a {group} sentence template only when every sample backfills to its original description.
/// A generalization that changes a left/right/up/down direction is rejected rather than suggested.
/// </summary>
public static class TemplateProposalEngine
{
    private static readonly (string A, string B)[] Directions = [("左", "右"), ("上", "下"), ("升", "降"), ("伸", "縮")];

    public static ExplanationTemplateProposal? Propose(IReadOnlyList<ExplanationCandidate> candidates)
    {
        var labels = candidates.Where(c => c.Classification is ExplanationClassification.LabelDescription
            or ExplanationClassification.SameLabelVariants && c.Description.Length > 0).ToList();
        if (labels.Count < 2) return null;
        foreach (var (a, b) in Directions)
        {
            var left = labels.Where(c => (c.RawLabel?.Contains(a) ?? false) && !c.Description.Contains(b)).ToList();
            var right = labels.Where(c => (c.RawLabel?.Contains(b) ?? false) && !c.Description.Contains(a)).ToList();
            foreach (var first in left)
            {
                foreach (var second in right)
                {
                    if ((first.GroupHeading ?? "") != (second.GroupHeading ?? "")) continue;
                    if (!first.Description.Contains(a) || !second.Description.Contains(b)) continue;
                    var shapeFirst = first.Description.Replace(a, "{D}");
                    var shapeSecond = second.Description.Replace(b, "{D}");
                    if (shapeFirst != shapeSecond) continue;
                    var labelShapeFirst = first.RawLabel!.Replace(a, "{D}");
                    var labelShapeSecond = second.RawLabel!.Replace(b, "{D}");
                    if (labelShapeFirst != labelShapeSecond) continue;
                    var prefix = CommonPrefix(first.Description, second.Description);
                    var suffix = CommonSuffix(first.Description, second.Description);
                    if (prefix.Length == 0 || prefix.Contains(a) || prefix.Contains(b) || suffix.Contains(a) || suffix.Contains(b)) continue;
                    var template = prefix + "{1}" + suffix;
                    if (first.GroupHeading is { Length: > 0 } heading)
                        template = template.Replace(heading, "{group}");
                    var regex = "^" + Regex.Escape(labelShapeFirst.Replace("{D}", "\u0001")).Replace("\u0001", $"(?:{a}|{b})") + "$";
                    var proposal = new ExplanationTemplateProposal(regex, template,
                        "将同组的左右/上下动作合并为句子模板，方向由标签捕获保留。",
                        [first.RawLabel!, second.RawLabel!], false);
                    if (Backfills(proposal, first, a) && Backfills(proposal, second, b))
                        return proposal with { BackfillVerified = true };
                }
            }
        }
        return null;
    }

    private static bool Backfills(ExplanationTemplateProposal proposal, ExplanationCandidate sample, string direction)
    {
        var rendered = proposal.Template.Replace("{1}", direction);
        if (sample.GroupHeading is { Length: > 0 } group)
            rendered = rendered.Replace("{group}", group);
        return ExplanationParser.DescriptionKey(rendered) == ExplanationParser.DescriptionKey(sample.Description);
    }

    private static string CommonPrefix(string a, string b)
    {
        var length = 0;
        while (length < a.Length && length < b.Length && a[length] == b[length]) length++;
        return a[..length];
    }

    private static string CommonSuffix(string a, string b)
    {
        var length = 0;
        while (length < a.Length && length < b.Length && a[^(length + 1)] == b[^(length + 1)]) length++;
        return a[^length..];
    }
}
