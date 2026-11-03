namespace ManualStudio.Core.Text;

public enum VariableSource
{
    /// <summary>Computed from the manual or machine record; cannot be edited as a variable.</summary>
    Builtin,

    /// <summary>Set per machine (inherited from base machines).</summary>
    Machine,

    /// <summary>Set once for the company in settings.</summary>
    Global,
}

public sealed record VariableDefinition(string Key, string Description, VariableSource Source);

/// <summary>Well-known placeholders. Machines and settings may define additional keys freely.</summary>
public static class VariableCatalog
{
    public const string Model = "型號";
    public const string MachineName = "機型名稱";
    public const string Series = "系列";
    public const string ManualNo = "手冊編號";
    public const string ManualVersion = "手冊版本";
    public const string ManualTitle = "手冊名稱";
    public const string Date = "日期";

    public static IReadOnlyList<VariableDefinition> All { get; } =
    [
        new(Model, "機型代碼（取自機型資料）", VariableSource.Builtin),
        new(MachineName, "機型名稱（取自機型資料）", VariableSource.Builtin),
        new(Series, "產品系列", VariableSource.Builtin),
        new(ManualNo, "手冊編號", VariableSource.Builtin),
        new(ManualVersion, "手冊版本", VariableSource.Builtin),
        new(ManualTitle, "手冊名稱", VariableSource.Builtin),
        new(Date, "匯出日期", VariableSource.Builtin),
        new("電源", "供電電源規格", VariableSource.Machine),
        new("氣壓", "壓縮空氣壓力", VariableSource.Machine),
        new("PLC型號", "PLC 型號", VariableSource.Machine),
        new("HMI型號", "人機介面型號", VariableSource.Machine),
        new("伺服型號", "伺服系統型號", VariableSource.Machine),
        new("外形尺寸", "設備外形尺寸", VariableSource.Machine),
        new("重量", "設備重量", VariableSource.Machine),
        new("公司名稱", "公司名稱", VariableSource.Global),
        new("公司電話", "公司電話", VariableSource.Global),
        new("公司傳真", "公司傳真", VariableSource.Global),
        new("公司地址", "公司地址", VariableSource.Global),
        new("公司郵箱", "公司電子郵件", VariableSource.Global),
    ];

    public static IEnumerable<VariableDefinition> OfSource(VariableSource source) => All.Where(v => v.Source == source);
}
