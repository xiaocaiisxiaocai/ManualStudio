using System.Text;
using ManualStudio.Core.Model;
using ManualStudio.Language;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

/// <summary>
/// Manuals created before 2026-11-09 got Simplified chapter titles, a Simplified default title suffix and a Simplified
/// parts-list heading, all of which end up in the zh-TW Word. On start, chapter titles, manual titles and that heading
/// that still contain Simplified characters are converted with the same OpenCC conversion the rest of the program uses
/// (<see cref="ChineseConverter.ToTaiwan"/>). <c>{變數}</c> placeholders and 「…」 HMI text are left exactly as written.
/// Snapshots are history and are never touched. Converted text has no Simplified characters left, so a second start
/// changes nothing.
/// </summary>
public static class LegacyTitleUpgrade
{
    private const string PartsKeySuffix = ".import.parts";

    /// <returns>How many rows were rewritten.</returns>
    public static int Run(ManualStudioDbContext db, ILogger log)
    {
        using var transaction = db.Database.CurrentTransaction is null ? db.Database.BeginTransaction() : null;
        var chapters = db.ManualNodes
            .Where(n => n.ParentId == null && n.Kind == NodeKind.Chapter && n.Title != null)
            .ToList()
            .Where(n => NeedsConversion(n.Title!))
            .ToList();
        foreach (var chapter in chapters)
            chapter.Title = Convert(chapter.Title!);

        // The parts/HMI chapter is located by these remembered titles, so they must follow the rename.
        var remembered = db.Settings
            .Where(s => s.Key.StartsWith("manual.chapter."))
            .ToList()
            .Where(s => NeedsConversion(s.Value))
            .ToList();
        foreach (var setting in remembered)
            setting.Value = Convert(setting.Value);

        var manuals = db.Manuals.ToList().Where(m => NeedsConversion(m.Title)).ToList();
        foreach (var manual in manuals)
            manual.Title = Convert(manual.Title);

        // A heading is content, so it goes through the versioned path like any other edit.
        var parts = db.Modules
            .Where(m => m.Key.StartsWith("manual.") && m.Key.EndsWith(PartsKeySuffix))
            .ToList()
            .Where(m => NeedsConversion(m.Title))
            .ToList();
        foreach (var module in parts)
            if (DataHelpers.ApplyContent(db, module, Convert(module.Title), module.CloneBlocks(), module.Condition, "系统", "标题改为繁体"))
                ManualWriteGuard.InvalidateReferences(db, module.Id);

        var changed = chapters.Count + remembered.Count + manuals.Count + parts.Count;
        if (changed == 0)
            return 0;
        foreach (var id in chapters.Select(chapter => chapter.ManualId).Concat(manuals.Select(manual => manual.Id)).Distinct())
        {
            var token = db.Manuals.AsNoTracking().Where(manual => manual.Id == id).Select(manual => manual.UpdatedAt).Single();
            var next = ManualWriteGuard.Advance(db, id, token);
            if (db.Manuals.Local.FirstOrDefault(manual => manual.Id == id) is { } tracked) tracked.UpdatedAt = next;
        }
        db.SaveChanges();
        transaction?.Commit();
        log.LogInformation("已把手册中的简体标题转为繁体：章节 {Chapters}，手册名称 {Manuals}，清单标题 {Parts}",
            chapters.Count, manuals.Count, parts.Count);
        return changed;
    }

    private static bool NeedsConversion(string text) =>
        ChineseConverter.Shared.SimplifiedCharacters(MaskPlaceholders(text)).Count > 0;

    /// <summary>Converts the text outside <c>{…}</c>: a placeholder is a variable key and must keep its exact spelling.</summary>
    public static string Convert(string text)
    {
        var builder = new StringBuilder(text.Length);
        var start = 0;
        while (start < text.Length)
        {
            var open = text.IndexOf('{', start);
            var close = open < 0 ? -1 : text.IndexOf('}', open + 1);
            if (open < 0 || close < 0)
            {
                builder.Append(ChineseConverter.Shared.ToTaiwan(text[start..]));
                break;
            }
            builder.Append(ChineseConverter.Shared.ToTaiwan(text[start..open]));
            builder.Append(text, open, close - open + 1);
            start = close + 1;
        }
        return builder.ToString();
    }

    private static string MaskPlaceholders(string text)
    {
        var builder = new StringBuilder(text);
        for (var open = text.IndexOf('{'); open >= 0; open = text.IndexOf('{', open + 1))
        {
            var close = text.IndexOf('}', open + 1);
            if (close < 0)
                break;
            for (var i = open; i <= close; i++)
                builder[i] = ' ';
        }
        return builder.ToString();
    }
}
