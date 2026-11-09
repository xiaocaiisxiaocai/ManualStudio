using ManualStudio.Core.Content;
using ManualStudio.Core.Model;

namespace ManualStudio.AI;

/// <summary>Transport metadata from a successful JSON round trip, never the model's generated self-description.</summary>
public sealed record AiConnectionTestResult(string RequestedModel, string? ReportedModel);

/// <summary>What the model knows about the machine; everything it writes must come from this and the documents.</summary>
/// <param name="BaseCode">The machine this one was derived from, when the mechanism lists differ.</param>
/// <param name="AddedMechanisms">Mechanisms this machine has and its base machine does not.</param>
/// <param name="RemovedMechanisms">Mechanisms of the base machine this one does not have; content about them is a copy leftover.</param>
public sealed record MachineContext(
    string Code,
    string Name,
    IReadOnlyList<string> Features,
    IReadOnlyList<string> Mechanisms,
    IReadOnlyDictionary<string, string> Variables,
    string? BaseCode = null,
    IReadOnlyList<string>? AddedMechanisms = null,
    IReadOnlyList<string>? RemovedMechanisms = null);

/// <summary>A reference document as plain text (spec, timing chart OCR, PLC comments, alarm list…).</summary>
public sealed record SourceDocument(string Name, string Kind, string Text);

/// <summary>Generated content for review. Never saved automatically.</summary>
public sealed record DraftResult(IReadOnlyList<Block> Blocks, IReadOnlyList<string> Sources, IReadOnlyList<string> Missing, IReadOnlyList<string> Warnings);

/// <summary>
/// The model's best evidence-based answer for one 【待確認】 text: the person verifies instead of writing.
/// </summary>
public sealed record PendingAnswerSuggestion(string Pending, string Answer, string Basis);

/// <param name="NodeId">Manual node of the section, filled in by the caller when the section title matches.</param>
public sealed record AiFinding(string Section, string Quote, string Problem, string Suggestion, IssueSeverity Severity, int? NodeId = null);

public sealed record LabelDraft(string Label, ElementKind? Kind, string Description);

public sealed record TranslationFinding(int Index, string Problem, string Suggestion);

/// <summary>A section of the manual as plain text for semantic review.</summary>
public sealed record SectionText(string Title, string Text);

public sealed record ElementContext(string Label, string? Group, ElementKind Kind, string Description);

/// <summary>A library module offered to the model for assembly suggestions.</summary>
public sealed record ModuleSummary(string Key, string Title, string Type, string? Condition, bool InManual);

public enum SuggestionKind
{
    /// <summary>A library module the manual should include.</summary>
    Add,

    /// <summary>A section of the manual that does not fit the machine.</summary>
    Remove,

    /// <summary>Content the machine needs that neither the manual nor the library has.</summary>
    Missing,
}

/// <param name="Title">Module title (Add), section heading (Remove) or topic (Missing).</param>
public sealed record AssemblySuggestion(SuggestionKind Kind, string? Key, string Title, string Reason, int? NodeId = null);

public sealed record LabelText(int Id, string Label, string Description);

public sealed record LabelAuditFinding(IReadOnlyList<int> Ids, string Problem, string Suggestion);
