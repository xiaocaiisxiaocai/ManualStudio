using ManualStudio.Core.Model;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop;

/// <summary>User-facing names for enum values (UI is Simplified Chinese; manual content is zh-TW).</summary>
public static class Labels
{
    public static string Of(ModuleType type) => type switch
    {
        ModuleType.Text => "文本",
        ModuleType.Screen => "画面",
        ModuleType.FaultTable => "故障表",
        ModuleType.SignalLight => "三色灯",
        ModuleType.Maintenance => "保养",
        ModuleType.Spec => "规格",
        ModuleType.Bom => "BOM",
        ModuleType.Image => "图片",
        ModuleType.VendorDoc => "供应商资料",
        ModuleType.Glossary => "术语表",
        _ => type.ToString(),
    };

    public static string Of(ModuleScope scope) => scope switch
    {
        ModuleScope.Builtin => "内建",
        ModuleScope.Series => "系列",
        ModuleScope.Machine => "机型",
        _ => scope.ToString(),
    };

    public static string Of(NoticeLevel level) => level switch
    {
        NoticeLevel.Note => "说明",
        NoticeLevel.Caution => "注意",
        NoticeLevel.Warning => "警告",
        NoticeLevel.Danger => "危险",
        _ => level.ToString(),
    };

    public static string Of(ElementKind kind) => kind switch
    {
        ElementKind.Button => "按键",
        ElementKind.Lamp => "指示灯",
        ElementKind.Display => "显示",
        ElementKind.Input => "输入",
        ElementKind.Navigation => "画面切换",
        ElementKind.Toggle => "开关",
        _ => "其他",
    };

    public static string Of(IssueSeverity severity) => severity switch
    {
        IssueSeverity.Error => "错误",
        IssueSeverity.Warning => "警告",
        _ => "提示",
    };

    public static string Of(DocumentKind kind) => kind switch
    {
        DocumentKind.Spec => "技术规格书",
        DocumentKind.Timing => "时序图 / 流程图",
        DocumentKind.PlcComments => "PLC 注释",
        DocumentKind.Alarms => "HMI 报警列表",
        DocumentKind.HmiParts => "HMI 部品/地址表",
        _ => "其他资料",
    };

    public static IReadOnlyList<Choice> DocumentKinds { get; } =
        Enum.GetValues<DocumentKind>().Select(k => new Choice(Of(k), k)).ToList();

    public static IReadOnlyList<Choice> ModuleTypes { get; } =
        Enum.GetValues<ModuleType>().Select(t => new Choice(Of(t), t)).ToList();

    public static IReadOnlyList<Choice> AllModuleTypes { get; } =
        [new Choice("全部类型", ""), .. ModuleTypes];

    public static IReadOnlyList<Choice> Scopes { get; } =
        Enum.GetValues<ModuleScope>().Select(s => new Choice(Of(s), s)).ToList();

    public static IReadOnlyList<Choice> AllScopes { get; } =
        [new Choice("全部范围", ""), .. Scopes];

    public static IReadOnlyList<Choice> NoticeLevels { get; } =
        Enum.GetValues<NoticeLevel>().Select(l => new Choice(Of(l), l)).ToList();

    public static IReadOnlyList<Choice> ElementKinds { get; } =
        Enum.GetValues<ElementKind>().Select(k => new Choice(Of(k), k)).ToList();
}
