using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ManualStudio.Automation.Contracts.Common;

/// <summary>
/// Versioned canonical JSON. Property names are ordinal-sorted, strings are NFC-normalized,
/// numbers use one fixed representation, dates are UTC ISO-8601, arrays keep business order.
/// Changing any of these rules requires a new <see cref="Version"/>.
/// </summary>
public static class CanonicalJson
{
    public const string Version = "manualstudio.canonical-json.v1";
    private static readonly byte[] Prefix = Encoding.UTF8.GetBytes(Version + "\n");

    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = null,
        DictionaryKeyPolicy = null,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(), new UtcDateTimeConverter(), new UtcDateTimeOffsetConverter() },
    };

    public static string Serialize(object? value) =>
        Encoding.UTF8.GetString(ToUtf8(JsonSerializer.SerializeToElement(value, SerializerOptions)));

    /// <summary>Canonical bytes of an already parsed JSON value. Duplicate object keys are rejected.</summary>
    public static byte[] ToUtf8(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
               {
                   Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                   Indented = false,
               }))
        {
            Write(writer, element);
        }
        return stream.ToArray();
    }

    public static byte[] ToUtf8FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ToUtf8(doc.RootElement);
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var properties = element.EnumerateObject().ToList();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in properties)
                    if (!names.Add(Normalize(p.Name)))
                        throw new JsonException($"规范化后出现重复的 JSON 属性：{p.Name}");
                writer.WriteStartObject();
                foreach (var p in properties.OrderBy(p => Normalize(p.Name), StringComparer.Ordinal))
                {
                    writer.WritePropertyName(Normalize(p.Name));
                    Write(writer, p.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    Write(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(Normalize(element.GetString() ?? ""));
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(CanonicalNumber(element.GetRawText()));
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                throw new JsonException($"不支持的 JSON 值类型：{element.ValueKind}");
        }
    }

    private static string CanonicalNumber(string raw)
    {
        if (decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return d.ToString("G29", CultureInfo.InvariantCulture);
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) &&
            double.IsFinite(f))
            return f.ToString("R", CultureInfo.InvariantCulture);
        throw new JsonException($"无法规范化的数字：{raw}");
    }

    /// <summary>NFC keeps composed/decomposed text equal without dropping spaces, case or direction marks.</summary>
    public static string Normalize(string value) => value.Normalize(NormalizationForm.FormC);

    public static byte[] HashBytes(byte[] canonicalUtf8)
    {
        using var sha = SHA256.Create();
        var buffer = new byte[Prefix.Length + canonicalUtf8.Length];
        Prefix.CopyTo(buffer, 0);
        canonicalUtf8.CopyTo(buffer, Prefix.Length);
        return sha.ComputeHash(buffer);
    }

    public static string Hash(object? value) => Hex(HashBytes(ToUtf8(JsonSerializer.SerializeToElement(value, SerializerOptions))));

    public static string HashJson(string json) => Hex(HashBytes(ToUtf8FromJson(json)));

    public static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}

public static class ByteHash
{
    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Sha256Hex(stream);
    }

    public static string Sha256Hex(Stream stream)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    public static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

internal sealed class UtcDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetDateTime().ToUniversalTime();

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
        writer.WriteStringValue(utc.ToString("O", CultureInfo.InvariantCulture));
    }
}

internal sealed class UtcDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetDateTimeOffset().ToUniversalTime();

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
}
