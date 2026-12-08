using System.Collections.Concurrent;

namespace ManualStudio.Data;

/// <summary>
/// Per-data-folder mutual exclusion lock coordinating filesystem/database maintenance operations
/// (backup, restore, asset garbage collection, library pack import) so they never race on SQLite or <c>assets/</c>.
/// </summary>
public static class DataMaintenanceGate
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    public static IDisposable Enter(string dataRoot)
    {
        var key = Path.GetFullPath(dataRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var gate = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release();
        }
    }
}
