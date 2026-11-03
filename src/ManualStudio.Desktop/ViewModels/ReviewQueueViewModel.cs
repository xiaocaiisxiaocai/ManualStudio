using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>
/// Central queue for elements flagged as 待确认 (low-confidence OCR, AI drafts). Read-only by design: the fix happens in
/// the screen editor where the picture and the context are visible.
/// </summary>
public sealed partial class ReviewQueueViewModel(AppServices services) : ViewModelBase, IActivatable
{
    public ObservableCollection<HmiService.ReviewQueueItem> Items { get; } = [];

    [ObservableProperty]
    public partial string Summary { get; set; } = "";

    public void Activate()
    {
        var items = services.Hmi.ReviewQueue();
        Items.Clear();
        foreach (var item in items)
            Items.Add(item);
        Summary = items.Count == 0
            ? "没有待确认的元件。低置信 OCR 文字与 AI 草稿说明会出现在这里。"
            : $"{items.Count} 个元件待确认；请在「模块库」或工作台的画面编辑器中核对后保存。";
    }
}
