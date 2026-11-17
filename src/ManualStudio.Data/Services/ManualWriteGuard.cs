using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

/// <summary>Reserves a manual write inside the caller's transaction. Publish the returned token only after commit.</summary>
internal static class ManualWriteGuard
{
    public static DateTime Advance(ManualStudioDbContext db, int manualId, DateTime expectedUpdatedAt)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("手册保存必须在事务中执行。");
        var now = DateTime.Now;
        var next = now > expectedUpdatedAt ? now : expectedUpdatedAt.AddTicks(1);
        var changed = db.Manuals.Where(m => m.Id == manualId && m.UpdatedAt == expectedUpdatedAt)
            .ExecuteUpdate(update => update.SetProperty(m => m.UpdatedAt, next));
        if (changed != 1)
            throw new InvalidOperationException("这本手册已被其他窗口修改或删除，本次修改尚未保存。请先保留当前输入，再重新打开手册。");
        return next;
    }

    /// <summary>Invalidates open manual copies when their shared content changes, inside the same transaction.</summary>
    public static void InvalidateReferences(ManualStudioDbContext db, int moduleId, int? excludeManualId = null)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("共用内容保存必须在事务中执行。");
        var affected = db.Manuals.AsNoTracking().Where(m => m.Id != excludeManualId
            && db.ManualNodes.Any(n => n.ManualId == m.Id && n.ModuleId == moduleId))
            .Select(m => new { m.Id, m.UpdatedAt }).ToList();
        foreach (var manual in affected)
            Advance(db, manual.Id, manual.UpdatedAt);
    }
}
