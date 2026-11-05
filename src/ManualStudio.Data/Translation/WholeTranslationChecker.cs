using ManualStudio.Core.Model;

namespace ManualStudio.Data.Translation;

/// <summary>One sentence in one language as seen by the whole-manual check.</summary>
public sealed record WholeTranslationCell(string Source, string Language, string Text, bool Reviewed,
    string TermWarning, string AiNote);

/// <summary>One report for the whole manual: no per-sentence decisions, just what must be fixed before one confirmation.</summary>
public sealed record WholeTranslationReport(
    int SegmentCount,
    int LanguageCount,
    int BlockingCount,
    int DraftCount,
    bool ReadyToConfirm,
    IReadOnlyList<string> Lines)
{
    public string Headline => ReadyToConfirm
        ? $"整册同步检查通过：{SegmentCount} 句 × {LanguageCount} 种语言，无缺译／术语／变量问题"
            + (DraftCount == 0 ? "，且全部已审核。" : $"；{DraftCount} 句仍是草稿，可一键整册确认。")
        : $"整册同步检查发现 {BlockingCount} 项阻断问题，暂不能整册确认。";
}

/// <summary>
/// One-shot synchronisation check of every segment in every target language. Missing translations, term mismatches and
/// lost/invented placeholders block the whole-manual confirmation; unreviewed drafts and AI notes are reported but are
/// exactly what the single confirmation resolves.
/// </summary>
public static class WholeTranslationChecker
{
    private const int DetailLimit = 3;

    public static WholeTranslationReport Check(IReadOnlyList<WholeTranslationCell> cells,
        IReadOnlyList<string> languages)
    {
        var segmentCount = cells.Select(c => c.Source).Distinct(StringComparer.Ordinal).Count();
        var lines = new List<string>();
        var blocking = 0;
        var drafts = 0;
        foreach (var language in languages)
        {
            var ofLanguage = cells.Where(c => c.Language == language).ToList();
            var missing = ofLanguage.Where(c => c.Text.Trim().Length == 0).ToList();
            var draft = ofLanguage.Where(c => c.Text.Trim().Length > 0 && !c.Reviewed).ToList();
            var terms = ofLanguage.Where(c => c.TermWarning.Length > 0).ToList();
            var tokens = ofLanguage.Where(c => c.Text.Trim().Length > 0
                && PlaceholderGuard.Verify(c.Source, c.Text).Count > 0).ToList();
            var aiNotes = ofLanguage.Where(c => c.AiNote.Length > 0).ToList();
            var languageBlocking = missing.Count + terms.Count + tokens.Count;
            blocking += languageBlocking;
            drafts += draft.Count;
            lines.Add($"{(languageBlocking == 0 ? "✓" : "✗")} {ManualLanguages.NameOf(language)}：共 {ofLanguage.Count} 句"
                      + $" · 缺译 {missing.Count} · 未审核草稿 {draft.Count} · 术语不一致 {terms.Count}"
                      + $" · 变量异常 {tokens.Count} · AI 质疑 {aiNotes.Count}");
            foreach (var cell in missing.Take(DetailLimit))
                lines.Add($"    · 缺译：{Preview(cell.Source)}");
            foreach (var cell in terms.Take(DetailLimit))
                lines.Add($"    · 术语：{Preview(cell.Source)} — {cell.TermWarning}");
            foreach (var cell in tokens.Take(DetailLimit))
                lines.Add($"    · 变量：{Preview(cell.Source)} — {string.Join("、", PlaceholderGuard.Verify(cell.Source, cell.Text))}");
            if (aiNotes.Count > 0)
                lines.Add($"    · {aiNotes.Count} 句有 AI 质疑（可展开逐句明细查看）");
        }
        var ready = segmentCount > 0 && blocking == 0;
        lines.Add(ready
            ? "结论：整册译文齐全且与原文同步；点「整册确认」一次标记全部译文为已审核。"
            : $"结论：{blocking} 项阻断问题需先处理——缺译点「整册翻译」；术语／变量问题「展开逐句明细」按对应筛选修正，再重新检查。");
        return new WholeTranslationReport(segmentCount, languages.Count, blocking, drafts, ready, lines);
    }

    private static string Preview(string text)
    {
        var flat = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return flat.Length <= 42 ? flat : flat[..42] + "…";
    }
}
