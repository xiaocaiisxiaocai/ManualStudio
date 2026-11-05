using System.Runtime.InteropServices;

namespace ManualStudio.Desktop.Services;

/// <summary>
/// Windows 剪贴板图片直读：截图工具（Win+Shift+S 等）会把 PNG 字节或 DIB 放进剪贴板。
/// Avalonia 的剪贴板抽象读不到全部格式，这里直接用 Win32 读取；DIB 包上 BMP 文件头
/// 即可交给 OpenCV 解码。
/// </summary>
internal static class ClipboardImage
{
    private const uint CfDib = 8;
    private const uint CfDibV5 = 17;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(nint owner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern nint GetClipboardData(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string name);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint handle);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint handle);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(nint handle);

    /// <summary>截图字节（PNG 原样，或包装成 BMP 的 DIB）；剪贴板没有图片时返回 null。</summary>
    public static byte[]? Read()
    {
        if (!OpenClipboard(0))
            return null;
        try
        {
            var png = RegisterClipboardFormat("PNG");
            if (png != 0 && GetClipboardData(png) is { } pngHandle
                && ReadGlobal(pngHandle) is { Length: > 8 } pngBytes && IsPng(pngBytes))
                return pngBytes;

            foreach (var format in new[] { CfDib, CfDibV5 })
                if (GetClipboardData(format) is { } dibHandle && ReadGlobal(dibHandle) is { Length: > 40 } dib)
                    return WrapDibIntoBmp(dib);
            return null;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static byte[] ReadGlobal(nint handle)
    {
        var pointer = GlobalLock(handle);
        if (pointer == 0)
            return [];
        try
        {
            var size = (int)Math.Min(GlobalSize(handle), int.MaxValue);
            var bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, size);
            return bytes;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static bool IsPng(byte[] bytes) =>
        bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

    /// <summary>给 DIB 补上 14 字节 BMP 文件头，OpenCV 即可解码。</summary>
    private static byte[] WrapDibIntoBmp(byte[] dib)
    {
        var headerSize = (int)BitConverter.ToUInt32(dib, 0);
        var bitCount = BitConverter.ToUInt16(dib, 14);
        var compression = BitConverter.ToUInt32(dib, 16);
        var colorsUsed = BitConverter.ToInt32(dib, 32);
        var palette = colorsUsed > 0 ? colorsUsed * 4
            : bitCount <= 8 ? (1 << bitCount) * 4
            : compression == 3 ? 12
            : 0;
        var offset = 14 + headerSize + palette;
        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes((uint)(14 + dib.Length)).CopyTo(bmp, 2);
        BitConverter.GetBytes((uint)offset).CopyTo(bmp, 10);
        dib.CopyTo(bmp, 14);
        return bmp;
    }
}
