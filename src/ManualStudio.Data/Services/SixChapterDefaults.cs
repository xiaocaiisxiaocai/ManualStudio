using ManualStudio.Core.Model;

namespace ManualStudio.Data.Services;

/// <summary>
/// The builtin modules every six-chapter manual starts from (chapters 1 and 5). They are used to build new manuals and
/// are protected in the library: their text may change, but they cannot be deleted or moved out of builtin scope.
/// </summary>
public static class SixChapterDefaults
{
    public static IReadOnlyList<string> SafetyKeys { get; } = ["safety.basic", "safety.system", "safety.touchscreen"];
    public const string SpecKey = "spec.basic";
    public static IReadOnlyList<string> MaintenanceKeys { get; } = ["maintenance.general"];

    public static bool IsDefault(Module module) => module.Scope == ModuleScope.Builtin
        && (SafetyKeys.Contains(module.Key) || module.Key == SpecKey || MaintenanceKeys.Contains(module.Key));
}
