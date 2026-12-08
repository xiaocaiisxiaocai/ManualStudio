namespace ManualStudio.Core.Model;

/// <summary>What kind of content a module holds. Drives filtering, slots and type-specific editors.</summary>
public enum ModuleType
{
    Text,
    Screen,
    FaultTable,
    SignalLight,
    Maintenance,
    Spec,
    Bom,
    Image,
    VendorDoc,
    /// <summary>Legacy value kept only so historical databases deserialize cleanly; the term base was removed.</summary>
    Glossary,
}

/// <summary>
/// Where a module lives. Resolution by key prefers the most specific scope:
/// Machine (and its base machines) &gt; Series &gt; Builtin.
/// </summary>
public enum ModuleScope
{
    Builtin,
    Series,
    Machine,
}

public enum NodeKind
{
    Chapter,
    Module,

    /// <summary>Template-only: expands to every visible module of <see cref="TemplateNode.SlotType"/>.</summary>
    Slot,
}

/// <summary>How a manual node relates to the library module it shows.</summary>
public enum NodeMode
{
    /// <summary>Shows a library module; follows the latest version unless a legacy PinnedVersion is present.</summary>
    Reference,

    /// <summary>Shows a machine-scope copy that still tracks the library module it came from.</summary>
    Override,

    /// <summary>Shows a machine-scope copy detached from any library module.</summary>
    Local,
}

public enum NoticeLevel
{
    Note,
    Caution,
    Warning,
    Danger,
}

public enum ElementKind
{
    Button,
    Lamp,
    Display,
    Input,
    Navigation,
    Toggle,
    Other,
}

public enum IssueSeverity
{
    Info,
    Warning,
    Error,
}
