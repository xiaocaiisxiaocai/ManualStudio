using System.Text.Json;
using System.Text.RegularExpressions;

namespace ManualStudio.AI;

/// <summary>Lenient reading of model output: tolerates reasoning tags, code fences, leading prose and property-name casing.</summary>
public static partial class AiJson
{
    [GeneratedRegex(@"<think\b[^>]*>[\s\S]*?</think>", RegexOptions.IgnoreCase, 500)]
    private static partial Regex ThinkBlock();

    [GeneratedRegex(@"```(?:json[a-z0-9]*)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase, 500)]
    private static partial Regex CodeFence();

    public static bool TryParse(string? text, out JsonElement json) => TryParse(text, out json, out _);

    /// <summary>
    /// Parses the reply. <paramref name="lenient"/> is true when the strict parse failed and the JSON was cut out of
    /// surrounding prose; callers log that so a drifting model format stays visible.
    /// </summary>
    public static bool TryParse(string? text, out JsonElement json, out bool lenient)
    {
        lenient = false;
        json = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var trimmed = text.Trim();
        if (TryParseStrict(trimmed, out json))
            return true;

        // Reasoning models (DeepSeek-R1, Qwen3) often emit <think>...</think> prose containing brackets like [1.1],
        // and some servers prefill <think> in the template so only the closing </think> appears in the reply.
        var cleaned = ThinkBlock().Replace(trimmed, "").Trim();
        var strayClose = cleaned.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (strayClose >= 0)
            cleaned = cleaned[(strayClose + "</think>".Length)..].Trim();
        if (TryParseStrict(cleaned, out json))
        {
            lenient = true;
            return true;
        }

        // Try fenced code blocks next (last match first, as models put the final answer after any examples).
        var fences = CodeFence().Matches(cleaned);
        for (var i = fences.Count - 1; i >= 0; i--)
        {
            var candidate = fences[i].Groups[1].Value.Trim();
            if (TryParseStrict(candidate, out json))
            {
                lenient = true;
                return true;
            }
        }

        var start = cleaned.IndexOfAny(['{', '[']);
        var end = Math.Max(cleaned.LastIndexOf('}'), cleaned.LastIndexOf(']'));
        if (start < 0 || end <= start)
            return false;
        if (!TryParseStrict(cleaned[start..(end + 1)], out json))
            return false;
        lenient = true;
        return true;
    }

    /// <summary>Parses only when the whole reply is JSON (code fences and prose are not stripped).</summary>
    public static bool TryParseStrict(string? text, out JsonElement json)
    {
        json = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            // A bare JSON primitive (e.g. "ok", 123, null) is never a valid structured AI response and must trigger retry.
            if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                return false;
            json = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static JsonElement? Property(this JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    public static string Text(this JsonElement element, string name) =>
        element.Property(name) is { } value
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!.Trim(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToString(),
                JsonValueKind.Array => string.Join("\n", value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString())),
                _ => "",
            }
            : "";

    public static IReadOnlyList<string> Strings(this JsonElement element, string name) =>
        element.Property(name) is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : v.ToString()).Where(s => s.Length > 0).ToList()
            : element.Text(name) is { Length: > 0 } single ? [single] : [];

    public static IReadOnlyList<JsonElement> Items(this JsonElement element, string name) =>
        element.Property(name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToList()
        : element.ValueKind == JsonValueKind.Array ? element.EnumerateArray().ToList()
        : [];

    public static int? Int(this JsonElement element, string name) =>
        element.Property(name) is { } value && (value.ValueKind == JsonValueKind.Number ? value.TryGetInt32(out var n) : int.TryParse(value.ToString(), out n)) ? n : null;
}
