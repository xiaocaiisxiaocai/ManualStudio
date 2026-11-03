using System.Net.Http;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Translation;

namespace ManualStudio.Data.Translation;

/// <summary>
/// Default runner: one batch call over the whole manual through the configured provider, then read the segments back from
/// the memory so the job can verify completeness and placeholders before anything is stored as an output.
/// </summary>
public sealed class ServiceTranslationRunner(TranslationService translation) : ITranslationRunner
{
    public async Task<CommandResult<TranslationRunResult>> TranslateAsync(Manual manual, IReadOnlyList<string> languages,
        string? author, IProgress<TranslationProgress>? progress = null, CancellationToken ct = default)
    {
        try
        {
            await translation.TranslateMissingAsync(manual, languages, translation.Route(), author, progress, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
                                   && ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            return CommandResult<TranslationRunResult>.Rejected(AutomationErrorCodes.ProviderUnavailable,
                "翻译不可用：" + ex.Message);
        }
        var sources = translation.Segments(manual).Select(row => row.Segment.Text)
            .Distinct(StringComparer.Ordinal).ToList();
        var byLanguage = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var language in languages)
        {
            var lookup = translation.Lookup(language);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var source in sources)
                if (lookup.Find(source, SegmentKind.Text) is { } hit) map[source] = hit.Text;
            byLanguage[language] = map;
        }
        return CommandResult<TranslationRunResult>.Ok(new TranslationRunResult(byLanguage));
    }
}
