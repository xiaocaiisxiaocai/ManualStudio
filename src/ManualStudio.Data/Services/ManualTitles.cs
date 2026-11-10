using ManualStudio.Assembly;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;

namespace ManualStudio.Data.Services;

public static class ManualTitles
{
    /// <summary>
    /// Printed on the cover of a zh-TW manual. A machine name typed in Simplified is converted with the same OpenCC
    /// conversion as the rest of the manual text.
    /// </summary>
    public static string Default(Machine machine) =>
        string.Join(" ", new[] { LegacyTitleUpgrade.Convert(machine.Name.Trim()), machine.Code.Trim(), "操作說明書" }
            .Where(part => part.Length > 0));

    public static string Resolve(Manual manual, MachineLineage lineage, IReadOnlyDictionary<string, string> globals)
    {
        var values = ManualRenderer.BuildVariables(manual, lineage, new RenderOptions { GlobalVariables = globals });
        return InlineText.Resolve(manual.Title, key => values.GetValueOrDefault(key));
    }
}
