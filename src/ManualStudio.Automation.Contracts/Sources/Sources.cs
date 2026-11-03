namespace ManualStudio.Automation.Contracts.Sources;

public enum SourcePrivacyClass
{
    Normal,
    Restricted,
    SecretNeverSend,
}

public enum ParsedBlockKind
{
    Paragraph,
    Table,
    ImageAnchor,
    GroupHeading,
    NavigationLine,
    MissingLabel,
    Other,
}

public enum FactKind
{
    ModelCode,
    Specification,
    PowerSupply,
    AirPressure,
    BomItem,
    Alarm,
    PlcComment,
    HmiLabel,
    Maintenance,
    Other,
}

public enum SemanticRole
{
    Unknown,
    MainsSupply,
    ControlSupply,
    DisplayValue,
    TargetModel,
    BaseModel,
    MaintenanceInterval,
    Other,
}

public enum VerificationState
{
    Unverified,
    SourceSupported,
    AiInferred,
    HumanVerified,
    Conflicting,
    Rejected,
}

/// <summary>Zero-based physical locator. Page numbers are only present after a renderer verified them.</summary>
public sealed record SourceLocator(
    Guid SourceRevisionId,
    string PartUri,
    int? BodyBlockIndex = null,
    int? ParagraphIndex = null,
    int? TableIndex = null,
    int? RowIndex = null,
    int? CellIndex = null,
    string? RelationshipId = null,
    string? ImagePartUri = null,
    string? ImageHash = null,
    int? ImageOccurrenceOrdinal = null,
    string? RawTextHash = null,
    int? VerifiedPageNumber = null);

public sealed record ParsedBlock(
    int Index,
    ParsedBlockKind Kind,
    string Text,
    SourceLocator Locator,
    IReadOnlyList<string>? TableHeader = null,
    IReadOnlyList<IReadOnlyList<string>>? TableRows = null,
    string? StyleName = null,
    string? GroupHeading = null);

public sealed record ImageOccurrence(
    string RelationshipId,
    string ImagePartUri,
    string ImageHash,
    int OccurrenceOrdinal,
    SourceLocator Locator,
    string MediaType,
    long ByteLength);

public sealed record ParsedArtifact(
    Guid SourceRevisionId,
    string ParserVersion,
    IReadOnlyList<ParsedBlock> Blocks,
    IReadOnlyList<ImageOccurrence> Images,
    IReadOnlyList<string> Warnings,
    bool StructureComplete);

public sealed record EvidenceItem(
    Guid Id,
    Guid? SourceRevisionId,
    SourceLocator? Locator,
    string? RawTextHash,
    string? Excerpt,
    Guid? ImageOccurrenceId,
    string? OcrBox,
    string ExtractionMethod,
    string ExtractionVersion,
    FactKind FactKind,
    string? ValueJson,
    string? Unit,
    SemanticRole SemanticRole,
    VerificationState Verification,
    DateTime CreatedAtUtc,
    SourcePrivacyClass Privacy = SourcePrivacyClass.Normal);

public sealed record TypedClaim(
    string Field,
    string? Value,
    string? Unit,
    SemanticRole SemanticRole,
    string ScopeJson,
    IReadOnlyList<Guid> SourceEvidenceIds,
    string Method,
    string? UnresolvedReason)
{
    public bool IsSupported => SourceEvidenceIds.Count > 0 && Value is not null;
}

public sealed record EvidenceQuery(
    IReadOnlyList<Guid> AllowedSourceRevisionIds,
    IReadOnlyList<FactKind> FactKinds,
    string? MachineScopeJson,
    string? Mechanism,
    string? Language,
    IReadOnlyList<string> Keywords,
    string? SemanticQuery,
    int MaxItems,
    bool ExcludeRestricted = true);

public sealed record EvidencePacket(
    IReadOnlyList<EvidenceItem> Items,
    string ManifestHash,
    IReadOnlyList<FactKind> AvailableCoverage,
    IReadOnlyList<EvidenceOmission> OmittedItems,
    IReadOnlyList<string> ConflictRefs,
    string RetrieverVersion,
    bool Unavailable = false,
    string? UnavailableReason = null,
    IReadOnlyList<string>? Notes = null);

public sealed record EvidenceOmission(Guid? EvidenceId, string Reason);

public sealed record SourceChunk(
    string ChunkId,
    int Ordinal,
    string Text,
    IReadOnlyList<SourceLocator> Locators,
    IReadOnlyList<Guid> EvidenceIds,
    bool Oversized,
    IReadOnlyList<string> Notes);

public sealed record ChunkedDocument(
    Guid SourceRevisionId,
    IReadOnlyList<SourceChunk> Chunks,
    CoverageLedger Coverage,
    string PolicyVersion);

public sealed record CoverageLedger(
    IReadOnlyList<string> Used,
    IReadOnlyList<string> Omitted,
    IReadOnlyList<string> Conflicting,
    IReadOnlyList<string> Unsupported)
{
    public bool IsComplete => Omitted.Count == 0 && Unsupported.Count == 0;
}

public sealed record ChunkPolicy(
    int MaxCharacters,
    int MaxTableRowsPerChunk,
    int MaxChunks,
    bool SplitOnLogicalRows,
    bool CarryTableHeader)
{
    public static ChunkPolicy Default { get; } = new(12_000, 200, 500, true, true);
}

public sealed record DocumentSendPolicy(
    IReadOnlyList<string> AllowedEndpointHosts,
    IReadOnlyList<SourcePrivacyClass> AllowedPrivacyClasses,
    bool AllowImages,
    bool AllowRestricted
)
{
    public static DocumentSendPolicy LocalOnly { get; } = new([], [SourcePrivacyClass.Normal], false, false);

    public bool CanSend(SourcePrivacyClass privacy, bool containsImage)
    {
        if (privacy == SourcePrivacyClass.SecretNeverSend) return false;
        if (privacy == SourcePrivacyClass.Restricted && !AllowRestricted) return false;
        if (!AllowedPrivacyClasses.Contains(privacy)) return false;
        return !containsImage || AllowImages;
    }
}
