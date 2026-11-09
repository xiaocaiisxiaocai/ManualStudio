using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ManualStudio.AI;
using ManualStudio.Assembly;
using ManualStudio.Core.Model;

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
        var voltages = new List<(RenderedSection Section, string Text, string Value)>();
        foreach (var section in sections)
        {
            foreach (var text in section.Blocks.SelectMany(b => b.Texts()))
            {
                foreach (Match match in Regex.Matches(text, @"(?<![A-Z0-9])[A-Z]{2,8}[-－]\d{2,6}[A-Z0-9]*(?:\([A-Z]+\))?", RegexOptions.IgnoreCase))
                {
                    if (match.Value.Equals(manual.MachineCode, StringComparison.OrdinalIgnoreCase)) continue;
                    findings.Add(new AiFinding(section.Heading, text,
                        $"出现其他型号 {match.Value}，请核对是否沿用旧内容。", "核实适用机型，料件和配套设备型号可记录为合理差异。", IssueSeverity.Warning, section.NodeId));
                }
                foreach (Match match in Regex.Matches(text, @"(?<!\d)(\d{2,4})\s*V(?![A-Za-z0-9])", RegexOptions.IgnoreCase))
                    voltages.Add((section, text, match.Groups[1].Value));
            }
        }
        var distinct = voltages.Select(v => v.Value).Distinct().ToArray();
        if (distinct.Length > 1)
        {
            var first = voltages[0];
            var other = voltages.First(v => v.Value != first.Value);
            findings.Add(new AiFinding(first.Section.Heading,
                $"{first.Section.Heading}：{first.Text}\n{other.Section.Heading}：{other.Text}",
                $"出现不同电压 {string.Join("/", distinct)}V，请核对回路用途。",
                "主电源和控制回路可使用不同电压，请根据规格分别注明用途。", IssueSeverity.Warning, first.Section.NodeId));
        }
        return findings.DistinctBy(f => (f.NodeId, f.Problem, f.Quote)).ToList();
    }

    public static IReadOnlyList<AiFinding> Locate(RenderedManual manual, IReadOnlyList<AiFinding> proposed)
    {
        var sections = manual.AllSections().ToList();
        var accepted = new List<AiFinding>();
        foreach (var item in proposed)
        {
            var section = sections.FirstOrDefault(s => s.NodeId == item.NodeId)
                ?? sections.FirstOrDefault(s => s.Heading == item.Section);
            if (section is null || string.IsNullOrWhiteSpace(item.Quote)) continue;
            if (!section.Blocks.SelectMany(b => b.Texts()).Any(t => t.Contains(item.Quote, StringComparison.Ordinal))) continue;
            accepted.Add(item with { NodeId = section.NodeId, Section = section.Heading });
        }
        return accepted.DistinctBy(f => (f.NodeId, f.Quote, f.Problem)).ToList();
    }
}
