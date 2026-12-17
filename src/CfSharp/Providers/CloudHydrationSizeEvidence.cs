namespace CfSharp;

// A Size notification can describe hydration allocation at an unchanged EOF. A later
// same-length write can produce identical timestamps and leave unrelated dirty ranges.
internal sealed class CloudHydrationSizeEvidence
{
    private const int MaximumWindows = 4096;
    private readonly object _gate = new();
    // Each tracker belongs to one provider session and its sync-root volume.
    private readonly Dictionary<(long FileId, long Length), Window> _windows = [];
    private readonly Window _unattributed = new();

    internal Window Begin(long fileId, long length)
    {
        lock (_gate)
        {
            Window window = fileId == 0 || length < 0 ? _unattributed : GetWindow((fileId, length));
            window.Active++;
            return window;
        }
    }

    internal void Complete(Window window)
    {
        lock (_gate)
        {
            window.Through = CloudFileProvenance.NextOrder();
            window.Active--;
        }
    }

    internal bool MayHaveProduced(LocalSizeChange size)
    {
        lock (_gate)
        {
            return _unattributed.Overlaps(size.ReadBoundary) ||
                _windows.TryGetValue((unchecked((long)size.Identity.FileId), size.Length), out Window? window) &&
                window.Overlaps(size.ReadBoundary);
        }
    }

    private Window GetWindow((long FileId, long Length) key)
    {
        if (_windows.TryGetValue(key, out Window? window)) { return window; }
        if (_windows.Count == MaximumWindows)
        {
            // Keep a conservative ordering boundary when per-file history is retired.
            // A later, independently armed read need not reconcile those old transfers.
            foreach (var entry in _windows)
            {
                if (entry.Value.Active == 0)
                {
                    _unattributed.Through = Math.Max(_unattributed.Through, entry.Value.Through);
                    _windows.Remove(entry.Key);
                }
            }
            if (_windows.Count == MaximumWindows) { return _unattributed; }
        }

        window = new();
        _windows.Add(key, window);
        return window;
    }

    internal sealed class Window
    {
        internal int Active;
        internal long Through;

        internal bool Overlaps(long readBoundary) => Active != 0 || Through > 0 && readBoundary <= Through;
    }
}
