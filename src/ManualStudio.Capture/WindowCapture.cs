using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ManualStudio.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace ManualStudio.Capture;

/// <summary>A top-level window that can be captured, e.g. the GP-Pro EX simulation window.</summary>
public sealed record WindowInfo(nint Handle, string Title, string ProcessName, int ProcessId, int Width, int Height)
{
    public string Display => $"{Title}  （{ProcessName}，{Width}×{Height}）";
    public override string ToString() => Display;
}

public enum ClickMode
{
    /// <summary>Moves the real mouse and clicks (works with any program; the window is brought to the front).</summary>
    Mouse,

    /// <summary>Posts button messages to the window without moving the mouse (works with ordinary Win32 windows only).</summary>
    Message,
}

/// <summary>Capturing and clicking windows of other programs (Windows only). Coordinates are client-area pixels.</summary>
public static class WindowCapture
{
    private static readonly ILogger Log = AppLog.For("Capture");

    public static IReadOnlyList<WindowInfo> ListWindows()
    {
        using var _ = new PhysicalPixels();
        var own = Environment.ProcessId;
        var windows = new List<WindowInfo>();
        Native.EnumWindows((handle, _) =>
        {
            if (!Native.IsWindowVisible(handle) || Native.GetWindowTextLength(handle) == 0)
                return true;
            Native.GetWindowThreadProcessId(handle, out var processId);
            if (processId == own || !Native.GetClientRect(handle, out var rect) || rect.Right < 100 || rect.Bottom < 60)
                return true;
            var title = new StringBuilder(512);
            Native.GetWindowText(handle, title, title.Capacity);
            string process;
            try
            {
                using var owner = Process.GetProcessById((int)processId);
                process = owner.ProcessName;
            }
            catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException)
            {
                return true;
            }
            windows.Add(new WindowInfo(handle, title.ToString(), process, (int)processId, rect.Right, rect.Bottom));
            return true;
        }, 0);
        return windows.OrderBy(w => w.Title, StringComparer.CurrentCulture).ToList();
    }

    public static bool Exists(nint handle) => Native.IsWindow(handle);

    /// <summary>Client area of the window as PNG. Uses PrintWindow, falling back to copying the screen when that yields nothing.</summary>
    public static byte[] Capture(nint handle)
    {
        using var _ = new PhysicalPixels();
        if (!Native.IsWindow(handle))
        {
            Log.LogWarning("截图失败：窗口 {Handle} 已关闭", handle);
            throw new InvalidOperationException("窗口已关闭，请重新选择。");
        }
        if (Native.IsIconic(handle))
        {
            if (Native.IsIconic(handle))
        {
            Native.ShowWindow(handle, Native.SwRestore);
            Thread.Sleep(200);
        }
            Thread.Sleep(300);
        }
        Native.GetClientRect(handle, out var rect);
        int width = rect.Right, height = rect.Bottom;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("窗口没有可截取的内容。");

        var pixels = Grab(handle, width, height, fromScreen: false);
        if (pixels.All(b => b == 0) || IsBlank(pixels))
        {
            Log.LogWarning("窗口 {Handle}（{Width}×{Height}）用 PrintWindow 截到空白画面，改为复制屏幕（窗口需在最前面且没有被遮挡）", handle, width, height);
            Native.SetForegroundWindow(handle);
            Thread.Sleep(200);
            pixels = Grab(handle, width, height, fromScreen: true);
        }
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        return Images.Encode(bitmap);
    }

    /// <summary>Clicks at a point of the window's client area.</summary>
    public static void Click(nint handle, int x, int y, ClickMode mode)
    {
        using var _ = new PhysicalPixels();
        if (!Native.IsWindow(handle))
        {
            Log.LogWarning("点击失败：窗口 {Handle} 已关闭", handle);
            throw new InvalidOperationException("窗口已关闭，请重新选择。");
        }
        if (mode == ClickMode.Message)
        {
            var target = handle;
            var point = new Native.Point { X = x, Y = y };
            var child = Native.ChildWindowFromPointEx(handle, point, Native.CwpSkipInvisible | Native.CwpSkipDisabled);
            if (child != 0 && child != handle)
            {
                Native.ClientToScreen(handle, ref point);
                Native.ScreenToClient(child, ref point);
                target = child;
            }
            var position = (nint)((point.Y << 16) | (point.X & 0xFFFF));
            Native.PostMessage(target, Native.WmMouseMove, 0, position);
            Native.PostMessage(target, Native.WmLButtonDown, 1, position);
            Thread.Sleep(80);
            Native.PostMessage(target, Native.WmLButtonUp, 0, position);
            return;
        }

        if (Native.IsIconic(handle))
        {
            Native.ShowWindow(handle, Native.SwRestore);
            Thread.Sleep(200);
        }
        if (!Native.SetForegroundWindow(handle))
        {
            // Never click blind: SendInput goes to whatever window has focus, which may be a real machine HMI.
            Log.LogWarning("无法把窗口 {Handle} 切到最前面，已取消点击", handle);
            throw new InvalidOperationException("无法把模拟器窗口切到最前面，已取消点击，以免误点其他窗口。请先手动切到该窗口再重试。");
        }
        Thread.Sleep(150);
        if (Native.GetForegroundWindow() != handle)
        {
            Log.LogWarning("窗口 {Handle} 没有保持在前台，已取消点击", handle);
            throw new InvalidOperationException("模拟器窗口没有保持在前台，已取消点击，以免误点其他窗口。");
        }
        var screen = new Native.Point { X = x, Y = y };
        Native.ClientToScreen(handle, ref screen);
        Native.GetCursorPos(out var previous);
        Native.SetCursorPos(screen.X, screen.Y);
        Thread.Sleep(50);
        if (Native.GetForegroundWindow() != handle)
        {
            // Focus can still be stolen during the settle delay; check immediately before the click as well.
            Native.SetCursorPos(previous.X, previous.Y);
            Log.LogWarning("发送点击前窗口 {Handle} 已失去焦点，已取消点击", handle);
            throw new InvalidOperationException("模拟器窗口在点击前失去焦点，已取消点击，以免误点其他窗口。");
        }
        var inputs = new[]
        {
            Native.MouseInput(Native.MouseLeftDown),
            Native.MouseInput(Native.MouseLeftUp),
        };
        var sent = Native.SendInput(1, [inputs[0]], Marshal.SizeOf<Native.Input>());
        Thread.Sleep(80);
        sent += Native.SendInput(1, [inputs[1]], Marshal.SizeOf<Native.Input>());
        if (sent != 2)
            Log.LogWarning("模拟鼠标点击被系统拒绝（{Sent}/2），目标程序可能以管理员身份运行", sent);
        Thread.Sleep(50);
        Native.SetCursorPos(previous.X, previous.Y);
    }

    private static bool IsBlank(byte[] pixels)
    {
        // A window that does not support PrintWindow often comes back as one flat color.
        for (var i = 4; i < pixels.Length; i += 4 * 97)
            if (pixels[i] != pixels[0] || pixels[i + 1] != pixels[1] || pixels[i + 2] != pixels[2])
                return false;
        return true;
    }

    private static byte[] Grab(nint handle, int width, int height, bool fromScreen)
    {
        var byteCount = (long)width * height * 4L;
        if (width <= 0 || height <= 0 || byteCount > 256L * 1024 * 1024)
            throw new InvalidOperationException($"窗口尺寸异常（{width}×{height}），无法截图。");

        var source = fromScreen ? Native.GetDC(0) : Native.GetDC(handle);
        if (source == 0)
            throw new InvalidOperationException("无法获取窗口显示设备上下文（GetDC 失败）。");
        nint memory = 0, bitmap = 0, old = 0;
        try
        {
            memory = Native.CreateCompatibleDC(source);
            if (memory == 0)
                throw new InvalidOperationException("无法创建兼容绘图上下文（CreateCompatibleDC 失败）。");
            bitmap = Native.CreateCompatibleBitmap(source, width, height);
            if (bitmap == 0)
                throw new InvalidOperationException($"无法分配截图位图（{width}×{height}）。");
            old = Native.SelectObject(memory, bitmap);
            if (fromScreen)
            {
                var origin = new Native.Point();
                Native.ClientToScreen(handle, ref origin);
                Native.BitBlt(memory, 0, 0, width, height, source, origin.X, origin.Y, Native.SrcCopy | Native.CaptureBlt);
            }
            else if (!Native.PrintWindow(handle, memory, Native.PwClientOnly | Native.PwRenderFullContent))
            {
                Native.BitBlt(memory, 0, 0, width, height, source, 0, 0, Native.SrcCopy);
            }
            var info = new Native.BitmapInfoHeader
            {
                Size = Marshal.SizeOf<Native.BitmapInfoHeader>(),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32,
            };
            var pixels = new byte[byteCount];
            if (old != 0)
            {
                Native.SelectObject(memory, old);
                old = 0;
            }
            if (Native.GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref info, 0) == 0)
                throw new InvalidOperationException("无法读取窗口截图数据（GetDIBits 失败）。");
            return pixels;
        }
        finally
        {
            if (memory != 0 && old != 0)
                Native.SelectObject(memory, old);
            if (bitmap != 0)
                Native.DeleteObject(bitmap);
            if (memory != 0)
                Native.DeleteDC(memory);
            Native.ReleaseDC(fromScreen ? 0 : handle, source);
        }
    }

    /// <summary>Makes window coordinates physical pixels for this thread, whatever the process DPI awareness.</summary>
    private sealed class PhysicalPixels : IDisposable
    {
        private readonly nint _previous = Native.SetThreadDpiAwarenessContext(Native.DpiPerMonitorAwareV2);

        public void Dispose()
        {
            if (_previous != 0)
                Native.SetThreadDpiAwarenessContext(_previous);
        }
    }

    private static class Native
    {
        public const int SwRestore = 9;
        public const uint PwClientOnly = 1;
        public const uint PwRenderFullContent = 2;
        public const int SrcCopy = 0x00CC0020;
        public const int CaptureBlt = 0x40000000;
        public const uint CwpSkipInvisible = 1;
        public const uint CwpSkipDisabled = 2;
        public const uint WmMouseMove = 0x0200;
        public const uint WmLButtonDown = 0x0201;
        public const uint WmLButtonUp = 0x0202;
        public const uint MouseLeftDown = 0x0002;
        public const uint MouseLeftUp = 0x0004;
        public static readonly nint DpiPerMonitorAwareV2 = -4;

        public delegate bool EnumWindowsProc(nint handle, nint parameter);

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Point
        {
            public int X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BitmapInfoHeader
        {
            public int Size;
            public int Width;
            public int Height;
            public short Planes;
            public short BitCount;
            public int Compression;
            public int SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public int ClrUsed;
            public int ClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MouseInputData
        {
            public int Dx, Dy;
            public uint MouseData, Flags, Time;
            public nint ExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion
        {
            [FieldOffset(0)] public MouseInputData Mouse;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Input
        {
            public uint Type;
            public InputUnion Data;
        }

        public static Input MouseInput(uint flags) => new() { Type = 0, Data = new InputUnion { Mouse = new MouseInputData { Flags = flags } } };

        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);
        [DllImport("user32.dll")] public static extern bool IsWindow(nint handle);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint handle);
        [DllImport("user32.dll")] public static extern bool IsIconic(nint handle);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(nint handle, StringBuilder text, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLength(nint handle);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
        [DllImport("user32.dll")] public static extern bool GetClientRect(nint handle, out Rect rect);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(nint handle, ref Point point);
        [DllImport("user32.dll")] public static extern bool ScreenToClient(nint handle, ref Point point);
        [DllImport("user32.dll")] public static extern nint ChildWindowFromPointEx(nint handle, Point point, uint flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(nint handle, int command);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(nint handle);
        [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool PrintWindow(nint handle, nint dc, uint flags);
        [DllImport("user32.dll")] public static extern nint GetDC(nint handle);
        [DllImport("user32.dll")] public static extern int ReleaseDC(nint handle, nint dc);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern uint SendInput(uint count, Input[] inputs, int size);
        [DllImport("user32.dll")] public static extern bool PostMessage(nint handle, uint message, nint wParam, nint lParam);
        [DllImport("user32.dll")] public static extern nint SetThreadDpiAwarenessContext(nint context);
        [DllImport("gdi32.dll")] public static extern nint CreateCompatibleDC(nint dc);
        [DllImport("gdi32.dll")] public static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
        [DllImport("gdi32.dll")] public static extern nint SelectObject(nint dc, nint item);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(nint item);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(nint dc);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(nint dest, int x, int y, int width, int height, nint source, int sx, int sy, int rop);
        [DllImport("gdi32.dll")] public static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, byte[] bits, ref BitmapInfoHeader info, uint usage);
    }
}
