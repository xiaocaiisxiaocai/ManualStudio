using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using ManualStudio.Import.Word;

namespace ManualStudio.Tests;

/// <summary>Small synthetic streams exercise malicious .doc size claims without allocating the claimed payload.</summary>
public sealed class AuditDocInputBoundsTests
{
    private static (string Text, uint[] Fcs) ReadText(byte[] word, byte[] table, uint characters,
        (int Fc, int Lcb)? position = null)
    {
        var method = typeof(WordBinaryReader).GetMethod("ReadText", BindingFlags.Static | BindingFlags.NonPublic)!;
        try
        {
            return ((string Text, uint[] Fcs))method.Invoke(null,
                [word, table, position ?? (0, table.Length), characters])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static byte[] Pieces(params (uint Characters, uint Offset, bool Compressed)[] pieces)
    {
        var length = 4 + pieces.Length * 12;
        var table = new byte[5 + length];
        table[0] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(1), (uint)length);
        uint cp = 0;
        for (var i = 0; i < pieces.Length; i++)
        {
            cp += pieces[i].Characters;
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(5 + 4 * (i + 1)), cp);
            var fc = pieces[i].Compressed ? pieces[i].Offset * 2 | 0x40000000u : pieces[i].Offset;
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(5 + 4 * (pieces.Length + 1) + 8 * i + 2), fc);
        }
        return table;
    }

    [Theory]
    [InlineData(16_000_001u)]
    [InlineData(2_147_483_647u)]
    [InlineData(uint.MaxValue)]
    public void Oversized_fib_text_claim_is_rejected_before_allocating_or_reading_the_piece_table(uint characters)
    {
        var error = Assert.Throws<IOException>(() => ReadText([], [], characters));
        Assert.Contains("字符上限", error.Message);
        // Budget refusals must not be treated as a recoverable parse failure and sent to LibreOffice instead.
        var recoverable = typeof(WordDocumentReader).GetMethod("IsRecoverableParseFailure",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.False((bool)recoverable.Invoke(null, [error])!);
    }

    [Fact]
    public void A_large_but_in_budget_text_claim_must_be_backed_by_actual_piece_bytes()
    {
        var table = Pieces((16_000_000u, 0u, true));
        Assert.Throws<InvalidDataException>(() => ReadText([65], table, 16_000_000));
    }

    [Fact]
    public void The_piece_table_must_cover_all_declared_main_text()
    {
        Assert.Throws<InvalidDataException>(() => ReadText("abc"u8.ToArray(), Pieces((3u, 0u, true)), 4));
    }

    [Fact]
    public void Descending_piece_positions_are_rejected_instead_of_unsigned_wrapping()
    {
        var table = Pieces((2u, 0u, true), (2u, 0u, true));
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(5 + 8), 1);
        Assert.Throws<InvalidDataException>(() => ReadText("ab"u8.ToArray(), table, 4));
    }

    [Fact]
    public void Unicode_piece_count_is_checked_as_bytes_before_decoding()
    {
        Assert.Throws<InvalidDataException>(() => ReadText([0x41, 0], Pieces((2u, 0u, false)), 2));
    }

    [Theory]
    [InlineData(-1, 4)]
    [InlineData(0, int.MaxValue)]
    [InlineData(int.MaxValue, 1)]
    public void A_forged_clx_range_is_rejected_without_integer_overflow(int offset, int length)
    {
        Assert.Throws<InvalidDataException>(() => ReadText([], [], 0, (offset, length)));
    }

    [Fact]
    public void Truncated_or_forged_piece_table_lengths_are_rejected_before_allocating()
    {
        Assert.Throws<InvalidDataException>(() => ReadText([], [1, 0], 0));
        var table = Pieces((1u, 0u, true));
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(1), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => ReadText([65], table, 1));
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(1), 15); // A PlcPcd length must be 4 + 12 * n.
        Assert.Throws<InvalidDataException>(() => ReadText([65], table, 1));
    }

    [Fact]
    public void Mixed_compressed_and_unicode_pieces_keep_text_and_physical_offsets()
    {
        byte[] word = [65, 0x80, 13, .. Encoding.Unicode.GetBytes("中文")];
        var result = ReadText(word, Pieces((3u, 0u, true), (2u, 3u, false)), 5);
        Assert.Equal("A€\r中文", result.Text);
        Assert.Equal(new uint[] { 0, 1, 2, 3, 5 }, result.Fcs);
    }

    [Fact]
    public void Valid_reused_physical_pieces_can_have_more_characters_than_the_word_stream()
    {
        var result = ReadText("ab"u8.ToArray(), Pieces((2u, 0u, true), (2u, 0u, true)), 4);
        Assert.Equal("abab", result.Text);
        Assert.Equal(new uint[] { 0, 1, 0, 1 }, result.Fcs);
    }

    [Fact]
    public void Main_text_can_end_inside_a_piece_before_other_document_stories()
    {
        var result = ReadText("maintrailer"u8.ToArray(), Pieces((11u, 0u, true)), 4);
        Assert.Equal("main", result.Text);
        Assert.Equal(new uint[] { 0, 1, 2, 3 }, result.Fcs);
    }
}
