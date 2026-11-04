using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Identity;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;

namespace ManualStudio.Automation.Contracts.Drafts;

public enum ChangeOperationKind
{
    MapModel,
    SetProfileFact,
    AddChapter,
    MoveNode,
    RemoveNode,
    UseLibraryModule,
    CreateLocalModule,
    ReplaceBlock,
    FillElementDescription,
    BindElementKnowledge,
    AddTranslation,
    ResolveIssue,
}

public enum ChangeOrigin
{
    Rule,
    ApprovedKnowledge,
    Ai,
    Approximate,
    Human,
    UserVerifiedFact,
}

public enum ReviewRequirement
{
    AutoAcceptedForDraft,
    NeedsReview,
    Blocking,
}

public enum OperationReviewStatus
{
    Proposed,
    AutoAcceptedForDraft,
    NeedsReview,
    Accepted,
    AcceptedEdited,
    Rejected,
    Stale,
    Applied,
}

public static class RiskCodes
{
    public const string OppositeAction = "opposite-action";
    public const string DirectionUnverified = "direction-unverified";
    public const string NumericUnitChanged = "numeric-unit-changed";
    public const string LiteralChanged = "literal-changed";
    public const string MissingEvidence = "missing-evidence";
    public const string VoltageAmbiguity = "voltage-ambiguity";
    public const string SameLabelVariant = "same-label-variant";
    public const string ManualContentProtected = "manual-content-protected";
    public const string SafetySection = "safety-section";
    public const string StaleDependency = "stale-dependency";
}

public sealed record DraftModuleContent(
    string Key,
    string Title,
    ModuleType Type,
    IReadOnlyList<Block> Blocks,
    Condition? Condition = null,
    int? LibraryModuleId = null,
    int? LibraryVersion = null,
    string? BaseContentHash = null);

/// <summary>
/// One task-fixed source text for drafting. The runtime reads these from the task's own source revisions, so a model is
/// never limited to whatever happens to be attached to the machine page.
/// </summary>
public sealed record DraftSourceDocument(string Name, string Kind, string Text);

/// <summary>
/// Everything a drafting call must know: the task evidence, the exact chapter, and the module key used for the safety
/// check. Passing only machineId/type made the model draft the wrong chapter from old machine documents.
/// </summary>
public sealed record DraftModuleRequest(
    int MachineId,
    ModuleType Type,
    string Title,
    string? ModuleKey,
    IReadOnlyList<Block> CurrentBlocks,
    IReadOnlyList<DraftSourceDocument> Sources,
    string? Instruction = null);

/// <summary>Immutable, self-contained manual draft. NodeKey, not ManualNode.Id, is the identity.</summary>
public sealed record DraftNodeDto(
    Guid NodeKey,
    NodeKind Kind,
    string? Title,
    bool Numbered,
    int SortOrder,
    Condition? Condition,
    string? ModuleKey,
    int? SourceModuleId,
    int? PinnedVersion,
    NodeMode Mode,
    DraftModuleContent? Content,
    IReadOnlyList<DraftNodeDto> Children);

public sealed record DraftDocument(
    int TargetMachineId,
    string Title,
    string ManualNo,
    string Version,
    int? TemplateId,
    IReadOnlyList<string> Languages,
    IReadOnlyList<DraftNodeDto> Roots,
    IReadOnlyDictionary<string, string> Variables,
    string? MachineProfileJson,
    Guid? KnowledgeReleaseId,
    int? BaseManualId,
    NodeIdentityMap? BaseIdentity);

public sealed record DraftRevisionDto(
    Guid Id,
    Guid DraftId,
    int RevisionNo,
    int? BaseManualId,
    string? BaseManualHash,
    string InputSnapshotHash,
    string SourceSetHash,
    Guid? KnowledgeReleaseId,
    string? MachineProfileJson,
    string DraftTreeBlobHash,
    string? TranslationSnapshotHash,
    string ChangeSetHash,
    string ContentHash,
    Guid CreatedByRunId,
    DateTime CreatedAtUtc,
    DraftDocument Document,
    IReadOnlyList<ChangeOperationDto> Changes,
    IReadOnlyList<ValidationIssue> Issues);

public sealed record DraftRevisionRef(Guid DraftId, Guid RevisionId, int RevisionNo, string ContentHash, string ChangeSetHash);

