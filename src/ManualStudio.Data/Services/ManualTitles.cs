using ManualStudio.Assembly;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;

namespace ManualStudio.Data.Services;

public static class ManualTitles
{
    public static string Default(Machine machine) =>
        string.Join(" ", new[] { machine.Name.Trim(), machine.Code.Trim(), "操作说明书" }.Where(part => part.Length > 0));

    public static string Resolve(Manual manual, MachineLineage lineage, IReadOnlyDictionary<string, string> globals)
    {
        var values = ManualRenderer.BuildVariables(manual, lineage, new RenderOptions { GlobalVariables = globals });
        return InlineText.Resolve(manual.Title, key => values.GetValueOrDefault(key));
    }
}
