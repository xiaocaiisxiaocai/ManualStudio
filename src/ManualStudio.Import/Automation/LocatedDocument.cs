namespace ManualStudio.Import.Automation;

/// <summary>Zero-based physical locations for evidence. Page numbers are only set after real rendering.</summary>
public sealed record LocatedLocator(
    string PartUri,
    int BodyBlockIndex,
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

public enum LocatedBlockKind
{
    Paragraph,
    Table,
    ImageAnchor,
    GroupHeading,
    NavigationLine,
    MissingLabel,
    Other,
}

public sealed record LocatedBlock(
    int Index,
    LocatedBlockKind Kind,
    string Text,
    LocatedLocator Locator,
    IReadOnlyList<string>? TableHeader = null,
    IReadOnlyList<IReadOnlyList<string>>? TableRows = null,
    string? StyleName = null,
    int? HeadingLevel = null,
    string? GroupHeading = null,
    /// <summary>One locator per cell (row-major), so table text can be traced to a cell instead of the whole table.</summary>
    IReadOnlyList<LocatedLocator>? CellLocators = null);

public sealed record LocatedImage(
    string RelationshipId,
    string ImagePartUri,
    string ImageHash,
    int OccurrenceOrdinal,
    string MediaType,
    long ByteLength,
    LocatedLocator Locator);

public sealed record LocatedDocument(
    IReadOnlyList<LocatedBlock> Blocks,
    IReadOnlyList<LocatedImage> Images,
    IReadOnlyList<string> Warnings,
    bool StructureComplete,
    string ParserVersion);
