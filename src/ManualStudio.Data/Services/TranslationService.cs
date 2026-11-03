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
    /// <summary>Which machine translation engine to use: <see cref="TranslationEngine"/>.</summary>
    public const string Engine = "google.engine";

    /// <summary>HTTP proxy for the free web channel; Google is unreachable without one from mainland networks.</summary>
    public const string Proxy = "google.proxy";

    public const string Credentials = "google.credentials";
    public const string Project = "google.project";
    public const string Location = "google.location";
    public const string Bucket = "google.bucket";
    public const string Glossary = "google.glossary";
    public const string Model = "google.model";
    public const string UseGlossary = "google.useGlossary";
    public const string Route = "translation.route";
}

/// <summary>
/// How machine translation reaches Google. Both engines fill the same translation memory as drafts; they differ in
/// what they need to run and in how strictly terms are enforced.
/// </summary>
public enum TranslationEngine
{
    /// <summary>
    /// Cloud Translation v3. Needs a service account key and a project, and can enforce the term base as a glossary,
    /// so term translations come back exactly as written. Has a quota and an SLA.
    /// </summary>
    Cloud,

    /// <summary>
    /// The free channel translate.google.com's own page uses. No credentials at all, but no glossary either: terms
    /// marked 不要翻译 stay protected, other terms rely on the post-translation term check.
    /// </summary>
    Web,
}

/// <summary>Translation memory, machine translation of manuals, review workbooks and Google settings.</summary>
public sealed class TranslationService(DataContextFactory factory, SettingsService settings)
{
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
        var memory = db.Translations.AsNoTracking().Where(t => missing.Contains(t.Language)).ToList().ToLookup(t => t.Language);
        var indexes = missing.ToDictionary(l => l, l => new SimilarSentences(memory[l]));
        return rows.Select(row =>
        {
            var suggestions = new Dictionary<string, TranslationSuggestion>();
            foreach (var language in missing.Where(l => row.Translations[l] is null))
                if (indexes[language].Find(row.Segment.Text) is { } suggestion)
                    suggestions[language] = suggestion;
            return suggestions.Count == 0 ? row : row with { Suggestions = suggestions };
        }).ToList();
    }

    /// <summary>Stores a translation; empty text removes it.</summary>
    public void Save(string source, string language, string text, TranslationStatus status, string origin, string? author)
    {
        using var db = factory.Create();
        new DbTranslationMemory(db, author).Put(source, language, text, status, origin);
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
    }

    public async Task<BatchResult> TranslateMissingAsync(Manual manual, IReadOnlyList<string> languages, TranslationRoute route,
        ITranslationProvider provider, string? author, IProgress<TranslationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var sources = Segments(manual).Select(r => r.Segment.Text).ToList();
        using var db = factory.Create();
        var terms = db.Terms.AsNoTracking().ToList();
        var translator = new BatchTranslator(provider, new DbTranslationMemory(db, author), terms);
        return await translator.TranslateMissingAsync(sources, languages, route, progress, cancellationToken);
    }

    /// <summary>Runs batch translation with the engine the settings point at, and disposes it afterwards.</summary>
    public async Task<BatchResult> TranslateMissingAsync(Manual manual, IReadOnlyList<string> languages, TranslationRoute route,
        string? author, IProgress<TranslationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var provider = CreateProvider();
        try
        {
            return await TranslateMissingAsync(manual, languages, route, provider, author, progress, cancellationToken);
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
        return new ReviewImportResult(language, updated, reviewed, skipped);
    }

    public GoogleTranslationOptions GoogleOptions() => new()
    {
        CredentialsPath = settings.Get(TranslationSettingKeys.Credentials) ?? "",
        ProjectId = settings.Get(TranslationSettingKeys.Project) ?? "",
        Location = settings.Get(TranslationSettingKeys.Location) is { Length: > 0 } location ? location : "us-central1",
        Bucket = settings.Get(TranslationSettingKeys.Bucket) ?? "",
        GlossaryId = settings.Get(TranslationSettingKeys.Glossary) is { Length: > 0 } glossary ? glossary : "manualstudio-terms",
        Model = settings.Get(TranslationSettingKeys.Model) is { Length: > 0 } model ? model : "general/nmt",
        UseGlossary = settings.Get(TranslationSettingKeys.UseGlossary) == "true",
    };

    public GoogleWebOptions WebOptions() => new()
    {
        Proxy = settings.Get(TranslationSettingKeys.Proxy)?.Trim() ?? "",
    };

    /// <summary>
    /// The configured engine. Never configured means the free web channel, because that is the one that runs without
    /// a Cloud project; Cloud still wins once a user selects it.
    /// </summary>
    public TranslationEngine Engine() =>
        settings.Get(TranslationSettingKeys.Engine) == nameof(TranslationEngine.Cloud) ? TranslationEngine.Cloud : TranslationEngine.Web;

    /// <summary>What the selected engine still needs before it can run; null when it can run.</summary>
    public string? ProviderProblem() => Engine() switch
    {
        TranslationEngine.Web => WebOptions().Problem,
        _ => GoogleOptions().Problem,
    };

    /// <summary>Builds the provider the settings point at, so the workbench, the settings test and batch runs agree.</summary>
    public ITranslationProvider CreateProvider() => Engine() switch
    {
        TranslationEngine.Web => new GoogleWebTranslationProvider(WebOptions()),
        _ => new GoogleTranslationProvider(GoogleOptions()),
    };

    /// <summary>Translates one short sentence with the selected engine; used by the settings page.</summary>
    public async Task<string> TestProviderAsync(CancellationToken cancellationToken = default)
    {
        var provider = CreateProvider();
        try
        {
            return provider switch
            {
                GoogleWebTranslationProvider web => await web.TestAsync(cancellationToken),
                GoogleTranslationProvider cloud => await cloud.TestAsync(cancellationToken),
                _ => throw new InvalidOperationException("未知的翻译引擎。"),
            };
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }

    public TranslationRoute Route() =>
        settings.Get(TranslationSettingKeys.Route) == nameof(TranslationRoute.EnglishPivot) ? TranslationRoute.EnglishPivot : TranslationRoute.Direct;

    /// <summary>Uploads the term base to Google as a glossary and switches glossary use on.</summary>
    public async Task<long> SyncGlossaryAsync(CancellationToken cancellationToken = default)
    {
        using var db = factory.Create();
        var csv = TermTools.GlossaryCsv(db.Terms.AsNoTracking().ToList());
        // Google glossaries cannot be edited in place: the old one is deleted before the new one is created. If creation
        // fails, the terms must not stay "on" — every later translation would fail with a missing glossary.
        settings.Set(TranslationSettingKeys.UseGlossary, "false");
        var entries = await new GoogleTranslationProvider(GoogleOptions()).SyncGlossaryAsync(csv, cancellationToken);
        settings.Set(TranslationSettingKeys.UseGlossary, "true");
        return entries;
    }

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
internal sealed class DbTranslationMemory(ManualStudioDbContext db, string? author) : ITranslationMemory
{
    public TranslationEntry? Get(string source, string language)
    {
        var hash = TranslationEntry.HashOf(source);
        return db.Translations.FirstOrDefault(t => t.SourceHash == hash && t.Language == language);
    }

    public void Put(string source, string language, string text, TranslationStatus status, string origin)
    {
        var entry = Get(source, language);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (entry is not null)
            {
                db.Translations.Remove(entry);
                db.SaveChanges();
            }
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
        db.SaveChanges();
    }
}
