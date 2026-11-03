namespace ManualStudio.Data.Knowledge;

// Candidate rows are review staging, never published knowledge. Candidate decisions are append-only.

public sealed class KnowledgeImportRunRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SourceArtifactId { get; set; }
    public Guid SourceRevisionId { get; set; }
    public string SourceHash { get; set; } = "";
    public string ParserVersion { get; set; } = "";
    public string Status { get; set; } = "ReviewReady";
    public int CandidateCount { get; set; }
    public int GroupCount { get; set; }
    public bool ReusedExisting { get; set; }
    public string WarningsJson { get; set; } = "[]";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class KnowledgeCandidateGroupRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string GroupKind { get; set; } = "label";
    public string LabelKey { get; set; } = "";
    public string Classification { get; set; } = "";
    public string RiskCodesJson { get; set; } = "[]";
    public string? SuggestedTemplateJson { get; set; }
    public int GroupVersion { get; set; } = 1;
    public bool HasBlockingConflict { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class KnowledgeCandidateRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid GroupId { get; set; }
    public Guid ImportRunId { get; set; }
    public string Fingerprint { get; set; } = "";
    public string RawLabel { get; set; } = "";
    public string LabelKey { get; set; } = "";
    public string Description { get; set; } = "";
    public string DescriptionKey { get; set; } = "";
    public string ContextKey { get; set; } = "";
    public string ContextJson { get; set; } = "{}";
    public string? GroupHeading { get; set; }
    public string? ScreenTitle { get; set; }
    public string Classification { get; set; } = "";
    public string ElementKind { get; set; } = "Button";
    public string Origin { get; set; } = "RuleParsed";
    public string Status { get; set; } = "ReviewReady";
    public int CandidateVersion { get; set; } = 1;
    public string PrimaryLocatorJson { get; set; } = "{}";
    public string LocationsJson { get; set; } = "[]";
    public string RiskCodesJson { get; set; } = "[]";
    public string? TemplateProposalJson { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class KnowledgeCandidateDecisionRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CandidateGroupId { get; set; }
    public Guid? CandidateId { get; set; }
    public int ExpectedCandidateVersion { get; set; }
    public string Action { get; set; } = "";
    public string? ApprovedValue { get; set; }
    public string? ApprovedPayloadHash { get; set; }
    public string? ScopeJson { get; set; }
    public string? Reason { get; set; }
    public string? EvidenceManifestHash { get; set; }
    public string ActorIdentity { get; set; } = "";
    public string ActorDisplayName { get; set; } = "";
    public string Origin { get; set; } = "UserReview";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

// Published knowledge authority. Revisions and approvals are append-only; only release/channel heads carry RowVersion.

public sealed class KnowledgeEntryRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Kind { get; set; } = "Label";
    public int? LegacyLabelEntryId { get; set; }
    public int? LegacyPatternId { get; set; }
    public DateTime? ArchivedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class KnowledgeEntryRevisionRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EntryId { get; set; }
    public int RevisionNo { get; set; }
    public string RawLabel { get; set; } = "";
    public string LabelKey { get; set; } = "";
    public string AliasesJson { get; set; } = "[]";
    public string Description { get; set; } = "";
    public string ElementKind { get; set; } = "Button";
    public string Language { get; set; } = "zh-TW";
    public string ScopeOwnerKey { get; set; } = "builtin";
    public string? ContextRuleJson { get; set; }
    public string? ParametersJson { get; set; }
    public string Origin { get; set; } = "Migration";
    public string VerificationState { get; set; } = "UnreviewedLegacy";
    public string ContentHash { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class KnowledgeEvidenceBindingRow
{
    public Guid EntryRevisionId { get; set; }
    public Guid EvidenceId { get; set; }
    public string Role { get; set; } = "Source";
    public Guid? KnowledgeCandidateDecisionId { get; set; }
}

public sealed class KnowledgeReleaseRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Version { get; set; }
    public Guid? ParentReleaseId { get; set; }
    public string ManifestHash { get; set; } = "";
    public string Status { get; set; } = "Published";
    public Guid? ApprovalId { get; set; }
    public string? PublishedBy { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int RowVersion { get; set; }
}

public sealed class KnowledgeReleaseEntryRow
{
    public Guid ReleaseId { get; set; }
    public Guid EntryId { get; set; }
    public Guid EntryRevisionId { get; set; }
}

public sealed class KnowledgeChannelRow
{
    public string Name { get; set; } = "default";
    public Guid? ActiveReleaseId { get; set; }
    public int RowVersion { get; set; }
}

public sealed class KnowledgeReleasePreviewRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ExpectedActiveReleaseId { get; set; }
    public string CandidateDecisionManifestBlobHash { get; set; } = "";
    public string CandidateDecisionManifestHash { get; set; } = "";
    public string ProposedReleaseManifestBlobHash { get; set; } = "";
    public string ProposedReleaseManifestHash { get; set; } = "";
    public string PreviewHash { get; set; } = "";
    public string Status { get; set; } = "Prepared";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int RowVersion { get; set; }
}

public sealed class KnowledgeReleaseApprovalRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PreviewId { get; set; }
    public string PreviewHash { get; set; } = "";
    public string DecisionManifestHash { get; set; } = "";
    public Guid? ExpectedActiveReleaseId { get; set; }
    public string ActorIdentity { get; set; } = "";
    public string Origin { get; set; } = "UserReview";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class KnowledgeApprovalRevocationRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ApprovalId { get; set; }
    public string ActorIdentity { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ElementKnowledgeBindingRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DraftRevisionId { get; set; }
    public Guid NodeKey { get; set; }
    public Guid BlockId { get; set; }
    public Guid ElementId { get; set; }
    public Guid KnowledgeReleaseId { get; set; }
    public Guid? EntryRevisionId { get; set; }
    public string MatchKind { get; set; } = "Exact";
    public string AppliedDescriptionHash { get; set; } = "";
    public string Origin { get; set; } = "ApprovedKnowledge";
    public string ReviewState { get; set; } = "AutoAcceptedForDraft";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
