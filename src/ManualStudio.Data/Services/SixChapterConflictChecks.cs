using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ManualStudio.AI;
using ManualStudio.Assembly;
using ManualStudio.Core.Model;
using ManualStudio.Import;

namespace ManualStudio.Data.Services;

public static class SixChapterConflictChecks
{
    public static string Fingerprint(RenderedManual manual) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manual))));

    public static IReadOnlyList<AiFinding> Check(RenderedManual manual)
    {
        var sections = manual.AllSections().Where(s => s.ModuleType != ModuleType.Bom).ToList();
        var findings = new List<AiFinding>();
        foreach (var root in manual.Sections.Where(s => !s.SelfAndDescendants().Any(c => c.Blocks.Count > 0)))
            findings.Add(new AiFinding(root.Heading, "", "章节尚无内容，请选择适用模块或上传资料。", "在当前章节补齐内容。", IssueSeverity.Error, root.NodeId));
        var voltages = new List<(RenderedSection Section, string Key, string Value)>();
        var pressures = new List<(RenderedSection Section, string Key, string Value)>();
        foreach (var section in sections)
        {
            var ownModelKey = VariableDetector.KeyOf(VariableDetector.Kind.Model, manual.MachineCode);
            foreach (var text in section.Blocks.SelectMany(b => b.Texts()))
            {
                foreach (var modelCode in VariableDetector.FindValues(VariableDetector.Kind.Model, text))
                {
                    if (string.Equals(VariableDetector.KeyOf(VariableDetector.Kind.Model, modelCode), ownModelKey, StringComparison.OrdinalIgnoreCase))
                        continue;
                    findings.Add(new AiFinding(section.EffectiveHeading, text,
                        $"出现其他型号 {modelCode}，请核对是否沿用旧内容。", "核实适用机型，料件和配套设备型号可记录为合理差异。", IssueSeverity.Warning, section.NodeId));
                }
                // Supply voltages only, as at import: DC and 24V control circuits are not a second supply.
                foreach (var value in VariableDetector.FindValues(VariableDetector.Kind.Power, text))
                    voltages.Add((section, VariableDetector.KeyOf(VariableDetector.Kind.Power, value), value));
                foreach (var value in VariableDetector.FindValues(VariableDetector.Kind.Air, text))
                    pressures.Add((section, VariableDetector.KeyOf(VariableDetector.Kind.Air, value), value));
            }
        }
        AddConflict(findings, voltages, "出现不同电压", "点「统一」选定本机型的电源规格，并一次改完。");
        AddConflict(findings, pressures, "出现不同气压", "点「统一」选定本机型的气压值，并一次改完。");
        return findings.DistinctBy(f => (f.NodeId, f.Problem, f.Quote)).ToList();
    }

    /// <summary>One finding listing every place of every spelling, so a conflict can be fixed in one go.</summary>
    private static void AddConflict(List<AiFinding> findings, List<(RenderedSection Section, string Key, string Value)> found,
        string problem, string suggestion)
    {
        var groups = found.GroupBy(v => v.Key).ToList();
        if (groups.Count < 2)
            return;
        var quote = string.Join("\n", groups.Select(g =>
            $"{g.First().Value}（{g.Count()} 处）：{string.Join("、", g.Select(v => v.Section.EffectiveHeading).Distinct())}"));
        findings.Add(new AiFinding(found[0].Section.EffectiveHeading, quote,
            $"{problem} {string.Join("/", groups.Select(g => g.First().Value))}，请核对用途。", suggestion, IssueSeverity.Warning, found[0].Section.NodeId));
    }

    public static IReadOnlyList<AiFinding> Locate(RenderedManual manual, IReadOnlyList<AiFinding> proposed)
    {
        var sections = manual.AllSections().Where(s => s.ModuleType != ModuleType.Bom && s.Blocks.Count > 0).ToList();
        var accepted = new List<AiFinding>();
        foreach (var item in proposed)
        {
            var section = sections.FirstOrDefault(s => s.NodeId == item.NodeId)
                ?? sections.FirstOrDefault(s => s.Heading == item.Section || s.EffectiveHeading == item.Section);
            if (section is null || string.IsNullOrWhiteSpace(item.Quote)) continue;
            if (!ManualText.ContainsQuote(section.Blocks, item.Quote)) continue;
            accepted.Add(item with { NodeId = section.NodeId, Section = section.EffectiveHeading });
        }
        return accepted.DistinctBy(f => (f.NodeId, f.Quote, f.Problem)).ToList();
    }
}
