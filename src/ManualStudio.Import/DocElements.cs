namespace ManualStudio.Import;

/// <summary>A source document reduced to a flat stream of paragraphs, tables and pictures in reading order.</summary>
public abstract record DocElement;

/// <param name="HeadingLevel">1-based outline level from the paragraph style, or null for body text.</param>
/// <param name="IsToc">Paragraph belongs to a table of contents.</param>
public sealed record DocParagraph(string Text, int? HeadingLevel = null, bool IsListItem = false, bool IsToc = false) : DocElement;

public sealed record DocTable(IReadOnlyList<IReadOnlyList<string>> Rows) : DocElement;

/// <param name="Extension">File extension including the dot, e.g. ".png".</param>
public sealed record DocImage(byte[] Data, string Extension) : DocElement;
