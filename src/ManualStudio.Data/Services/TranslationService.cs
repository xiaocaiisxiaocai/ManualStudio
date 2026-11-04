using ManualStudio.Assembly;
using ManualStudio.Core.Model;
using ManualStudio.Import;
using ManualStudio.Translation;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

/// <summary>A source sentence of a manual with its translations (null when missing).</summary>
public sealed record SegmentRow(SourceSegment Segment, IReadOnlyDictionary<string, TranslationEntry?> Translations)
{
    public string Key => TranslationEntry.HashOf(Segment.Text);

    /// <summary>For missing translations: the translation of the most similar translated sentence, by language.</summary>
    public IReadOnlyDictionary<string, TranslationSuggestion> Suggestions { get; init; } = new Dictionary<string, TranslationSuggestion>();
}

public sealed record ReviewImportResult(string Language, int Updated, int Reviewed, int Skipped);

public static class TranslationSettingKeys
{
    /// <summary>HTTP proxy for the free web channel; Google is unreachable without one from mainland networks.</summary>
    public const string Proxy = "google.proxy";

    /// <summary>Override for the web endpoint, for mirrors or a gateway. Empty means <see cref="GoogleWebOptions.DefaultEndpoint"/>.</summary>
    public const string Endpoint = "translation.endpoint";

    public const string Route = "translation.route";
}

/// <summary>Translation memory, machine translation of manuals, review workbooks and Google settings.</summary>
public sealed class TranslationService(DataContextFactory factory, SettingsService settings)
{
    private readonly object _indexLock = new();
    private readonly Dictionary<string, SimilarSentences> _suggestionIndexes = new(StringComparer.Ordinal);
    private int _indexGeneration;

    public ITranslationLookup Lookup(string language)
    {
        using var db = factory.Create();
        return CreateLookup(db, language);
    }

    internal static ITranslationLookup CreateLookup(ManualStudioDbContext db, string language) =>
        new TranslationLookup(language,
            db.Translations.AsNoTracking().Where(t => t.Language == language).ToList().ToDictionary(t => t.Source, StringComparer.Ordinal),
            db.Terms.AsNoTracking().ToList());

    /// <summary>Every translatable text of the manual with its translation in each target language.</summary>
    public IReadOnlyList<SegmentRow> Segments(Manual manual)
    {
        using var db = factory.Create();
        var lineage = DataHelpers.LoadLineage(db, manual.MachineId);
        var segments = ManualSegments.Collect(manual, lineage, new EfModuleStore(db), new RenderOptions { GlobalVariables = settings.GlobalVariables() });
        var hashes = segments.Select(s => TranslationEntry.HashOf(s.Text)).ToHashSet();
        var entries = db.Translations.AsNoTracking().Where(t => hashes.Contains(t.SourceHash)).ToList()
            .ToLookup(t => (t.Source, t.Language));
        var rows = segments.Select(s => new SegmentRow(s, ManualLanguages.Targets.ToDictionary(
            l => l, l => entries[(s.Text, l)].FirstOrDefault()))).ToList();

        // Sentences without a translation get the translation of the most similar translated one as a suggestion.
        var missing = ManualLanguages.Targets.Where(l => rows.Any(r => r.Translations[l] is null)).ToList();
        if (missing.Count == 0)
            return rows;
        var indexes = missing.ToDictionary(l => l, l => SuggestionIndex(db, l));
        return rows.Select(row =>
        {
            var suggestions = new Dictionary<string, TranslationSuggestion>();
            foreach (var language in missing.Where(l => row.Translations[l] is null))
                if (indexes[language].Find(row.Segment.Text) is { } suggestion)
                    suggestions[language] = suggestion;
            return suggestions.Count == 0 ? row : row with { Suggestions = suggestions };
        }).ToList();
    }

    /// <summary>
    /// Similarity index over one language's memory. Building it means reading every translation of that language, so it
    /// is cached until something writes; otherwise every refresh of the workbench rebuilds it for all three languages.
    /// </summary>
    private SimilarSentences SuggestionIndex(ManualStudioDbContext db, string language)
    {
        int generation;
        lock (_indexLock)
        {
            if (_suggestionIndexes.TryGetValue(language, out var cached))
                return cached;
            generation = _indexGeneration;
        }
        var index = new SimilarSentences(db.Translations.AsNoTracking().Where(t => t.Language == language).ToList());
        lock (_indexLock)
        {
            // A write may have happened while this index was built; caching it then would serve stale suggestions.
            if (generation != _indexGeneration)
                return index;
            _suggestionIndexes[language] = index;
            return index;
        }
    }

    /// <summary>
    /// Every translation write goes through this service, so clearing here covers the workbench, review imports and batch
    /// runs. A failed batch may still have written some sentences, which is why the batch path clears in a finally.
    /// </summary>
    private void ForgetSuggestionIndexes()
    {
        lock (_indexLock)
        {
            _indexGeneration++;
            _suggestionIndexes.Clear();
        }
    }

