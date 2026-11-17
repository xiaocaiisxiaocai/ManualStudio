using ManualStudio.AI;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using ManualStudio.Language;

namespace ManualStudio.Data.Services;

/// <summary>
/// Applies model-proposed labels to screen elements. What a person wrote always wins: only an empty description and the
/// default "button" kind are filled. AI text carries its pending marker; independent OCR review flags stay unchanged.
/// </summary>
public static class AiLabelApplier
{
    /// <summary>Resolve identities before applying anything: unknown, duplicated or ambiguous targets are rejected.</summary>
    public static IReadOnlyList<(ScreenElement Element, LabelDraft Draft)> Match(
        IReadOnlyList<ScreenElement> elements, IReadOnlyList<LabelDraft> drafts)
    {
        var byId = elements.Where(e => e.Id != Guid.Empty).GroupBy(e => e.Id)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var byLabel = elements.GroupBy(e => TextMatching.Normalize(e.Label))
            .Where(g => g.Key.Length > 0 && g.Count() == 1 && byId.ContainsKey(g.Single().Id))
            .ToDictionary(g => g.Key, g => g.Single());
        var duplicateIds = drafts.Where(d => d.ElementId is not null).GroupBy(d => d.ElementId!.Value)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var matched = new List<(ScreenElement Element, LabelDraft Draft)>();
        foreach (var draft in drafts)
        {
            var key = TextMatching.Normalize(draft.Label);
            ScreenElement? element;
            if (draft.ElementId is { } id)
            {
                if (duplicateIds.Contains(id) || !byId.TryGetValue(id, out element)
                    || TextMatching.Normalize(element.Label) != key) continue;
            }
            else if (!byLabel.TryGetValue(key, out element)) continue;
            matched.Add((element, draft));
        }
        return matched.GroupBy(m => m.Element.Id).Where(g => g.Count() == 1).Select(g => g.Single()).ToList();
    }

    public static int Apply(IReadOnlyList<ScreenElement> elements, IReadOnlyList<LabelDraft> drafts)
    {
        var applied = 0;
        foreach (var (element, draft) in Match(elements, drafts))
        {
            if (!string.IsNullOrWhiteSpace(element.Description) || string.IsNullOrWhiteSpace(draft.Description)) continue;
            var description = draft.Description.Trim();
            element.Description = InlineText.HasPendingMarker(description) ? description : description + InlineText.PendingMarker;
            if (element.Kind == ElementKind.Button && draft.Kind is { } kind && kind != ElementKind.Button)
                element.Kind = kind;
            applied++;
        }
        return applied;
    }
}
