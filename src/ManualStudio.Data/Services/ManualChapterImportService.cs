using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Assembly;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

public enum ManualPartsKind { Mechanical, Electrical }

public sealed class ManualChapterImportService(DataContextFactory factory)
{
    /// <summary>Read-only preflight, before parsing files or storing pictures.</summary>
    public int ResolveTarget(int manualId, int chapterNumber)
    {
        if (chapterNumber is not (3 or 6)) throw new ArgumentOutOfRangeException(nameof(chapterNumber));
        using var db = factory.Create();
        var roots = db.ManualNodes.AsNoTracking().Where(n => n.ManualId == manualId && n.ParentId == null).ToList();
        return ManualChapterLocator.Require(db, manualId, chapterNumber, roots).Id;
    }

    /// <summary>Repairs an ambiguous or deleted upload target after the user explicitly chooses a current root chapter.</summary>
    public void BindChapter(Manual manual, int chapterNumber, int chapterNodeId)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var next = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        var chapter = db.ManualNodes.AsNoTracking().FirstOrDefault(n => n.Id == chapterNodeId
            && n.ManualId == manual.Id && n.ParentId == null && n.Kind == NodeKind.Chapter)
            ?? throw new InvalidOperationException("所选章节已不存在或不属于这本手册，请重新选择。");
        ManualChapterLocator.Bind(db, manual.Id, chapterNumber, chapter);
        db.SaveChanges();
        transaction.Commit();
        manual.UpdatedAt = next;
    }

    public void ImportWorkbook(int manualId, IReadOnlyList<ManualStudio.Import.BomTable> tables, string? author = null)
    {
        if (tables.Count == 0) throw new InvalidOperationException("Excel没有可导入的清单表。");
        var blocks = new List<Block>();
        foreach (var table in tables)
        {
            if (tables.Count > 1) blocks.Add(new SubheadingBlock { Text = table.Sheet });
            blocks.Add(new TableBlock { Header = table.Header.ToList(), Rows = table.Rows.Select(r => r.ToList()).ToList() });
        }
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        Replace(db, manualId, 5, "耗材清單", ModuleType.Bom, blocks, "parts", author, replaceParts: true);
        var current = db.Modules.Where(m => m.Key == $"manual.{manualId}.import.parts").OrderByDescending(m => m.Id).First();
        current.Notes = string.Join("\n", tables.Select(t => $"来源 {t.SourceName} / {t.Sheet}，{t.Rows.Count}行。"));
        db.SaveChanges();
        transaction.Commit();
    }
    public void ImportParts(int manualId, ManualPartsKind kind, ManualStudio.Import.BomTable table, string? author = null)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        Replace(db, manualId, 5, kind == ManualPartsKind.Mechanical ? "機構件清單" : "電料清單", ModuleType.Bom,
            [new TableBlock { Header = table.Header.ToList(), Rows = table.Rows.Select(r => r.ToList()).ToList() }],
            kind == ManualPartsKind.Mechanical ? "mechanical" : "electrical", author);
        var key = $"manual.{manualId}.import.{(kind == ManualPartsKind.Mechanical ? "mechanical" : "electrical")}";
        var current = db.Modules.Where(m => m.Key == key).OrderByDescending(m => m.Id).First();
        current.Notes = $"来源 {table.SourceName} / {table.Sheet}，{table.Rows.Count}行。{string.Join(" ", table.Warnings)}";
        db.SaveChanges();
        transaction.Commit();
    }

    public void AddScreens(int manualId, IReadOnlyList<(string Asset, string Title, IReadOnlyList<ScreenElement> Elements)> screens, string? author = null)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        foreach (var screen in screens)
            Replace(db, manualId, 2, screen.Title, ModuleType.Screen,
                [new ScreenBlock { Asset = screen.Asset, Caption = screen.Title, Elements = screen.Elements.Select(e => e.Clone()).ToList() }],
                Guid.NewGuid().ToString("N"), author);
        transaction.Commit();
    }

    private static void Replace(ManualStudioDbContext db, int manualId, int chapterIndex, string title, ModuleType type, List<Block> blocks, string slot, string? author, bool replaceParts = false)
    {
        var manual = db.Manuals.Include(m => m.Nodes).Single(m => m.Id == manualId);
        var roots = manual.Nodes.Where(n => n.ParentId == null).OrderBy(n => n.SortOrder).ToList();
        var parent = ManualChapterLocator.Require(db, manualId, chapterIndex + 1, roots);
        var next = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        ManualChapterLocator.Bind(db, manualId, chapterIndex + 1, parent);
        manual.UpdatedAt = next;
        var key = $"manual.{manualId}.import.{slot}";
        var previousIds = db.Modules.Where(m => m.Key == key || m.Title == title && m.Type == type
            || replaceParts && m.Type == ModuleType.Bom).Select(m => m.Id).ToList();
        var previousNodes = manual.Nodes.Where(n => n.ParentId == parent.Id && n.ModuleId != null && previousIds.Contains(n.ModuleId.Value)).ToList();
        var position = previousNodes.Count == 0 ? manual.Nodes.Where(n => n.ParentId == parent.Id).Select(n => n.SortOrder).DefaultIfEmpty(-1).Max() + 1 : previousNodes.Min(n => n.SortOrder);
        foreach (var old in previousNodes) { manual.Nodes.Remove(old); db.ManualNodes.Remove(old); }
        var module = new Module { Key = key, Title = title, Type = type, Scope = ModuleScope.Machine, MachineId = manual.MachineId, Blocks = blocks };
        new EfModuleStore(db).Add(module, author, "本册上传内容");
        var node = new ManualNode { ManualId = manualId, ParentId = parent.Id, Kind = NodeKind.Module, ModuleId = module.Id, Title = title, Mode = NodeMode.Local, SortOrder = position };
        manual.Nodes.Add(node);
        db.SaveChanges();
    }
}
