using ManualStudio.Core.Model;
using ManualStudio.Import;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

/// <summary>The term base (术语库).</summary>
public sealed class TermService(DataContextFactory factory)
{
    public IReadOnlyList<Term> List(string? search = null)
    {
        using var db = factory.Create();
        var terms = db.Terms.AsNoTracking().OrderBy(t => t.Id).ToList();
        if (string.IsNullOrWhiteSpace(search))
            return terms;
        var term = search.Trim();
        return terms.Where(t =>
            t.SourceForms.Any(f => f.Contains(term, StringComparison.OrdinalIgnoreCase))
            || t.Translations.Values.Any(v => v.Contains(term, StringComparison.OrdinalIgnoreCase))
            || t.Definitions.Values.Any(v => v.Contains(term, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    public Term Save(Term edited, string? author)
    {
        using var db = factory.Create();
        var all = db.Terms.ToList();
        var term = Apply(db, all, edited, author);
        db.SaveChanges();
        return term;
    }

    private static Term Apply(ManualStudioDbContext db, List<Term> all, Term edited, string? author)
    {
        if (string.IsNullOrWhiteSpace(edited.Source))
            throw new InvalidOperationException("术语原文不能为空。");
        var source = edited.Source.Trim();
        var aliases = edited.Aliases.Select(a => a.Trim()).Where(a => a.Length > 0 && a != source)
            .Distinct(StringComparer.Ordinal).ToList();
        var term = edited.Id == 0 ? new Term() : all.FirstOrDefault(t => t.Id == edited.Id)
            ?? throw new InvalidOperationException("术语已被删除。");
        var forms = new[] { source }.Concat(aliases).ToList();
        var conflict = all.Where(t => !ReferenceEquals(t, term))
            .SelectMany(t => t.SourceForms.Select(form => (Term: t, Form: form)))
            .FirstOrDefault(x => forms.Contains(x.Form, StringComparer.Ordinal));
        if (conflict.Term is not null)
            throw new InvalidOperationException($"术语或别名「{conflict.Form}」已属于「{conflict.Term.Source}」。");

        term.Source = source;
        term.Aliases = aliases;
        term.Translations = Clean(edited.Translations);
        term.Definitions = Clean(edited.Definitions);
        term.DoNotTranslate = edited.DoNotTranslate;
        term.Notes = string.IsNullOrWhiteSpace(edited.Notes) ? null : edited.Notes.Trim();
        term.UpdatedAt = DateTime.Now;
        term.UpdatedBy = author;
        if (term.Id == 0)
        {
            db.Terms.Add(term);
            all.Add(term);
        }
        return term;
    }

    private static Dictionary<string, string> Clean(Dictionary<string, string> values) =>
        values.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value.Trim());

    public void Delete(int id)
    {
        using var db = factory.Create();
        db.Terms.Where(t => t.Id == id).ExecuteDelete();
    }

    public void ExportWorkbook(string path) => TermWorkbook.Write(path, List());

    /// <summary>Adds new terms and updates existing ones (matched by source text). Returns (added, updated).</summary>
    public (int Added, int Updated) ImportWorkbook(string path, string? author)
    {
        // A workbook may repeat a term (e.g. a merged cell); keep the last row so the import cannot fail halfway through.
        var imported = TermWorkbook.Read(path).GroupBy(t => t.Source).Select(g => g.Last()).ToList();
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var all = db.Terms.ToList();
        var existing = all.ToDictionary(t => t.Source);
        int added = 0, updated = 0;
        foreach (var term in imported)
        {
            if (existing.TryGetValue(term.Source, out var current))
            {
                term.Id = current.Id;
                updated++;
            }
            else
            {
                added++;
            }
            var saved = Apply(db, all, term, author);
            existing[saved.Source] = saved;
        }
        db.SaveChanges();
        transaction.Commit();
        return (added, updated);
    }
}
