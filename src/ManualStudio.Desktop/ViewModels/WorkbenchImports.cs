using CommunityToolkit.Mvvm.Input;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;
using ManualStudio.Import;
using ManualStudio.Ocr;

namespace ManualStudio.Desktop.ViewModels;

public sealed partial class WorkbenchViewModel
{
    private void ReloadAfterImport(string message)
    {
        _manual = _services.Manuals.Load(_manual.Id)!;
        _aiFindings = [];
        Rebuild();
        Status = message;
    }

    [RelayCommand] private Task UploadMechanical() => UploadParts(ManualPartsKind.Mechanical);
    [RelayCommand] private Task UploadElectrical() => UploadParts(ManualPartsKind.Electrical);

    private async Task UploadParts(ManualPartsKind kind)
    {
        if (IsImportBusy || !await EnsureEditorSavedAsync("上传清单前保存当前修改？")) return;
        var label = kind == ManualPartsKind.Mechanical ? "机构件清单" : "电料清单";
        var path = await _services.Dialogs.PickFileAsync("上传" + label, "Excel", ["*.xlsx", "*.xlsm"]);
        if (path is null) return;
        IsImportBusy = true;
        try
        {
            var sheets = BomImporter.Sheets(path);
            string? sheet = sheets.FirstOrDefault();
            if (sheets.Count > 1)
            {
                var chosen = await _services.Dialogs.AskAsync("选择工作表", null, "", label,
                    sheets.Select(s => new Choice(s, s)).ToList());
                if (chosen is null) return;
                sheet = chosen.Choice as string;
            }
            var table = BomImporter.Read(path, sheet);
            if (table.Warnings.Count > 0 && !await _services.Dialogs.ConfirmAsync("清单需要核对", string.Join("\n", table.Warnings.Take(15)), "保留并导入")) return;
            _services.ChapterImports.ImportParts(_manual.Id, kind, table, _services.Author);
            ReloadAfterImport($"{label}已排入第6章，共{table.Rows.Count}行，来源 {Path.GetFileName(path)} / {table.Sheet}。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            Status = "清单未导入：" + ex.Message;
        }
        finally { IsImportBusy = false; }
    }

    [RelayCommand]
    private async Task UploadScreens()
    {
        if (IsImportBusy || !await EnsureEditorSavedAsync("上传画面前保存当前修改？")) return;
        var paths = await _services.Dialogs.PickFilesAsync("上传人机画面", "图片", ["*.png", "*.jpg", "*.jpeg", "*.bmp"]);
        if (paths.Count == 0) return;
        IsImportBusy = true;
        try
        {
            var screens = new List<(string Asset, string Title, IReadOnlyList<ScreenElement> Elements)>();
            var matcher = _services.Labels.Matcher();
            foreach (var path in paths)
            {
                Status = "正在识别 " + Path.GetFileName(path);
                IReadOnlyList<OcrText> texts;
                if (_services.Ocr is PaddleOcrEngine enhanced)
                {
                    var recognition = await enhanced.RecognizeEnhancedAsync(path);
                    texts = recognition.Segments.Count > 0
                        ? recognition.Segments.SelectMany(s => s.Readings ?? []).ToList() : recognition.Texts;
                }
                else texts = await _services.Ocr.RecognizeAsync(path);
                var merged = ScreenOcrMerger.Merge([], texts, matcher, _lineage, []);
                var elements = merged.Candidates.Where(c => !c.Ignored).Select(c =>
                {
                    var element = ScreenOcrMerger.ToElement(c);
                    element.OcrScore = c.Text.Score;
                    element.NeedsReview = c.Text.Score < ElementArt.WarnConfidence;
                    return element;
                }).ToList();
                screens.Add((_services.Assets.Import(path), Path.GetFileNameWithoutExtension(path), elements));
            }
            _services.ChapterImports.AddScreens(_manual.Id, screens, _services.Author);
            ReloadAfterImport($"已加入{screens.Count}张画面。请选择第3章中的画面核对元件和未匹配说明。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Status = "画面未加入：" + ex.Message; }
        finally { IsImportBusy = false; }
    }

    [RelayCommand]
    private async Task SaveChapterDefaults()
    {
        if (!await EnsureEditorSavedAsync("保存机型默认前保存当前修改？")) return;
        var roots = _manual.Roots.OrderBy(n => n.SortOrder).ToList();
        if (roots.Count != 6) { Status = "请在六章手册中设置默认内容。"; return; }
        var actions = _manual.Nodes.Where(n => n.ParentId == roots[1].Id && n.ModuleId != null).Select(n => n.ModuleId!.Value).ToList();
        var faults = _manual.Nodes.Where(n => n.ParentId == roots[3].Id && n.ModuleId != null).Select(n => n.ModuleId!.Value).ToList();
        if (!await _services.Dialogs.ConfirmAsync("保存机型默认内容", "今后新建此机型手册，将使用本册第2、4章选用的模块。", "保存默认")) return;
        try { _services.SixChapterManuals.SetBindings(_manual.MachineId, actions, faults); Status = "该机型第2、4章默认内容已保存。"; }
        catch (InvalidOperationException ex) { Status = ex.Message; }
    }
}