    /// <summary>Stores a translation; empty text removes it.</summary>
    public void Save(string source, string language, string text, TranslationStatus status, string origin, string? author)
    {
        using var db = factory.Create();
        new DbTranslationMemory(db, author).Put(source, language, text, status, origin);
        ForgetSuggestionIndexes();
    }

    public void SetStatus(IEnumerable<string> sources, string language, TranslationStatus status, string? author)
    {
        using var db = factory.Create();
        var hashes = sources.Select(TranslationEntry.HashOf).ToHashSet();
        foreach (var entry in db.Translations.Where(t => t.Language == language && hashes.Contains(t.SourceHash)))
        {
            entry.Status = status;
            entry.UpdatedAt = DateTime.Now;
            entry.UpdatedBy = author;
        }
        db.SaveChanges();
        ForgetSuggestionIndexes();
    }

    public async Task<BatchResult> TranslateMissingAsync(Manual manual, IReadOnlyList<string> languages, TranslationRoute route,
        ITranslationProvider provider, string? author, IProgress<TranslationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var sources = Segments(manual).Select(r => r.Segment.Text).ToList();
        return await TranslateMissingAsync(sources, languages, route, provider, author, progress, cancellationToken);
    }

    /// <summary>
    /// Translates the caller's exact source texts. Automation passes the segments collected from its draft; passing a
    /// Manual with temporary module ids would make the memory translate a different library module.
    /// </summary>
    public async Task<BatchResult> TranslateMissingAsync(IReadOnlyList<string> sourceTexts, IReadOnlyList<string> languages,
        TranslationRoute route, ITranslationProvider provider, string? author,
        IProgress<TranslationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        using var db = factory.Create();
        var terms = db.Terms.AsNoTracking().ToList();
        var translator = new BatchTranslator(provider, new DbTranslationMemory(db, author), terms);
        try
        {
            return await translator.TranslateMissingAsync(sourceTexts, languages, route, progress, cancellationToken);
        }
        finally
        {
            // A failed run may still have stored the sentences it had already translated.
            ForgetSuggestionIndexes();
        }
    }

    /// <summary>Runs batch translation with the provider built from the web settings, and disposes it afterwards.</summary>
    public async Task<BatchResult> TranslateMissingAsync(Manual manual, IReadOnlyList<string> languages, TranslationRoute route,
        string? author, IProgress<TranslationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var sources = Segments(manual).Select(r => r.Segment.Text).ToList();
        return await TranslateMissingAsync(sources, languages, route, author, progress, cancellationToken);
    }

