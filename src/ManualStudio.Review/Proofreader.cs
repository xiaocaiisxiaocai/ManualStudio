using System.Text.RegularExpressions;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using ManualStudio.Language;

namespace ManualStudio.Review;

public sealed class ProofreadOptions
{
    /// <summary>Codes of every machine in the database, to catch leftovers of other models.</summary>
    public IReadOnlyCollection<string> KnownMachineCodes { get; init; } = [];

    public IReadOnlyCollection<string> OcrIgnore { get; init; } = [];
}

/// <summary>
/// Rule-based checks for the copy-and-edit mistakes found in real manuals. Every finding is a warning or a hint
/// for a person to confirm; nothing is changed automatically.
/// </summary>
public static partial class Proofreader
{
    /// <summary>Label word → description word that contradicts it unless the label word also appears.</summary>
    private static readonly (string LabelToken, string Contradiction)[] Opposites = BuildOpposites(
        ("置載", "空載"), ("取", "放"), ("伸", "縮"), ("上升", "下降"), ("張", "夾"), ("主速", "換速"), ("前進", "後退"));

    private static (string, string)[] BuildOpposites(params (string A, string B)[] pairs) =>
        pairs.SelectMany(p => new[] { (p.A, p.B), (p.B, p.A) })
            .Concat([("JOG+", "後退"), ("JOG-", "前進")])
            .ToArray();

    [GeneratedRegex(@"(?:分為|分成|共有|包括|包含|以下)\s*(\d+|[零一二兩三四五六七八九十]+)\s*(?:大|個)?\s*(?:區域|區|項|部分|步驟|按鍵|鍵|種)")]
    private static partial Regex CountClaim();

    public static IReadOnlyList<Issue> Check(RenderedManual manual, MachineLineage lineage, ProofreadOptions options)
    {
        var issues = new List<Issue>();
        var modelPattern = ModelPattern(lineage.Machine.Code);
        var ownCodes = lineage.Chain.Select(m => CodeKey(m.Code)).ToHashSet();
        // Normalize each code once: the check below runs for every text of every section.
        var otherCodes = options.KnownMachineCodes
            .Where(c => !ownCodes.Contains(CodeKey(c)))
            .Select(c => (Code: c, Key: CodeKey(c)))
            .Where(c => c.Key.Length >= 4)
            .ToList();

        foreach (var section in manual.AllSections())
        {
            void Add(IssueSeverity severity, string code, string message) =>
                issues.Add(new Issue(severity, code, message, section.NodeId, section.ModuleId));

            if (section.ModuleType == ModuleType.Bom)
                continue;
            var texts = section.Blocks.SelectMany(b => b.Texts()).Prepend(section.Title).ToList();

            // Text already marked 【待確認】 is reported as pending; mentioning the old model there is intentional.
            var leftovers = texts.Where(t => !InlineText.HasPendingMarker(t))
                .SelectMany(t => FindOtherModels(t, modelPattern, ownCodes, otherCodes)).Distinct().ToList();
            if (leftovers.Count > 0)
                Add(IssueSeverity.Warning, "review.model-residue",
                    $"「{section.Title}」提到其他機型「{string.Join("、", leftovers)}」，請確認是否為改機型時遺留的內容。");

            // Screen labels are copied from the HMI exactly as shown, so only the prose around them must be Traditional.
            var prose = section.Blocks.SelectMany(b => b is ScreenBlock screen
                    ? (screen.Caption is null ? [] : new[] { screen.Caption })
                        .Concat(screen.Elements.SelectMany(e => new[] { e.Group ?? "", e.Description }))
                    : b.Texts())
                .Prepend(section.Title);
            var simplified = prose.SelectMany(t => ChineseConverter.Shared.SimplifiedCharacters(t)).Distinct().Take(8).ToList();
            if (simplified.Count > 0)
                Add(IssueSeverity.Warning, "review.simplified",
                    $"「{section.Title}」含有簡體字：{string.Join("、", simplified)}，請改為繁體。");

            foreach (var message in CountMismatches(section.Blocks))
                Add(IssueSeverity.Warning, "review.count-mismatch", $"「{section.Title}」{message}");

            foreach (var screen in section.Blocks.OfType<ScreenBlock>())
                CheckScreen(screen, options, (severity, code, message) => Add(severity, code, $"「{section.Title}」{message}"));
        }
        return issues;
    }

    // ---------- model codes ----------

    private static string CodeKey(string code) => Regex.Replace(code, @"[\s\-_]", "").ToUpperInvariant();

    /// <summary>Codes of the same family as the machine code: same letter prefix, e.g. CSZR-1102L for CSZR-103C.</summary>
    private static Regex? ModelPattern(string machineCode)
    {
        var prefix = new string(machineCode.TakeWhile(char.IsLetter).ToArray());
        return prefix.Length < 2 ? null : new Regex($@"(?<![A-Za-z0-9\-]){Regex.Escape(prefix)}[\-\s]?\d+[A-Za-z0-9]*", RegexOptions.IgnoreCase);
    }

