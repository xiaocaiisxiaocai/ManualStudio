using System.Buffers.Binary;
using System.Text;

namespace ManualStudio.Import.Word;

/// <summary>Minimal reader for OLE compound files (the container of Word 97–2003 .doc files).</summary>
internal sealed class CompoundFile
{
    private const uint EndOfChain = 0xFFFFFFFE;
    private const uint MaxRegular = 0xFFFFFFFA;

    private readonly byte[] _data;
    private readonly int _sectorSize;
    private readonly int _miniSectorSize;
    private readonly uint _miniCutoff;
    private readonly List<uint> _fat = [];
    private readonly List<uint> _miniFat = [];
    private readonly List<(string Name, int Type, uint Start, long Size)> _entries = [];
    private readonly byte[] _miniStream;

    private CompoundFile(byte[] data)
    {
        _data = data;
        _sectorSize = 1 << U16(30);
        _miniSectorSize = 1 << U16(32);
        _miniCutoff = U32(56);
        var fatSectors = U32(44);
        var directoryStart = U32(48);
        var miniFatStart = U32(60);
        var difatStart = U32(68);
        var difatCount = U32(72);

        var difat = new List<uint>();
        for (var i = 0; i < 109; i++)
            difat.Add(U32(76 + i * 4));
        var next = difatStart;
        for (var i = 0; i < difatCount && next < MaxRegular; i++)
        {
            var offset = SectorOffset(next);
            var perSector = _sectorSize / 4;
            for (var j = 0; j < perSector - 1; j++)
                difat.Add(U32(offset + j * 4));
            next = U32(offset + (perSector - 1) * 4);
        }
        foreach (var sector in difat.Take((int)fatSectors))
            ReadUInts(SectorOffset(sector), _sectorSize / 4, _fat);

        var directory = ReadChain(directoryStart, null);
        for (var i = 0; i + 128 <= directory.Length; i += 128)
        {
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(i + 64));
            var name = nameLength >= 2 ? Encoding.Unicode.GetString(directory, i, nameLength - 2) : "";
            _entries.Add((name, directory[i + 66], BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(i + 116)),
                (long)(BinaryPrimitives.ReadUInt64LittleEndian(directory.AsSpan(i + 120)) & 0xFFFFFFFF)));
        }

        foreach (var sector in Chain(miniFatStart))
            ReadUInts(SectorOffset(sector), _sectorSize / 4, _miniFat);
        var root = _entries[0];
        _miniStream = ReadChain(root.Start, root.Size);
    }

    public static bool IsCompoundFile(ReadOnlySpan<byte> header) =>
        header.Length >= 8 && header[..8].SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 });

    public static CompoundFile Open(byte[] data)
    {
        if (!IsCompoundFile(data))
            throw new InvalidDataException("不是 Word 97–2003 (.doc) 文件。");
        return new CompoundFile(data);
    }

    /// <summary>A single stream larger than this is treated as a damaged file, not allocated.</summary>
    private const int MaxStreamBytes = 256 * 1024 * 1024;

    public byte[]? GetStream(string name)
    {
        foreach (var (entryName, type, start, size) in _entries)
        {
            if (type != 2 || entryName != name)
                continue;
            // The size comes from the file itself; a corrupt directory entry must not become an OutOfMemoryException.
            if (size < 0 || size > MaxStreamBytes)
                throw new InvalidDataException($"Word 文件中的流 «{name}» 长度异常（{size} 字节），文件可能已损坏。");
            if (size < _miniCutoff)
            {
                var result = new byte[size];
                var written = 0;
                var sector = start;
                while (sector < MaxRegular && written < size)
                {
                    var count = (int)Math.Min(_miniSectorSize, size - written);
                    Array.Copy(_miniStream, sector * _miniSectorSize, result, written, count);
                    written += count;
                    sector = sector < _miniFat.Count ? _miniFat[(int)sector] : EndOfChain;
                }
                return result;
            }
            return ReadChain(start, size);
        }
        return null;
    }

    private int SectorOffset(uint sector) => (int)((sector + 1) * _sectorSize);

    private ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(offset));

    private uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(offset));

    private void ReadUInts(int offset, int count, List<uint> target)
    {
        for (var i = 0; i < count && offset + i * 4 + 4 <= _data.Length; i++)
            target.Add(U32(offset + i * 4));
    }

    private IEnumerable<uint> Chain(uint start)
    {
        var seen = new HashSet<uint>();
        for (var sector = start; sector < MaxRegular && sector < _fat.Count && seen.Add(sector); sector = _fat[(int)sector])
            yield return sector;
    }

    private byte[] ReadChain(uint start, long? size)
    {
        using var buffer = new MemoryStream();
        foreach (var sector in Chain(start))
        {
            var offset = SectorOffset(sector);
            buffer.Write(_data, offset, Math.Min(_sectorSize, _data.Length - offset));
        }
        var bytes = buffer.ToArray();
        return size is long length && length < bytes.Length ? bytes[..(int)length] : bytes;
    }
}