    public async Task<BatchResult> TranslateMissingAsync(IReadOnlyList<string> sourceTexts, IReadOnlyList<string> languages,
        TranslationRoute route, string? author, IProgress<TranslationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var provider = CreateProvider();
        try
        {
            return await TranslateMissingAsync(sourceTexts, languages, route, provider, author, progress, cancellationToken);
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }

    public int ExportReview(Manual manual, string language, string path)
    {
        if (!ManualLanguages.Targets.Contains(language))
            throw new InvalidOperationException($"审核表只支持目标语言（en、th、vi），不能用「{ManualLanguages.NameOf(language)}」导出。");
        var rows = Segments(manual).Select(r =>
        {
            var entry = r.Translations[language];
            return new ReviewRow(r.Key, string.Join("／", r.Segment.Locations.Take(2)), r.Segment.Text,
                language == ManualLanguages.English ? null : r.Translations[ManualLanguages.English]?.Text,
                entry?.Text ?? "",
                entry is null ? TranslationWorkbook.Untranslated : entry.Status == TranslationStatus.Reviewed ? TranslationWorkbook.Reviewed : TranslationWorkbook.Draft);
        }).ToList();
        TranslationWorkbook.Write(path, language, rows);
        return rows.Count;
    }

    /// <summary>
    /// Reads a review workbook back. An edited translation counts as reviewed; an unchanged one is reviewed only when its
    /// status says 已審核. Rows whose source text no longer matches its key are skipped.
    /// </summary>
    public ReviewImportResult ImportReview(string path, string? author)
    {
        var (language, rows) = TranslationWorkbook.Read(path);
        if (!ManualLanguages.Targets.Contains(language))
            throw new InvalidDataException($"审核表的语言「{language}」无法识别。");
        using var db = factory.Create();
        var memory = new DbTranslationMemory(db, author);
        int updated = 0, reviewed = 0, skipped = 0;
        foreach (var row in rows)
        {
            if (TranslationEntry.HashOf(row.Source) != row.Key || row.Text.Length == 0)
            {
                skipped++;
                continue;
            }
            var current = memory.Get(row.Source, language);
            var changed = current is null || current.Text != row.Text;
            var markedReviewed = row.Status == TranslationWorkbook.Reviewed;
            if (!changed && (!markedReviewed || current!.Status == TranslationStatus.Reviewed))
                continue;
            memory.Put(row.Source, language, row.Text, changed || markedReviewed ? TranslationStatus.Reviewed : TranslationStatus.Draft, "Excel 審核");
            if (changed)
                updated++;
            reviewed++;
        }
        ForgetSuggestionIndexes();
        return new ReviewImportResult(language, updated, reviewed, skipped);
    }

    public GoogleWebOptions WebOptions() => new()
    {
        Proxy = settings.Get(TranslationSettingKeys.Proxy)?.Trim() ?? "",
        Endpoint = settings.Get(TranslationSettingKeys.Endpoint) is { Length: > 0 } endpoint
            ? endpoint.Trim()
            : GoogleWebOptions.DefaultEndpoint,
    };

    /// <summary>
    /// What the web channel still needs before it can run; null when it can run. An empty proxy is not a problem: it
    /// means "use the Windows system proxy, then go direct".
    /// </summary>
    public string? ProviderProblem() => WebOptions().Problem;

    /// <summary>Builds the web provider, so the workbench, the settings test and batch runs agree.</summary>
    public GoogleWebTranslationProvider CreateProvider() => new(WebOptions());

    /// <summary>Translates one short sentence; used by the settings page.</summary>
    public async Task<string> TestProviderAsync(CancellationToken cancellationToken = default)
    {
        using var provider = CreateProvider();
        return await provider.TestAsync(cancellationToken);
    }

    public TranslationRoute Route() =>
        settings.Get(TranslationSettingKeys.Route) == nameof(TranslationRoute.EnglishPivot) ? TranslationRoute.EnglishPivot : TranslationRoute.Direct;

    /// <summary>Glossary appendix rows: terms that occur in the manual's source text and have something to show in the language.</summary>
    public static List<GlossaryRow> Glossary(IEnumerable<string> sourceTexts, IEnumerable<Term> terms, string language)
    {
        var text = string.Join("\n", sourceTexts);
        var rows = new List<GlossaryRow>();
        foreach (var term in terms.Where(t => t.SourceForms.Any(f => text.Contains(f, StringComparison.Ordinal))))
        {
            var definition = term.Definitions.GetValueOrDefault(language)
                ?? (language == ManualLanguages.Source ? null : term.Definitions.GetValueOrDefault(ManualLanguages.English) ?? term.Definitions.GetValueOrDefault(ManualLanguages.Source));
            var translation = language == ManualLanguages.Source ? null : term.In(language);
            if (definition is null && (translation is null || language == ManualLanguages.Source))
                continue;
            rows.Add(new GlossaryRow(term.Source, translation, definition));
        }
        return rows;
    }

    private sealed class TranslationLookup(string language, Dictionary<string, TranslationEntry> entries, IReadOnlyList<Term> terms) : ITranslationLookup
    {
        public string Language => language;

        public TranslationHit? Find(string source, SegmentKind kind)
        {
            if (!entries.TryGetValue(source, out var entry))
                return null;
            var mismatches = kind == SegmentKind.ScreenLabel ? 0 : TermTools.Mismatches(source, entry.Text, terms, language).Count;
            return new TranslationHit(entry.Text, entry.Status == TranslationStatus.Reviewed, mismatches);
        }
    }
}

/// <summary><see cref="ITranslationMemory"/> over one database context; every write is saved immediately.</summary>
internal sealed class DbTranslationMemory(ManualStudioDbContext db, string? author) : ITranslationMemory, IBatchTranslationMemory
{
    public TranslationEntry? Get(string source, string language) => Find(source, language);

    /// <summary>Prefers an entity already added in this context, so an unsaved write is not duplicated by a query.</summary>
    private TranslationEntry? Find(string source, string language)
    {
        var hash = TranslationEntry.HashOf(source);
        return db.Translations.Local.FirstOrDefault(t => t.SourceHash == hash && t.Language == language)
            ?? db.Translations.FirstOrDefault(t => t.SourceHash == hash && t.Language == language);
    }

    public void Put(string source, string language, string text, TranslationStatus status, string origin)
    {
        Apply(source, language, text, status, origin);
        db.SaveChanges();
    }

    /// <summary>One commit for a whole request, instead of one per sentence.</summary>
    public void PutMany(IReadOnlyList<(string Source, string Language, string Text, TranslationStatus Status, string Origin)> entries)
    {
        foreach (var (source, language, text, status, origin) in entries)
            Apply(source, language, text, status, origin);
        db.SaveChanges();
    }

    private void Apply(string source, string language, string text, TranslationStatus status, string origin)
    {
        var entry = Find(source, language);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (entry is not null)
                db.Translations.Remove(entry);
            return;
        }
        if (entry is null)
        {
            entry = new TranslationEntry { SourceHash = TranslationEntry.HashOf(source), Source = source, Language = language };
            db.Translations.Add(entry);
        }
        entry.Text = text.Trim();
        entry.Status = status;
        entry.Origin = origin;
        entry.UpdatedAt = DateTime.Now;
        entry.UpdatedBy = author;
    }
}
