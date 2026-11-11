using System.Text.Json;
using System.Text.Json.Nodes;
using ManualStudio.Assembly;
using ManualStudio.Core.Json;

namespace ManualStudio.Data.Services;

/// <summary>
/// Release snapshot JSON. Snapshots written while translation existed may also carry <c>screenLabels</c> (translated
/// screen names); they stay readable and that field is ignored.
/// </summary>
internal static class ManualSnapshotContent
{
    public static string Serialize(RenderedManual manual)
    {
        var root = JsonSerializer.SerializeToNode(manual, ManualJson.Options)!.AsObject();
        root["snapshotFormat"] = 2;
        return root.ToJsonString(ManualJson.Options);
    }

    public static RenderedManual Deserialize(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("snapshotFormat", out var format) && format.GetInt32() != 2)
            throw new InvalidDataException("這份發行記錄使用了不支援的格式，請升級軟體後再試。");
        return ManualJson.Deserialize<RenderedManual>(json);
    }
}
