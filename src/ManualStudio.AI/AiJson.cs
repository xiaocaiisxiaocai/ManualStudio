using System.Text.Json;

namespace ManualStudio.AI;

/// <summary>Lenient reading of model output: tolerates code fences, leading prose and property-name casing.</summary>
public static class AiJson
{
    public static bool TryParse(string? text, out JsonElement json)
    {
        json = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var start = text.IndexOfAny(['{', '[']);
        var end = Math.Max(text.LastIndexOf('}'), text.LastIndexOf(']'));
        if (start < 0 || end <= start)
            return false;
        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)], new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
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