public sealed record ChangeOperationDto(
    Guid OperationId,
    ChangeOperationKind Kind,
    string TargetKeyJson,
    string? BeforeHash,
    string AfterPayloadJson,
    IReadOnlyList<Guid> EvidenceIds,
    ChangeOrigin Origin,
    ReviewRequirement ReviewRequirement,
    IReadOnlyList<string> RiskCodes,
    OperationReviewStatus Status,
    string? Title = null,
    string? BeforePreview = null,
    string? AfterPreview = null);

/// <summary>Typed payloads; each operation kind is validated, never applied as generic JSON Patch.</summary>
public sealed record ModelMappingPayload(string SourceModel, string TargetModel, string EvidenceJson, string? Note);
public sealed record ProfileFactPayload(string Field, string? Value, string? Unit, SemanticRole Role, string ScopeJson, bool HumanVerified);
public sealed record ChapterPayload(string Title, bool Numbered, string? ParentNodeKey);
public sealed record MoveNodePayload(Guid TargetNodeKey, string? NewParentNodeKey, int NewIndex);
public sealed record UseLibraryModulePayload(string ModuleKey, int ModuleId, int PinnedVersion, string? ParentNodeKey, int? Index);
public sealed record LocalModulePayload(DraftModuleContent Content, string? ParentNodeKey, int? Index);
public sealed record ReplaceBlockPayload(Guid NodeKey, Guid BlockId, Block After);
public sealed record ElementDescriptionPayload(Guid NodeKey, Guid BlockId, Guid ElementId, string Description,
    Guid? EntryRevisionId, Guid? KnowledgeReleaseId, string MatchKind, ReviewRequirement Requirement);
public sealed record TranslationPayload(Guid NodeKey, string Language, string SourceText, string Translation, bool Reviewed);
public sealed record ResolveIssuePayload(string IssueCode, string ResolutionJson);

public sealed record ProposalEnvelope(
    int SchemaVersion,
    string InputManifestHash,
    string Stage,
    string PayloadJson,
    string OutputHash,
    Guid ProviderProfileId,
    string PromptVersion,
    IReadOnlyList<string> ToolVersions);

public sealed record ValidationIssue(
    string Code,
    string Severity,
    string Message,
    Guid? NodeKey = null,
    Guid? BlockId = null,
    Guid? ElementId = null,
    Guid? EvidenceId = null,
    bool Blocking = false,
    string? DetailsJson = null);

public sealed record ValidationReport(
    Guid DraftRevisionId,
    string PolicyVersion,
    IReadOnlyList<ValidationIssue> Issues,
    DateTime CreatedAtUtc,
    bool VisualQaAvailable = false,
    string? VisualQaNote = null)
{
    public bool HasBlocking => Issues.Any(i => i.Blocking || i.Severity == "Error");
}

public sealed record RenderedDocumentSet(
    Guid DraftRevisionId,
    string Language,
    string DocxPath,
    string DocxHash,
    long ByteLength,
    IReadOnlyList<ValidationIssue> Issues);

/// <summary>Explicit model usage record; missing usage is never reported as zero-cost.</summary>
public sealed record ModelUsage(long? InputTokens, long? OutputTokens, int Requests, bool UsageUnknown);

public sealed record DraftKnowledgeBinding(
    Guid NodeKey,
    Guid BlockId,
    Guid ElementId,
    Guid KnowledgeReleaseId,
    Guid? EntryRevisionId,
    string MatchKind,
    string AppliedDescriptionHash,
    ChangeOrigin Origin,
    OperationReviewStatus ReviewState);

public sealed record ProfileFact(
    string Field,
    string? Value,
    string? Unit,
    SemanticRole Role,
    string ScopeJson,
    Guid? EvidenceId,
    VerificationState Verification,
    string? UnresolvedReason);

public sealed record ModelMappingFact(string SourceModel, string TargetModel, string EvidenceJson, string? Note);

public sealed record ProfileResolution(
    IReadOnlyList<ProfileFact> Facts,
    IReadOnlyList<ModelMappingFact> Mappings,
    IReadOnlyList<ValidationIssue> Issues,
    string? TargetModel);

public sealed record TranslationSnapshot(
    string Language,
    IReadOnlyDictionary<string, string> ReviewedBySource,
    IReadOnlyList<ValidationIssue> Issues,
    string SnapshotHash);
