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
        return await dialogs.AskSaveAsync("未保存的修改", question) switch
        {
            SaveDecision.Save => await work.TrySavePendingAsync(),
            SaveDecision.Discard => true,
            _ => false,
        };
    }
}
