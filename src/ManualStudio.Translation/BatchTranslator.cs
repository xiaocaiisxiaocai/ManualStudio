using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Model;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Translation;

/// <summary>Machine translation service; texts are HTML prepared by <see cref="HtmlProtection"/>.</summary>
public interface ITranslationProvider
{
    string Name { get; }

    Task<IReadOnlyList<string>> TranslateAsync(IReadOnlyList<string> html, string sourceLanguage, string targetLanguage,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Some texts of one <see cref="ITranslationProvider.TranslateAsync"/> call failed. <see cref="Results"/> follows the
/// input order, with null for every text that has no usable translation, so a caller that can keep partial work (the
/// translation memory) does, while a caller that needs all of it (a whole Word document) simply fails.
/// </summary>
public sealed class PartialTranslationException(string message, IReadOnlyList<string?> results, Exception? inner)
    : InvalidOperationException(message, inner)
{
    public IReadOnlyList<string?> Results { get; } = results;
}

/// <summary>Read and write access to the translation memory.</summary>
public interface ITranslationMemory
{
    TranslationEntry? Get(string source, string language);
    void Put(string source, string language, string text, TranslationStatus status, string origin);
}

/// <summary>
/// Optional bulk write for batch translation. One request returns up to a hundred sentences; committing them one by one
/// costs a database round trip per sentence, so a memory that can do better implements this.
/// </summary>
public interface IBatchTranslationMemory
{
    void PutMany(IReadOnlyList<(string Source, string Language, string Text, TranslationStatus Status, string Origin)> entries);
}

public enum TranslationRoute
{
    /// <summary>Chinese straight to each language.</summary>
    Direct,

    /// <summary>Chinese to English, then English to Thai and Vietnamese; English can be reviewed in-house first.</summary>
    EnglishPivot,
}

public sealed record TranslationProgress(string Language, int Done, int Total);

public sealed record BatchResult(IReadOnlyDictionary<string, int> Translated, int Characters);

/// <summary>
/// Translates the source texts that have no translation yet. Existing translations (draft or reviewed) are never overwritten,
/// so every sentence is sent once and human edits survive re-runs.
/// </summary>
public sealed class BatchTranslator(ITranslationProvider provider, ITranslationMemory memory, IReadOnlyList<Term> terms)
{
    private const int MaxSegmentsPerRequest = 100;
    private const int MaxCharactersPerRequest = 20_000;

    public async Task<BatchResult> TranslateMissingAsync(IReadOnlyList<string> sources, IReadOnlyList<string> languages,
        TranslationRoute route, IProgress<TranslationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var protectedTerms = TermTools.DoNotTranslate(terms);
        var translated = new Dictionary<string, int>();
        var characters = 0;
        var ordered = languages.OrderBy(l => l == ManualLanguages.English ? 0 : 1).ToList();
        var needEnglishFirst = route == TranslationRoute.EnglishPivot && ordered.Any(l => l != ManualLanguages.English);

        if (needEnglishFirst && !ordered.Contains(ManualLanguages.English))
            ordered.Insert(0, ManualLanguages.English);

        foreach (var language in ordered)
        {
            var missing = sources.Distinct().Where(s => memory.Get(s, language) is null).ToList();
            var viaEnglish = route == TranslationRoute.EnglishPivot && language != ManualLanguages.English;
            var pending = missing.Select(s => (Source: s, Input: viaEnglish ? memory.Get(s, ManualLanguages.English)?.Text : s))
                .Where(p => p.Input is not null)
                .ToList();
            var done = 0;
            progress?.Report(new TranslationProgress(language, 0, pending.Count));

            foreach (var chunk in Chunks(pending.Select(p => (p.Source, Html: HtmlProtection.ToHtml(p.Input!, protectedTerms))).ToList()))
            {
                var origin = viaEnglish ? $"{provider.Name}（經英文）" : provider.Name;
                IReadOnlyList<string> results;
                try
                {
                    results = await provider.TranslateAsync(chunk.Select(c => c.Html).ToList(),
                        viaEnglish ? ManualLanguages.English : ManualLanguages.Source, language, cancellationToken);
                }
                catch (PartialTranslationException partial) when (partial.Results.Count == chunk.Count)
                {
                    // Keep what did come back: those sentences are not sent again on the next run, and the failed ones
                    // stay missing, so the job still reports them. The caller still sees the failure.
                    var kept = Write(chunk, partial.Results, language, origin);
                    AppLog.For("Translation").LogWarning("机器翻译部分失败（{Language}）：本批保存 {Kept}/{Total} 句", language,
                        kept, chunk.Count);
                    throw;
                }
                if (results.Count != chunk.Count)
                    throw new InvalidOperationException($"{provider.Name} 返回了 {results.Count} 条译文，应为 {chunk.Count} 条。");
                Write(chunk, results, language, origin);
                characters += chunk.Sum(c => c.Html.Length);
                done += chunk.Count;
                progress?.Report(new TranslationProgress(language, done, pending.Count));
            }
            if (languages.Contains(language))
                translated[language] = done;
        }
        AppLog.For("Translation").LogInformation("机器翻译完成（{Provider}，{Route}）：{Counts}，共 {Characters} 字符", provider.Name, route,
            string.Join("，", translated.Select(t => $"{t.Key} {t.Value} 句")), characters);
        return new BatchResult(translated, characters);
    }

    /// <summary>Stores the chunk's translations as drafts, skipping null (failed) and blank answers; returns how many were stored.</summary>
    private int Write(List<(string Source, string Html)> chunk, IReadOnlyList<string?> results, string language, string origin)
    {
        var writes = chunk.Select((item, i) => (item.Source, Text: results[i]))
            .Where(w => !string.IsNullOrWhiteSpace(w.Text))
            .Select(w => (w.Source, Language: language, Text: HtmlProtection.FromHtml(w.Text!), Status: TranslationStatus.Draft,
                Origin: origin))
            .ToList();
        if (writes.Count == 0)
            return 0;
        if (memory is IBatchTranslationMemory batch)
            batch.PutMany(writes);
        else
            foreach (var write in writes)
                memory.Put(write.Source, write.Language, write.Text, write.Status, write.Origin);
        return writes.Count;
    }

    private static IEnumerable<List<(string Source, string Html)>> Chunks(List<(string Source, string Html)> items)
    {
        var chunk = new List<(string, string)>();
        var size = 0;
        foreach (var item in items)
        {
            if (chunk.Count > 0 && (chunk.Count >= MaxSegmentsPerRequest || size + item.Html.Length > MaxCharactersPerRequest))
            {
                yield return chunk;
                chunk = [];
                size = 0;
            }
            chunk.Add(item);
            size += item.Html.Length;
        }
        if (chunk.Count > 0)
            yield return chunk;
    }
}
