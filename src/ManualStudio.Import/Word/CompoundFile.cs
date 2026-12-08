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
        if (data.Length < 512)
            throw new InvalidDataException("Word (.doc) 文件头长度不足，文件可能已损坏。");
        _data = data;
        var sectorShift = U16(30);
        var miniShift = U16(32);
        if (sectorShift is not (9 or 12) || miniShift != 6)
            throw new InvalidDataException($"Word (.doc) 复合文件扇区参数无效（{sectorShift}/{miniShift}）。");
        _sectorSize = 1 << sectorShift;
        _miniSectorSize = 1 << miniShift;
        _miniCutoff = Math.Min(U32(56), 4096u);
        var fatSectors = U32(44);
        var directoryStart = U32(48);
        var miniFatStart = U32(60);
        var difatStart = U32(68);
        var difatCount = U32(72);

        var difat = new List<uint>();
        for (var i = 0; i < 109; i++)
            difat.Add(U32(76 + i * 4));
        var next = difatStart;
        var seenDifat = new HashSet<uint>();
        for (var i = 0; i < difatCount && next < MaxRegular && seenDifat.Add(next); i++)
        {
            var offset = SectorOffset(next);
            if (offset < 0 || offset + _sectorSize > _data.Length)
                break;
            var perSector = _sectorSize / 4;
            for (var j = 0; j < perSector - 1; j++)
                difat.Add(U32(offset + j * 4));
            next = U32(offset + (perSector - 1) * 4);
        }
        var fatLimit = (int)Math.Min(fatSectors, (uint)difat.Count);
        foreach (var sector in difat.Take(fatLimit))
            if (sector < MaxRegular)
                ReadUInts(SectorOffset(sector), _sectorSize / 4, _fat);

        var directory = ReadChain(directoryStart, null);
        for (var i = 0; i + 128 <= directory.Length; i += 128)
        {
            var nameLength = Math.Min((int)BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(i + 64)), 64);
            var name = nameLength >= 2 ? Encoding.Unicode.GetString(directory, i, nameLength - 2) : "";
            _entries.Add((name, directory[i + 66], BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(i + 116)),
                (long)(BinaryPrimitives.ReadUInt64LittleEndian(directory.AsSpan(i + 120)) & 0xFFFFFFFF)));
        }
        if (_entries.Count == 0)
            throw new InvalidDataException("Word (.doc) 复合文件缺少目录项。");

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
                if (size > _miniStream.Length)
                    throw new InvalidDataException($"Word 文件中的微型流 «{name}» 超出容器长度，文件可能已损坏。");
                var result = new byte[size];
                var written = 0;
                var sector = start;
                var seenMini = new HashSet<uint>();
                while (sector < MaxRegular && written < size && seenMini.Add(sector))
                {
                    var sourceOffset = (long)sector * _miniSectorSize;
                    var count = (int)Math.Min(_miniSectorSize, size - written);
                    if (sourceOffset < 0 || sourceOffset + count > _miniStream.Length)
                        throw new InvalidDataException($"Word 文件中的微型流 «{name}» 扇区越界，文件可能已损坏。");
                    Array.Copy(_miniStream, (int)sourceOffset, result, written, count);
                    written += count;
                    sector = sector < _miniFat.Count ? _miniFat[(int)sector] : EndOfChain;
                }
                if (written < size)
                    throw new InvalidDataException($"Word 文件中的微型流 «{name}» 扇区链不完整，文件可能已损坏。");
                return result;
            }
            return ReadChain(start, size);
        }
        return null;
    }

    private int SectorOffset(uint sector)
    {
        var offset = ((long)sector + 1L) * _sectorSize;
        return offset >= 0 && offset < _data.Length ? (int)offset : -1;
    }

    private ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(offset));

    private uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(offset));

    private void ReadUInts(int offset, int count, List<uint> target)
    {
        if (offset < 0)
            return;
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
            if (offset < 0)
                break;
            var toWrite = Math.Min(_sectorSize, _data.Length - offset);
            if (buffer.Length + toWrite > MaxStreamBytes)
                throw new InvalidDataException("Word 文件中的流长度超出安全上限，文件可能已损坏。");
            buffer.Write(_data, offset, toWrite);
        }
        var bytes = buffer.ToArray();
        return size is long length && length < bytes.Length ? bytes[..(int)length] : bytes;
    }
}
