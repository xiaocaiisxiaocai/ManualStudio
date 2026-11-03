using ManualStudio.Core.Model;
using ManualStudio.Language;

namespace ManualStudio.Translation;

/// <summary>The translation of a similar sentence, offered for a sentence that has none yet.</summary>
public sealed record TranslationSuggestion(string Source, string Text, double Similarity, bool Reviewed);

/// <summary>
/// Finds, in the translation memory of one language, the sentence most similar to a new one. Memory is keyed by exact
/// source text, so changing a sentence slightly (a model name, a word) leaves it untranslated; the translation of the old
/// wording is usually most of the work.
/// </summary>
public sealed class SimilarSentences
{
    public const double MinSimilarity = 0.7;

    private readonly List<TranslationEntry> _entries = [];
    private readonly Dictionary<string, List<int>> _byBigram = [];

    public SimilarSentences(IEnumerable<TranslationEntry> entries)
    {
        foreach (var entry in entries.Where(e => !string.IsNullOrWhiteSpace(e.Text)))
        {
            var index = _entries.Count;
            _entries.Add(entry);
            foreach (var gram in Bigrams(entry.Source))
            {
                if (!_byBigram.TryGetValue(gram, out var list))
                    _byBigram[gram] = list = [];
                list.Add(index);
            }
        }
    }

    public TranslationSuggestion? Find(string source)
    {
        var grams = Bigrams(source);
        if (grams.Count < 3)
            return null;
        var shared = new Dictionary<int, int>();
        foreach (var gram in grams)
            if (_byBigram.TryGetValue(gram, out var list))
                foreach (var index in list)
                    shared[index] = shared.GetValueOrDefault(index) + 1;

        // Dice similarity ≥ 0.7 needs at least 0.35 × (|a| + |b|) ≥ 0.35 × |a| shared bigrams.
        var best = shared.Where(s => s.Value >= grams.Count * MinSimilarity / 2)
            .Select(s => _entries[s.Key])
            .Where(e => e.Source != source)
            .Select(e => (Entry: e, Similarity: TextMatching.BigramSimilarity(source, e.Source)))
            .Where(x => x.Similarity >= MinSimilarity)
            .OrderByDescending(x => x.Similarity)
            .ThenByDescending(x => x.Entry.Status == TranslationStatus.Reviewed)
            .FirstOrDefault();
        return best.Entry is null ? null
            : new TranslationSuggestion(best.Entry.Source, best.Entry.Text, best.Similarity, best.Entry.Status == TranslationStatus.Reviewed);
    }

    private static HashSet<string> Bigrams(string text)
    {
        var normalized = TextMatching.Normalize(text);
        var grams = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < normalized.Length; i++)
            grams.Add(normalized.Substring(i, 2));
        return grams;
    }
}
