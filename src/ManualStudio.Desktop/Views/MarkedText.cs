using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using ManualStudio.Core.Text;

namespace ManualStudio.Desktop.Views;

/// <summary>
/// Shows text in a <see cref="TextBlock"/> with the places that still need a person marked in colour: 【待填：…】 (data
/// that must be filled in) on orange and 【待確認…】 (text to check) on yellow, so a check result points at the words
/// themselves and not only at the section. An optional bold <see cref="LeadProperty"/> goes in front (a notice's level,
/// a button's name).
/// </summary>
public static partial class MarkedText
{
    public static readonly AttachedProperty<string?> TextProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, string?>("Text", typeof(MarkedText));

    public static readonly AttachedProperty<string?> LeadProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, string?>("Lead", typeof(MarkedText));

    private static readonly IBrush MissingBackground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#FDBA74"));
    private static readonly IBrush MissingForeground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#7C2D12"));
    private static readonly IBrush PendingBackground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#FDE68A"));
    private static readonly IBrush PendingForeground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#78350F"));

    [GeneratedRegex(@"【待填：[^】]*】|【待確認[^】]*】")]
    private static partial Regex Marker();

    static MarkedText()
    {
        TextProperty.Changed.AddClassHandler<TextBlock>((block, _) => Build(block));
        LeadProperty.Changed.AddClassHandler<TextBlock>((block, _) => Build(block));
    }

    public static string? GetText(TextBlock block) => block.GetValue(TextProperty);
    public static void SetText(TextBlock block, string? value) => block.SetValue(TextProperty, value);
    public static string? GetLead(TextBlock block) => block.GetValue(LeadProperty);
    public static void SetLead(TextBlock block, string? value) => block.SetValue(LeadProperty, value);

    private static void Build(TextBlock block)
    {
        var inlines = new InlineCollection();
        if (GetLead(block) is { Length: > 0 } lead)
            inlines.Add(new Run(lead) { FontWeight = FontWeight.SemiBold });
        foreach (var (text, marker) in Split(GetText(block) ?? ""))
        {
            if (marker is null)
            {
                foreach (var run in InlineText.Parse(text))
                    inlines.Add(run.Bold
                        ? new Run(run.Text) { FontWeight = FontWeight.Bold }
                        : new Run(run.Text));
                continue;
            }
            var missing = marker == Kind.Missing;
            inlines.Add(new Run(" " + text + " ")
            {
                Background = missing ? MissingBackground : PendingBackground,
                Foreground = missing ? MissingForeground : PendingForeground,
                FontWeight = FontWeight.Bold,
            });
        }
        block.Inlines = inlines;
    }

    public enum Kind { Missing, Pending }

    /// <summary>The text cut into plain pieces and marked pieces (exposed for tests).</summary>
    public static IReadOnlyList<(string Text, Kind? Marker)> Split(string text)
    {
        var parts = new List<(string, Kind?)>();
        var at = 0;
        foreach (Match match in Marker().Matches(text))
        {
            if (match.Index > at)
                parts.Add((text[at..match.Index], null));
            parts.Add((match.Value, match.Value.StartsWith("【待填", StringComparison.Ordinal) ? Kind.Missing : Kind.Pending));
            at = match.Index + match.Length;
        }
        if (at < text.Length)
            parts.Add((text[at..], null));
        return parts;
    }
}
