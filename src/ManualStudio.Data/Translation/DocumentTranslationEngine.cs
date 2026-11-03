using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Export;
using ManualStudio.Translation;

namespace ManualStudio.Data.Translation;

public sealed record DocumentTranslationOutcome(int ImportedPairs, IReadOnlyList<string> Notes);

/// <summary>
/// Whole-document translation as a context engine (plan B). Cloud document translation reads the complete manual, so the
/// model sees the whole screen instead of isolated sentences. Only aligned sentences that exactly match a memory segment
/// are imported; delivery stays with this product's renderer, so snapshots, the licence gate and review keep working.
/// </summary>
public interface IDocumentTranslationEngine
{
    bool IsAvailable { get; }
    string? UnavailableReason { get; }

    Task<CommandResult<DocumentTranslationOutcome>> RunAsync(Manual manual, IReadOnlyList<string> languages,
        string author, CancellationToken ct = default);
}

public sealed class GoogleDocumentTranslationEngine(ManualService manuals, TranslationService translation,
    AssetStore assets) : IDocumentTranslationEngine
{
    public bool IsAvailable => translation.Engine() == TranslationEngine.Cloud
                               && translation.GoogleOptions().Problem is null;

    public string? UnavailableReason => translation.Engine() != TranslationEngine.Cloud
        ? "翻译引擎不是 Google Cloud，整份文档接口不可用，已改用句子批译。"
        : translation.GoogleOptions().Problem;

    public async Task<CommandResult<DocumentTranslationOutcome>> RunAsync(Manual manual,
        IReadOnlyList<string> languages, string author, CancellationToken ct = default)
    {
        if (!IsAvailable)
            return CommandResult<DocumentTranslationOutcome>.Rejected(AutomationErrorCodes.ProviderUnavailable,
                UnavailableReason ?? "整份文档接口不可用。");

        var temp = Path.Combine(Path.GetTempPath(), $"ms-source-{Guid.NewGuid():N}.docx");
        IDocumentTranslationProvider? provider = null;
        try
        {
            var rendered = manuals.Render(manual).Manual;
            // Not a draft export: a watermark would be sent to the engine as text and could come back translated.
            DocxExporter.Export(rendered, temp, new ExportOptions
            {
                Language = ManualLanguages.Source,
                Draft = false,
                ResolveAsset = name => assets.Exists(name) ? assets.GetPath(name) : null,
            });
            var sourceBytes = await File.ReadAllBytesAsync(temp, ct);
            var allowed = translation.Segments(manual).Select(row => row.Segment.Text)
                .ToHashSet(StringComparer.Ordinal);
            provider = new GoogleTranslationProvider(translation.GoogleOptions());
            var imported = 0;
            var notes = new List<string>();
            foreach (var language in languages)
            {
                var translated = await provider.TranslateDocumentAsync(sourceBytes, ManualLanguages.Source, language, ct);
                var pairs = WordParagraphs.Pairs(sourceBytes, translated, allowed);
                foreach (var (source, target) in pairs)
                    translation.Save(source, language, target, TranslationStatus.Draft, "document", author);
                imported += pairs.Count;
                notes.Add($"{language}：整份文档导入 {pairs.Count} 句");
            }
            return CommandResult<DocumentTranslationOutcome>.Ok(new DocumentTranslationOutcome(imported, notes));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            return CommandResult<DocumentTranslationOutcome>.Rejected(AutomationErrorCodes.ProviderUnavailable,
                "整份文档翻译失败：" + ex.Message);
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
