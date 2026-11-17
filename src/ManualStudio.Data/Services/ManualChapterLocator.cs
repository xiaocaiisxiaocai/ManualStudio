using ManualStudio.Core.Model;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

/// <summary>The user must explicitly choose the target when legacy names are ambiguous or a bound chapter was removed.</summary>
public sealed class ManualChapterSelectionRequiredException(int chapterNumber)
    : InvalidOperationException($"无法唯一定位{(chapterNumber == 3 ? "人机画面" : "耗材清单")}章节。章节可能已重名、移动或删除，请选择这次上传要使用的目标章节。")
{
    public int ChapterNumber { get; } = chapterNumber;
}

internal static class ManualChapterLocator
{
    internal static string TitleKey(int manualId, int number) => $"manual.chapter.{manualId}.{number}";
    internal static string NodeKey(int manualId, int number) => TitleKey(manualId, number) + ".node";

    public static ManualNode Require(ManualStudioDbContext db, int manualId, int number, IReadOnlyList<ManualNode> roots) =>
        Resolve(db, manualId, number, roots) ?? throw new ManualChapterSelectionRequiredException(number);

    private static ManualNode? Resolve(ManualStudioDbContext db, int manualId, int number, IReadOnlyList<ManualNode> roots)
    {
        var identity = db.Settings.Find(NodeKey(manualId, number));
        if (identity is not null)
        {
            // Zero is an explicitly unresolved/deleted target. Never silently bind it to another same-name chapter.
            return int.TryParse(identity.Value, out var id) && id > 0
                ? roots.FirstOrDefault(n => n.Id == id && n.Kind == NodeKind.Chapter) : null;
        }
        var title = db.Settings.Find(TitleKey(manualId, number))?.Value;
        var aliases = number == 3 ? new[] { "人机", "人機" } : new[] { "耗材", "清单", "清單" };
        var candidates = roots.Where(n => n.Kind == NodeKind.Chapter && (title is not null
            ? n.Title == title : aliases.Any(a => n.Title?.Contains(a, StringComparison.Ordinal) == true))).Take(2).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>Resolve against persisted identities before a node rewrite, then retain the current object through renames and moves.</summary>
    public static Dictionary<int, ManualNode?> CaptureTargets(ManualStudioDbContext db, Manual manual)
    {
        var result = new Dictionary<int, ManualNode?>();
        var previousRoots = db.ManualNodes.AsNoTracking()
            .Where(n => n.ManualId == manual.Id && n.ParentId == null).ToList();
        foreach (var number in new[] { 3, 6 })
        {
            if (db.Settings.Find(NodeKey(manual.Id, number)) is null && db.Settings.Find(TitleKey(manual.Id, number)) is null)
                continue;
            var previous = Resolve(db, manual.Id, number, previousRoots);
            result[number] = previous is null ? null
                : manual.Nodes.FirstOrDefault(n => n.Id == previous.Id && n.Parent is null && n.Kind == NodeKind.Chapter);
        }
        return result;
    }

    public static void Bind(ManualStudioDbContext db, int manualId, int number, ManualNode? node)
    {
        if (number is not (3 or 6)) throw new ArgumentOutOfRangeException(nameof(number));
        Set(db, NodeKey(manualId, number), (node?.Id ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (node is not null) Set(db, TitleKey(manualId, number), node.Title ?? "");
    }

    private static void Set(ManualStudioDbContext db, string key, string value)
    {
        if (db.Settings.Find(key) is { } setting) setting.Value = value;
        else db.Settings.Add(new AppSetting { Key = key, Value = value });
    }
}