    private static IEnumerable<string> FindOtherModels(string text, Regex? family, HashSet<string> ownCodes,
        IReadOnlyList<(string Code, string Key)> otherCodes)
    {
        if (family is not null)
            foreach (Match match in family.Matches(text))
                if (!ownCodes.Contains(CodeKey(match.Value)))
                    yield return match.Value;
        var key = CodeKey(text);
        foreach (var other in otherCodes)
            if (key.Contains(other.Key, StringComparison.Ordinal))
                yield return other.Code;
    }

    // ---------- counts ----------

    private static IEnumerable<string> CountMismatches(IReadOnlyList<Block> blocks)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is not ParagraphBlock paragraph || CountClaim().Match(paragraph.Text) is not { Success: true } claim)
                continue;
            var expected = ParseCount(claim.Groups[1].Value);
            var listed = blocks.Skip(i + 1).Select(b => b switch
            {
                ListBlock list => list.Items.Count,
                ScreenBlock screen => screen.Elements.Count,
                TableBlock table => table.Rows.Count,
                _ => -1,
            }).FirstOrDefault(n => n >= 0, -1);
            if (expected > 0 && listed >= 0 && listed != expected)
                yield return $"寫「{claim.Value}」，但下方實際列了 {listed} 項。";
        }
    }

    private static int ParseCount(string text)
    {
        if (int.TryParse(text, out var number))
            return number;
        const string digits = "零一二三四五六七八九";
        int Digit(char value) => value == '兩' ? 2 : digits.IndexOf(value);
        var ten = text.IndexOf('十');
        if (ten < 0)
            return text.Length == 1 ? Digit(text[0]) : -1;
        if (text.LastIndexOf('十') != ten || ten > 1 || text.Length - ten - 1 > 1)
            return -1;
        var tens = ten == 0 ? 1 : Digit(text[0]);
        var ones = ten == text.Length - 1 ? 0 : Digit(text[ten + 1]);
        return tens >= 0 && ones >= 0 ? tens * 10 + ones : -1;
    }

    // ---------- screens ----------

    private static void CheckScreen(ScreenBlock screen, ProofreadOptions options, Action<IssueSeverity, string, string> add)
    {
        var elements = screen.Elements.Where(e => e.Label.Trim().Length > 0).ToList();

        foreach (var group in elements.Where(e => e.Description.Trim().Length >= 8).GroupBy(e => TextMatching.Normalize(e.Description)))
        {
            var sameText = group.Select(e => e.Label).Distinct().ToList();
            if (sameText.Count > 1)
                add(IssueSeverity.Warning, "review.duplicate-description",
                    $"中「{string.Join("」「", sameText)}」的說明完全相同，請確認是否複製錯誤。");
        }

        foreach (var element in elements)
        {
            var label = TextMatching.Normalize(element.Label);
            var description = TextMatching.Normalize(element.Description);
            if (description.Length == 0)
                continue;

            foreach (var (token, contradiction) in Opposites)
            {
                var t = TextMatching.Normalize(token);
                var c = TextMatching.Normalize(contradiction);
                if (label.Contains(t) && !label.Contains(c) && description.Contains(c) && !description.Contains(t))
                {
                    add(IssueSeverity.Warning, "review.opposite",
                        $"中「{element.Label}」的說明寫的是「{contradiction}」，請確認是否複製錯誤。");
                    break;
                }
            }

            var other = elements.FirstOrDefault(o =>
            {
                var otherLabel = TextMatching.Normalize(o.Label);
                return o != element && otherLabel.Length >= 3 && otherLabel.Count(TextMatching.IsCjk) >= 2
                    && description.Contains(otherLabel) && !label.Contains(otherLabel) && !description.Contains(label);
            });
            if (other is not null)
                add(IssueSeverity.Warning, "review.other-label",
                    $"中「{element.Label}」的說明提到了另一個按鍵「{other.Label}」，請確認是否複製錯誤。");
        }

        if (screen.OcrTexts is not { Count: > 0 } ocr)
            return;
        var recognized = ocr.Where(t => !ScreenText.IsNoise(t) && !ScreenText.IsIgnored(t.Text, options.OcrIgnore)).ToList();
        var unexplained = recognized
            .Where(t => !elements.Any(e => ScreenText.SameLabel(t.Text, e.Label)))
            .Select(t => t.Text.Trim())
            .Distinct()
            .ToList();
        if (unexplained.Count > 0)
            add(IssueSeverity.Info, "review.ocr-unexplained",
                $"截圖上的「{string.Join("」「", unexplained.Take(6))}」{(unexplained.Count > 6 ? $"等 {unexplained.Count} 處" : "")}沒有對應的說明。");

        var missing = elements
            .Where(e => e.Box is null && !e.Label.Contains('（') && !e.Label.Contains('…'))
            .Where(e => !ocr.Any(t => ScreenText.SameLabel(t.Text, e.Label)))
            .Select(e => e.Label)
            .Distinct()
            .ToList();
        if (missing.Count > 0)
            add(IssueSeverity.Info, "review.ocr-missing",
                $"中「{string.Join("」「", missing.Take(6))}」在截圖上找不到，請確認截圖或說明是否需要更新。");
    }
}
