using ManualStudio.AI;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Language;

namespace ManualStudio.Data.Services;

/// <summary>
/// Applies model-proposed labels to screen elements. What a person wrote always wins: only an empty description and the
/// default "button" kind are filled, and every element the model touched is flagged for review because a model wrote it.
/// </summary>
public static class AiLabelApplier
{
    public static int Apply(IReadOnlyList<ScreenElement> elements, IReadOnlyList<LabelDraft> drafts)
    {
        if (elements.Count == 0 || drafts.Count == 0) return 0;
        var byLabel = new Dictionary<string, LabelDraft>(StringComparer.Ordinal);
        foreach (var draft in drafts)
        {
            var key = TextMatching.Normalize(draft.Label);
            if (key.Length > 0) byLabel.TryAdd(key, draft);
        }
        var applied = 0;
        foreach (var element in elements)
        {
            if (!byLabel.TryGetValue(TextMatching.Normalize(element.Label), out var draft)) continue;
            var changed = false;
            if (string.IsNullOrWhiteSpace(element.Description) && !string.IsNullOrWhiteSpace(draft.Description))
            {
                element.Description = draft.Description.Trim();
                changed = true;
            }
            if (element.Kind == ElementKind.Button && draft.Kind is { } kind && kind != ElementKind.Button)
            {
                element.Kind = kind;
                changed = true;
            }
            if (!changed) continue;
            element.NeedsReview = true;
            applied++;
        }
        return applied;
    }
}
