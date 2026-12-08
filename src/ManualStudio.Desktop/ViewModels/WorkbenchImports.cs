using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Assembly;
using ManualStudio.Capture;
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

    [RelayCommand]
    private async Task UploadParts()
    {
        if (IsImportBusy || !await EnsureEditorSavedAsync("上传清单前保存当前修改？")) return;
        var path = await _services.Dialogs.PickFileAsync("上传 Excel 清单", "Excel", ["*.xlsx", "*.xlsm"]);
        if (path is null) return;
        using var cts = new CancellationTokenSource();
        _importCts = cts;
        IsImportBusy = true;
        try
        {
            if (!await EnsureUploadChapterAsync(6)) return;
            cts.Token.ThrowIfCancellationRequested();
            Status = $"正在读取 {Path.GetFileName(path)}…";
            var (tables, skipped) = await Task.Run(() =>
            {
                cts.Token.ThrowIfCancellationRequested();
                return BomImporter.ReadWorkbookWithSummary(path);
            }, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            var warnings = tables.SelectMany(t => t.Warnings).ToList();
            warnings.AddRange(skipped.Select(sheet => $"工作表「{sheet}」未识别到清单表头，请核对是否需要补入。"));
            if (warnings.Count > 0 && !await _services.Dialogs.ConfirmAsync("清单需要核对", string.Join("\n", warnings.Take(15)), "保留并导入")) return;
            cts.Token.ThrowIfCancellationRequested();
            _services.ChapterImports.ImportWorkbook(_manual.Id, tables, _services.Author, expectedUpdatedAt: _manual.UpdatedAt);
            ReloadAfterImport($"Excel 清单已排入第6章，共{tables.Sum(t => t.Rows.Count)}行，来源 {Path.GetFileName(path)}。");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Status = "已取消上传清单。";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            UiLog.Failure(ex);
            Status = "清单未导入：" + ex.Message;
            await _services.Dialogs.ShowMessageAsync("清单未导入", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_importCts, cts)) _importCts = null;
            IsImportBusy = false;
        }
    }

    [RelayCommand]
    private async Task UploadScreens()
    {
        if (IsImportBusy || !await EnsureEditorSavedAsync("上传画面前保存当前修改？")) return;
        var picked = await _services.Dialogs.PickFilesAsync("上传人机画面", "图片", ["*.png", "*.jpg", "*.jpeg", "*.bmp"]);
        if (picked.Count == 0) return;
        var paths = picked.OrderBy(Path.GetFileName, new NaturalFileNameComparer()).ToList();
        using var cts = new CancellationTokenSource();
        _importCts = cts;
        IsImportBusy = true;
        try
        {
            if (!await EnsureUploadChapterAsync(3)) return;
            var uploads = new List<ScreenUpload>();
            var titles = DeduplicateScreenTitles(paths);
            for (var i = 0; i < paths.Count; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                var path = paths[i];
                Status = $"正在识别 {Path.GetFileName(path)}（{i + 1}/{paths.Count}）";
                // One plain read of the whole picture. Measured on the 605C screens (2026-11-14): 3.5 s a picture and
                // 74% of the labels found, against 27 s and 67% for the enhanced read's per-button pieces.
                var texts = await _services.Ocr.RecognizeAsync(path, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                var (image, signature, asset) = await Task.Run(() =>
                {
                    var bytes = File.ReadAllBytes(path);
                    return (bytes, ImageSignature.Of(bytes), _services.Assets.Import(path));
                }, cts.Token);
                var title = titles[i];
                uploads.Add(new ScreenUpload(title, asset, new CapturedScreen
                {
                    Number = i + 1, Image = image, Signature = signature, Texts = texts, Title = title, Origin = path,
                }));
            }

            cts.Token.ThrowIfCancellationRequested();
            var result = _services.Hmi.ReplaceScreens(_manual, uploads, _services.Author);
            // Most likely the old machine's screens; offered only when something was replaced.
            var stale = result.Stale;
            var removed = 0;
            if (stale.Count > 0 && await _services.Dialogs.ConfirmAsync("旧画面",
                    $"以下 {stale.Count} 张画面没有对应的新截图，可能是参照的旧机型画面：\n"
                    + string.Join("\n", stale.Take(12).Select(s => "· " + s.Title))
                    + (stale.Count > 12 ? "\n……" : "") + "\n\n要从本册移除吗？", "移除"))
            {
                foreach (var screen in stale)
                    ManualTree.Remove(_manual, screen.Node);
                _services.Manuals.SaveStructure(_manual);
                removed = stale.Count;
            }
            if (result.Added.Count > 0)
                _services.ChapterImports.AddScreens(_manual.Id,
                    result.Added.Select(a => (a.Upload.Asset, a.Upload.Title, a.Elements)).ToList(), _services.Author,
                    expectedUpdatedAt: _manual.UpdatedAt, replaceSameTitle: false);
            var parts = new List<string>();
            if (result.Replaced.Count > 0) parts.Add($"替换{result.Replaced.Count}张旧画面（同名按钮沿用原说明）");
            if (result.Added.Count > 0) parts.Add($"已加入{result.Added.Count}张新画面");
            if (removed > 0) parts.Add($"移除{removed}张旧画面");
            if (result.RetainedElements > 0)
                parts.Add($"保留{result.RetainedElements}个未识别到的旧按钮及说明，已标待确认；请对照截图核对，确已消失的按钮可在正文编辑中删除");
            ReloadAfterImport(string.Join("，", parts) + "。请在待检查中补齐没有说明的按钮。");
            var missing = _services.Hmi.Screens(_manual).Sum(s => s.Block.Elements.Count(e => string.IsNullOrWhiteSpace(e.Description)));
            if (missing > 0 && _services.Ai.Problem is null && await _services.Dialogs.ConfirmAsync("AI 补齐说明",
                    $"还有 {missing} 个按钮没有说明。要让 AI 依画面和机型资料起草吗？\n起草的说明带【待確認】，核对后才能生成正式 Word。", "起草"))
            {
                IsImportBusy = false;
                await DraftDescriptionsWithAi();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Status = "已取消上传画面。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            // Screens replaced before the failure are already saved; show the manual as it is now.
            ReloadAfterImport("画面未全部加入：" + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_importCts, cts)) _importCts = null;
            IsImportBusy = false;
        }
    }

    /// <summary>The file name without the ordering number in front: 「03 手動畫面二.png」 → 「手動畫面二」.</summary>
    public static string ScreenTitle(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).Trim();
        var trimmed = Regex.Replace(name, @"^\d+\s*[-_.、)）]?\s*", "");
        return trimmed.Length > 0 ? trimmed : name;
    }

    /// <summary>Disambiguates stripped screen titles within one upload batch so two files never collide on the same name.</summary>
    internal static IReadOnlyList<string> DeduplicateScreenTitles(IEnumerable<string> paths)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var path in paths)
        {
            var baseTitle = ScreenTitle(path);
            var title = baseTitle;
            for (var suffix = 2; !used.Add(title); suffix++)
                title = $"{baseTitle} ({suffix})";
            result.Add(title);
        }
        return result;
    }

    /// <summary>Legacy ambiguous/deleted targets are rebound only after a person picks an existing chapter.</summary>
    internal async Task<bool> EnsureUploadChapterAsync(int number)
    {
        try
        {
            _services.ChapterImports.ResolveTarget(_manual.Id, number);
            return true;
        }
        catch (ManualChapterSelectionRequiredException)
        {
            var chapters = _manual.Roots.Where(node => node.Kind == NodeKind.Chapter).ToList();
            if (chapters.Count == 0)
            {
                Status = "手册中没有章节，请先新增一章，再上传资料。";
                return false;
            }
            var kind = number == 3 ? "人机画面" : "耗材清单";
            var choices = chapters.Select((node, index) => new Choice($"{index + 1}　{node.Title}", node.Id)).ToList();
            var picked = await _services.Dialogs.AskAsync($"选择{kind}章节", null, "",
                "原目标章节已删除或名称重复，请选择本次上传的章节：", choices);
            if (picked?.Choice is not int nodeId) { Status = "已取消上传，章节和内容未更改。"; return false; }
            _services.ChapterImports.BindChapter(_manual, number, nodeId);
            return true;
        }
    }
}
