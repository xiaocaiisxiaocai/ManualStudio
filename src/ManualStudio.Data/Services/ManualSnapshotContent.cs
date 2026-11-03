using System.Text.Json;
using System.Text.Json.Nodes;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Json;

namespace ManualStudio.Data.Services;

/// <summary>Snapshot-only render data, kept out of reusable modules and their revision JSON.</summary>
internal static class ManualSnapshotContent
{
    public sealed record ScreenLabel(int NodeId, Guid BlockId, Guid ElementId, string Text);

    public static string Serialize(RenderedManual manual)
    {
        var root = JsonSerializer.SerializeToNode(manual, ManualJson.Options)!.AsObject();
        var labels = manual.AllSections().SelectMany(section => section.Blocks.OfType<ScreenBlock>()
            .SelectMany(block => block.Elements.Where(element => element.TranslatedLabel is not null)
                .Select(element => new ScreenLabel(section.NodeId, block.Id, element.Id, element.TranslatedLabel!)))).ToList();
        root["snapshotFormat"] = 2;
        root["screenLabels"] = JsonSerializer.SerializeToNode(labels, ManualJson.Options);
        return root.ToJsonString(ManualJson.Options);
    }

    public static RenderedManual Deserialize(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("snapshotFormat", out var format) && format.GetInt32() != 2)
            throw new InvalidDataException("這份發行記錄使用了不支援的格式，請升級軟體後再試。");
        var manual = ManualJson.Deserialize<RenderedManual>(json);
        // Earlier snapshots remain readable. A missing historical translation cannot be reconstructed faithfully.
        if (!root.TryGetProperty("screenLabels", out var stored))
            return manual;
        var labels = stored.Deserialize<List<ScreenLabel>>(ManualJson.Options) ?? [];
        var byElement = labels.ToDictionary(label => (label.NodeId, label.BlockId, label.ElementId), label => label.Text);
        foreach (var section in manual.AllSections())
            foreach (var block in section.Blocks.OfType<ScreenBlock>())
                foreach (var element in block.Elements)
                    element.TranslatedLabel = byElement.GetValueOrDefault((section.NodeId, block.Id, element.Id));
        return manual;
    }
}
