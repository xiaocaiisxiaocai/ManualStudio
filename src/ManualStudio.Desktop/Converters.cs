using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using ManualStudio.Core.Model;
using ManualStudio.Data;

namespace ManualStudio.Desktop;

/// <summary>Value converters used by the read-only preview.</summary>
public static class Converters
{
    private const string PreviewPrefix = "manualstudio-preview:";
    private const int MaxCachedBitmaps = 64;
    private static readonly Dictionary<string, LinkedListNode<(string Key, Bitmap Bitmap)>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Key, Bitmap Bitmap)> CacheOrder = new();
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (byte[] Data, Bitmap? Bitmap)> PreviewImages = new(StringComparer.Ordinal);
    private static readonly object PreviewLock = new();

    /// <summary>Set once at startup.</summary>
    public static AssetStore? Assets { get; set; }

    /// <summary>Drops cache entries without eagerly disposing bitmaps that mounted views may still display.</summary>
    public static void ClearBitmapCache()
    {
        lock (CacheLock)
        {
            CacheOrder.Clear();
            Cache.Clear();
        }
    }

    /// <summary>Asset file name → bitmap (thread-safe bounded LRU cache).</summary>
    public static IValueConverter AssetBitmap { get; } = new FuncValueConverter<string?, Bitmap?>(asset =>
    {
        if (asset?.StartsWith(PreviewPrefix, StringComparison.Ordinal) == true)
        {
            lock (PreviewLock)
            {
                if (!PreviewImages.TryGetValue(asset, out var preview))
                    return null;
                if (preview.Bitmap is null)
                {
                    try
                    {
                        using var stream = new MemoryStream(preview.Data, writable: false);
                        preview.Bitmap = new Bitmap(stream);
                        PreviewImages[asset] = preview;
                    }
                    catch (Exception ex)
                    {
                        UiLog.Failure(ex);
                        return null;
                    }
                }
                return preview.Bitmap;
            }
        }
        if (Assets is null || !Assets.Exists(asset))
            return null;
        lock (CacheLock)
        {
            if (Cache.TryGetValue(asset!, out var node))
            {
                CacheOrder.Remove(node);
                CacheOrder.AddFirst(node);
                return node.Value.Bitmap;
            }
        }
        Bitmap bitmap;
        try
        {
            // Read via MemoryStream so the underlying asset file is never left open/locked on Windows.
            using var file = File.OpenRead(Assets.GetPath(asset!));
            bitmap = new Bitmap(file);
        }
        catch (Exception ex)
        {
            // Do not cache the failure: the file may be locked only for a moment.
            UiLog.Failure(ex);
            return null;
        }
        lock (CacheLock)
        {
            if (Cache.TryGetValue(asset!, out var existing))
            {
                bitmap.Dispose();
                CacheOrder.Remove(existing);
                CacheOrder.AddFirst(existing);
                return existing.Value.Bitmap;
            }
            var added = CacheOrder.AddFirst((asset!, bitmap));
            Cache[asset!] = added;
            // Evict from cache lookup without eagerly disposing an image that a live UI view may still reference.
            while (Cache.Count > MaxCachedBitmaps && CacheOrder.Last is { } oldest)
            {
                Cache.Remove(oldest.Value.Key);
                CacheOrder.RemoveLast();
            }
            return bitmap;
        }
    });

    internal static string RegisterPreviewImage(byte[] data)
    {
        var key = PreviewPrefix + Guid.NewGuid().ToString("N");
        lock (PreviewLock)
            PreviewImages.Add(key, (data, null));
        return key;
    }

    internal static void UnregisterPreviewImage(string key)
    {
        lock (PreviewLock)
        {
            if (!PreviewImages.Remove(key, out var preview))
                return;
            preview.Bitmap?.Dispose();
        }
    }

    internal static bool IsPreviewImage(string? key) => key?.StartsWith(PreviewPrefix, StringComparison.Ordinal) == true;

    public static IValueConverter NoticeLabel { get; } = new FuncValueConverter<NoticeLevel, string>(level => Labels.Of(level));

    public static IValueConverter NoticeBackground { get; } = new FuncValueConverter<NoticeLevel, string>(level => level switch
    {
        NoticeLevel.Note => "#DEEAF6",
        NoticeLevel.Caution => "#FFF2CC",
        NoticeLevel.Warning => "#FBE4D5",
        _ => "#F8CBAD",
    });

    public static IValueConverter IsNotEmpty { get; } = new FuncValueConverter<string?, bool>(s => !string.IsNullOrEmpty(s));

    /// <summary>Formats a list block's items with numbers (1., 2., …) when ordered, or bullets when unordered.</summary>
    public static IValueConverter ListItems { get; } = new FuncValueConverter<ManualStudio.Core.Content.ListBlock?, IReadOnlyList<string>>(list =>
        list is null ? [] : list.Items.Select((item, index) => list.Ordered ? $"{index + 1}. {item}" : "• " + item).ToList());

    /// <summary>A notice's bold level label followed by two spaces, in front of its text.</summary>
    public static IValueConverter NoticeLead { get; } = new FuncValueConverter<NoticeLevel, string>(level => NoticeLabel.Convert(level, typeof(string), null, System.Globalization.CultureInfo.CurrentCulture) + "  ");

    /// <summary>"分组 按钮：" in front of a screen element's description.</summary>
    public static IValueConverter ElementLead { get; } = new FuncValueConverter<ManualStudio.Core.Content.ScreenElement?, string>(e =>
        e is null ? "" : (string.IsNullOrWhiteSpace(e.Group) ? "" : e.Group + " ") + e.Label + "：");
}
