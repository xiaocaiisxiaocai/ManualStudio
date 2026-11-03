namespace ManualStudio.Desktop;

/// <summary>
/// Registers opaque in-memory image keys for a reference-import preview. Keys resolve only through
/// <see cref="Converters.AssetBitmap"/> and are removed together when the preview is replaced or closed.
/// </summary>
public sealed class PreviewImageScope : IDisposable
{
    private readonly List<string> _keys = [];
    private bool _disposed;

    public string Register(byte[] data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = Converters.RegisterPreviewImage(data);
        _keys.Add(key);
        return key;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var key in _keys)
            Converters.UnregisterPreviewImage(key);
        _keys.Clear();
    }
}
