using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using ManualStudio.Core.Model;
using ManualStudio.Data;

namespace ManualStudio.Desktop;

/// <summary>Value converters used by the read-only preview.</summary>
public static class Converters
{
    private const string PreviewPrefix = "manualstudio-preview:";
    private static readonly Dictionary<string, Bitmap?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (byte[] Data, Bitmap? Bitmap)> PreviewImages = new(StringComparer.Ordinal);
    private static readonly object PreviewLock = new();

    /// <summary>Set once at startup.</summary>
    public static AssetStore? Assets { get; set; }

    /// <summary>Asset file name → bitmap (cached).</summary>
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
        if (!Cache.TryGetValue(asset!, out var bitmap))
        {
            try
            {
                bitmap = new Bitmap(Assets.GetPath(asset!));
                Cache[asset!] = bitmap;
            }
            catch (Exception ex)
            {
                // Do not cache the failure: the file may be locked only for a moment.
                UiLog.Failure(ex);
                return null;
            }
        }
        return bitmap;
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

    /// <summary>Table row cells → one line for the preview.</summary>
    public static IValueConverter JoinCells { get; } = new FuncValueConverter<IEnumerable<string>?, string>(cells =>
        cells is null ? "" : string.Join("  ｜  ", cells.Select(c => (c ?? "").Replace('\n', ' '))));

    public static IValueConverter NoticeLabel { get; } = new FuncValueConverter<NoticeLevel, string>(level => Labels.Of(level));

    public static IValueConverter NoticeBackground { get; } = new FuncValueConverter<NoticeLevel, string>(level => level switch
    {
        NoticeLevel.Note => "#DEEAF6",
        NoticeLevel.Caution => "#FFF2CC",
        NoticeLevel.Warning => "#FBE4D5",
        _ => "#F8CBAD",
    });

    public static IValueConverter ElementKindLabel { get; } = new FuncValueConverter<ElementKind, string>(kind => Labels.Of(kind));

    public static IValueConverter IsNotEmpty { get; } = new FuncValueConverter<string?, bool>(s => !string.IsNullOrEmpty(s));

    /// <summary>Ordered list item index is not available in a template, so bullets are used in the preview.</summary>
    public static IValueConverter Bullet { get; } = new FuncValueConverter<string?, string>(s => "• " + s);

    /// <summary>A notice's bold level label followed by two spaces, in front of its text.</summary>
    public static IValueConverter NoticeLead { get; } = new FuncValueConverter<NoticeLevel, string>(level => NoticeLabel.Convert(level, typeof(string), null, System.Globalization.CultureInfo.CurrentCulture) + "  ");

    /// <summary>"分组 按钮：" in front of a screen element's description.</summary>
    public static IValueConverter ElementLead { get; } = new FuncValueConverter<ManualStudio.Core.Content.ScreenElement?, string>(e =>
        e is null ? "" : (string.IsNullOrWhiteSpace(e.Group) ? "" : e.Group + " ") + e.Label + "：");
}
