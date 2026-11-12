using CommunityToolkit.Mvvm.ComponentModel;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

public abstract class ViewModelBase : ObservableObject
{
}

/// <summary>
/// A page that may hold edits the user has not saved yet. The shell asks before navigating away, and each page itself
/// asks before switching to another record (or before an action that would rebuild the editor from the database).
/// </summary>
public interface IUnsavedWork
{
    bool HasUnsavedChanges { get; }

    /// <summary>
    /// False for pages whose state cannot be saved (a read-only import preview, for example). The shared prompt then only
    /// offers "discard" or "cancel", instead of pretending a save is possible.
    /// </summary>
    bool CanSave => true;

    /// <summary>Pages that save by themselves (the workbench) are saved without asking when the user leaves them.</summary>
    bool SavesAutomatically => false;

    /// <summary>
    /// Drops edits that cannot be saved. Called only after the user explicitly chose to leave, so a page whose state does
    /// not survive navigation (the review notes, the reference-import preview) stops asking on every later visit.
    /// </summary>
    void DiscardPending()
    {
    }

    /// <summary>Saves the pending edits; returns false when saving failed (the implementation already told the user).</summary>
    Task<bool> TrySavePendingAsync();
}

/// <summary>The one place that decides what "未保存的修改" means: 保存 / 不保存 / 取消.</summary>
public static class PendingEdits
{
    /// <summary>
    /// Returns true when the caller may continue (there was nothing to save, the edits were saved, or the user chose
    /// to discard them). False means the user cancelled and the caller must abort its action.
    /// </summary>
    public static async Task<bool> ResolveAsync(IDialogService dialogs, IUnsavedWork work, string question)
    {
        if (!work.HasUnsavedChanges)
            return true;
        if (work.SavesAutomatically)
            return await work.TrySavePendingAsync();
        if (!work.CanSave)
        {
            if (!await dialogs.ConfirmAsync("未保存的修改",
                    question + "\n\n这项内容只在当前页面有效，无法保存；离开后会丢失。", "丢弃并离开"))
                return false;
            work.DiscardPending();
            return true;
        }
        return await dialogs.AskSaveAsync("未保存的修改", question) switch
        {
            SaveDecision.Save => await work.TrySavePendingAsync(),
            SaveDecision.Discard => Discard(work),
            _ => false,
        };
    }

    private static bool Discard(IUnsavedWork work)
    {
        work.DiscardPending();
        return true;
    }
}
