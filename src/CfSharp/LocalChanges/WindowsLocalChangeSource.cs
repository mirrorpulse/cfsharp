using CfSharp.Native;

namespace CfSharp;

internal interface ILocalChangeSource : IAsyncDisposable
{
    /// <summary>Opens subscriptions, completing only after startup succeeds or fails.</summary>
    Task StartAsync(
        Func<LocalChangeSourceEvent, ValueTask> eventHandler,
        CancellationToken cancellationToken);

    ValueTask<bool> AdvanceReadWindowsAsync() => ValueTask.FromResult(false);
}

/// <summary>
/// Combines the Windows name and time watcher with identity-bearing size, attribute and security notifications
/// into the immutable local-change source contract.
/// </summary>
internal sealed class WindowsLocalChangeSource : ILocalChangeSource
{
    private const int MaximumRecentFileCreations = 4096;
    private const int InitialSizeWaitMilliseconds = 250;

    private readonly string _rootPath;
    private readonly int _bufferCapacity;
    private readonly Action? _beforeSecurityRearm;
    private readonly Action? _beforeTerminalSecurityDelivery;
    private readonly Action? _beforeAttributeStart;
    private readonly Action? _afterMetadataDisposal;
    private readonly Action? _beforeCreatedDelivery;
    private readonly Action<LocalChangeSourceEvent>? _afterInitialSizeDeferred;
    private readonly object _gate = new();
    private readonly Dictionary<string, (ulong FileId, ulong ParentId)> _recentFileCreations = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<LocalChangeSourceEvent> _initialSizes = [];
    private readonly ReadWindow _sizes = new();
    private readonly ReadWindow _attributes = new();
    private Timer? _initialSizeTimer;
    private long _initialSizeDeadline;
    private FileSystemWatcher? _watcher;
    private WindowsSecurityChangeSource? _securityWatcher;
    private WindowsSecurityChangeSource? _attributeWatcher;
    private WindowsSecurityChangeSource? _sizeWatcher;
    private Func<LocalChangeSourceEvent, ValueTask>? _eventHandler;
    private bool _nameWatcherFailed;
    private int _disposed;
    private Task? _disposal;

    internal WindowsLocalChangeSource(string rootPath, int bufferCapacity, Action? beforeSecurityRearm = null,
        Action? beforeTerminalSecurityDelivery = null, Action? beforeAttributeStart = null, Action? afterMetadataDisposal = null,
        Action? beforeCreatedDelivery = null, Action<LocalChangeSourceEvent>? afterInitialSizeDeferred = null)
    {
        _rootPath = rootPath;
        _bufferCapacity = Math.Clamp(bufferCapacity, 4096, 64 * 1024);
        _beforeSecurityRearm = beforeSecurityRearm;
        _beforeTerminalSecurityDelivery = beforeTerminalSecurityDelivery;
        _beforeAttributeStart = beforeAttributeStart;
        _afterMetadataDisposal = afterMetadataDisposal;
        _beforeCreatedDelivery = beforeCreatedDelivery;
        _afterInitialSizeDeferred = afterInitialSizeDeferred;
    }

    public async Task StartAsync(
        Func<LocalChangeSourceEvent, ValueTask> eventHandler,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventHandler);
        cancellationToken.ThrowIfCancellationRequested();
        bool initializing = false;
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (_watcher is not null)
                {
                    throw new InvalidOperationException("The local-change source has already started.");
                }

                initializing = true;
                FileSystemWatcher watcher = new(_rootPath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName |
                        NotifyFilters.DirectoryName |
                        NotifyFilters.LastWrite |
                        NotifyFilters.CreationTime,
                    InternalBufferSize = _bufferCapacity,
                    Filter = "*",
                };
                watcher.Created += OnCreated;
                watcher.Changed += OnChanged;
                watcher.Deleted += OnDeleted;
                watcher.Renamed += OnRenamed;
                watcher.Error += OnError;
                // FILE_ACTION_MODIFIED does not carry the triggering filter. Keep attributes and
                // security on separate subscriptions so neither notification masquerades as data.
                // Never suppress an event by path, timestamp or protected-operation completion:
                // the data watcher must still deliver any simultaneous or later ordinary write.
                _eventHandler = eventHandler;
                _watcher = watcher;
                // Hydration can raise Size without changing logical length. Keep it separate
                // from LastWrite, and include names as evidence for the first sizes before
                // the ordered name watcher delivers Created. Only that watcher publishes names.
                _sizes.Start();
                _sizeWatcher = new(_rootPath, _bufferCapacity, OnSizeChanged, OnSizeError, _sizes.BeforeRearm,
                    notifyFilter: WindowsSecurityChangeSource.SizeAndFileNameFilter);
                // Arm Size before enabling the name and time watcher. A size-only edit can
                // occur while the remaining subscriptions are opening.
                watcher.EnableRaisingEvents = true;
                _securityWatcher = new(_rootPath, _bufferCapacity, OnSecurityChanged, OnSecurityError, _beforeSecurityRearm);
                _beforeAttributeStart?.Invoke();
                _attributes.Start();
                _attributeWatcher = new(_rootPath, _bufferCapacity, OnAttributesChanged, OnAttributeError,
                    _attributes.BeforeRearm, notifyFilter: 0x4);
            }
        }
        catch (Exception startupFailure)
        {
            if (initializing)
            {
                try { await DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanupFailure)
                {
                    LocalChangeStartupFailure.Preserve(startupFailure, cleanupFailure, source: true);
                }
            }
            throw;
        }
    }

    public async ValueTask<bool> AdvanceReadWindowsAsync()
    {
        WindowsSecurityChangeSource? size;
        WindowsSecurityChangeSource? attributes;
        lock (_gate)
        {
            size = _sizeWatcher;
            attributes = _attributeWatcher;
        }
        if (size is not null) { await size.AdvanceReadWindowAsync().ConfigureAwait(false); }
        if (attributes is not null) { await attributes.AdvanceReadWindowAsync().ConfigureAwait(false); }
        return size is not null || attributes is not null;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) { return new(_disposal ??= DisposeCoreAsync()); }
    }

    private async Task DisposeCoreAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        FileSystemWatcher? watcher;
        WindowsSecurityChangeSource? security;
        WindowsSecurityChangeSource? attributes;
        WindowsSecurityChangeSource? size;
        lock (_gate)
        {
            watcher = _watcher;
            _watcher = null;
            security = _securityWatcher;
            attributes = _attributeWatcher;
            size = _sizeWatcher;
        }

        try
        {
            try
            {
                try
                {
                    if (size is not null) { await size.DisposeAsync().ConfigureAwait(false); }
                }
                finally
                {
                    if (attributes is not null) { await attributes.DisposeAsync().ConfigureAwait(false); }
                }
            }
            finally
            {
                if (security is not null) { await security.DisposeAsync().ConfigureAwait(false); }
                _afterMetadataDisposal?.Invoke();
            }
        }
        finally
        {
            // The pump can already have copied a batch or decided to report terminal loss.
            // Keep its callbacks wired until the pump exits, before the feed closes its input.
            lock (_gate)
            {
                PublishInitialSizes();
                _initialSizeTimer?.Dispose();
                _initialSizeTimer = null;
                _securityWatcher = null;
                _attributeWatcher = null;
                _sizeWatcher = null;
                _eventHandler = null;
            }
            watcher?.Dispose();
        }

    }

    private void OnCreated(object sender, FileSystemEventArgs args)
    {
        _beforeCreatedDelivery?.Invoke();
        string path = GetRelativePath(args.FullPath);
        lock (_gate)
        {
            PublishCore(new(LocalChangeSourceAction.Created, path));
            PublishInitialSizes(path);
            _recentFileCreations.Remove(path);
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs args) =>
        Publish(new(LocalChangeSourceAction.Modified, GetRelativePath(args.FullPath)));

    private void OnSecurityChanged(WindowsSecurityChange change)
    {
        lock (_gate)
        {
            if (_securityWatcher is null) { return; }
            PublishCore(new(LocalChangeSourceAction.SecurityModified, change.RelativePath, SecurityIdentity:
                new(_securityWatcher.VolumeSerialNumber, _securityWatcher.RootFileId, change.FileId, change.ParentFileId, change.IsDirectory)),
                fromSecurityPump: true);
        }
    }

    private void OnAttributesChanged(WindowsSecurityChange change)
    {
        lock (_gate)
        {
            if (_attributeWatcher is null) { return; }
            PublishCore(new(LocalChangeSourceAction.AttributesModified, change.RelativePath, SecurityIdentity:
                new(_attributeWatcher.VolumeSerialNumber, _attributeWatcher.RootFileId, change.FileId, change.ParentFileId, change.IsDirectory),
                AttributeChange: change.IsDirectory ? null : new((FileAttributes)change.FileAttributes, (CloudPlaceholderState)GetPlaceholderState(change),
                    change.FileSize, change.CreationTime, change.LastWriteTime, change.ChangeTime, _attributes.CompletedBoundary)),
                fromSecurityPump: true);
        }
    }

    private void OnAttributeError(int error, bool terminal)
    {
        lock (_gate)
        {
            if (_attributeWatcher is not null)
            {
                // Loss of a metadata subscription invalidates the feed until rebuilt.
                PublishCore(new(terminal ? LocalChangeSourceAction.AttributeSubscriptionFailed :
                    error == 1022 ? LocalChangeSourceAction.Overflow : LocalChangeSourceAction.Error, string.Empty, error),
                    fromSecurityPump: true);
            }
        }
    }

    private void OnSizeChanged(WindowsSecurityChange change)
    {
        lock (_gate)
        {
            if (_sizeWatcher is null) { return; }
            if (change.Action != WindowsDirectoryChangeAction.Modified)
            {
                PublishInitialSizes(change.RelativePath);
                _recentFileCreations.Remove(change.RelativePath);
                if (!_nameWatcherFailed && change.Action == WindowsDirectoryChangeAction.Added &&
                    !change.IsDirectory && change.FileId != 0)
                {
                    if (_recentFileCreations.Count == MaximumRecentFileCreations) { _recentFileCreations.Clear(); }
                    _recentFileCreations.Add(change.RelativePath, (change.FileId, change.ParentFileId));
                }
                return;
            }
            LocalSecurityChangeIdentity identity = new(_sizeWatcher.VolumeSerialNumber, _sizeWatcher.RootFileId,
                change.FileId, change.ParentFileId, change.IsDirectory);
            CfPlaceholderState state = GetPlaceholderState(change);
            LocalChangeSourceEvent observed = new(LocalChangeSourceAction.SizeModified, change.RelativePath,
                SizeChange: new(identity, change.FileSize, state == CfPlaceholderState.Invalid
                    ? CloudPlaceholderState.None : (CloudPlaceholderState)state, change.LastWriteTime, change.ChangeTime,
                    _sizes.CompletedBoundary));
            if (!change.IsDirectory && (state & CfPlaceholderState.Placeholder) == 0 &&
                Volatile.Read(ref _disposed) == 0 && _recentFileCreations.TryGetValue(change.RelativePath, out var created) &&
                created == (change.FileId, change.ParentFileId))
            {
                if (_initialSizes.Count == MaximumRecentFileCreations) { PublishInitialSizes(); }
                if (_initialSizes.Count == 0)
                {
                    _initialSizeDeadline = Environment.TickCount64 + InitialSizeWaitMilliseconds;
                    _initialSizeTimer ??= new(OnInitialSizeTimeout);
                    _initialSizeTimer.Change(InitialSizeWaitMilliseconds, Timeout.Infinite);
                }
                _initialSizes.Add(observed);
                _afterInitialSizeDeferred?.Invoke(observed);
                return;
            }
            PublishCore(observed, fromSecurityPump: true);
        }
    }

    private static CfPlaceholderState GetPlaceholderState(WindowsSecurityChange change) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299)
            ? CfApi.CfGetPlaceholderStateFromAttributeTag(change.FileAttributes, change.ReparsePointTag)
            : CfPlaceholderState.Invalid;

    // Each pump rearms before delivering its completed batch on the same thread.
    // Windows also buffers changes between reads. The previous read's issue is
    // a conservative lower bound for the next batch, even if delivery is delayed.
    private sealed class ReadWindow
    {
        private long _issued;
        private long _pendingBoundary;
        internal long CompletedBoundary { get; private set; }

        internal void Start() => _pendingBoundary = _issued = CloudFileProvenance.NextOrder();

        internal void BeforeRearm()
        {
            CompletedBoundary = _pendingBoundary;
            _pendingBoundary = _issued;
            _issued = CloudFileProvenance.NextOrder();
        }
    }

    private void OnInitialSizeTimeout(object? _)
    {
        lock (_gate)
        {
            if (_initialSizes.Count == 0) { return; }
            long remaining = _initialSizeDeadline - Environment.TickCount64;
            if (remaining > 0) { _initialSizeTimer?.Change((int)remaining, Timeout.Infinite); }
            else { PublishInitialSizes(); }
        }
    }

    // Native Added can explain why Size arrived early, but only journal publication can
    // establish ownership. Forward every deferred Size, including when Created was lost.
    private void PublishInitialSizes(string? path = null)
    {
        if (_initialSizes.Count == 0) { return; }
        int remaining = 0;
        for (int index = 0; index < _initialSizes.Count; index++)
        {
            LocalChangeSourceEvent change = _initialSizes[index];
            if (path is null || string.Equals(change.RelativePath, path, StringComparison.OrdinalIgnoreCase))
            {
                PublishCore(change, fromSecurityPump: true);
                _recentFileCreations.Remove(change.RelativePath);
            }
            else
            {
                if (remaining != index) { _initialSizes[remaining] = change; }
                remaining++;
            }
        }
        _initialSizes.RemoveRange(remaining, _initialSizes.Count - remaining);
        if (remaining == 0) { _initialSizeTimer?.Change(Timeout.Infinite, Timeout.Infinite); }
    }

    private void OnSizeError(int error, bool terminal)
    {
        lock (_gate)
        {
            if (_sizeWatcher is null) { return; }
            PublishInitialSizes();
            _recentFileCreations.Clear();
            PublishCore(new(terminal ? LocalChangeSourceAction.SizeSubscriptionFailed :
                error == 1022 ? LocalChangeSourceAction.Overflow : LocalChangeSourceAction.Error, string.Empty, error),
                fromSecurityPump: true);
        }
    }

    private void OnDeleted(object sender, FileSystemEventArgs args)
    {
        string path = GetRelativePath(args.FullPath);
        lock (_gate)
        {
            PublishInitialSizes(path);
            PublishCore(new(LocalChangeSourceAction.Deleted, path));
        }
    }

    private void OnRenamed(object sender, RenamedEventArgs args)
    {
        // FileSystemWatcher receives the same paired old/new records produced by
        // ReadDirectoryChangesW. Publish them under one lock so the feed cannot interleave a
        // third path between the two halves of a rename.
        lock (_gate)
        {
            string oldPath = GetRelativePath(args.OldFullPath);
            string newPath = GetRelativePath(args.FullPath);
            PublishInitialSizes(oldPath);
            PublishInitialSizes(newPath);
            PublishCore(new(
                LocalChangeSourceAction.RenamedOldName,
                oldPath));
            PublishCore(new(
                LocalChangeSourceAction.RenamedNewName,
                newPath));
        }
    }

    private void OnError(object sender, ErrorEventArgs args)
    {
        LocalChangeSourceAction action = args.GetException() is InternalBufferOverflowException
            ? LocalChangeSourceAction.Overflow
            : LocalChangeSourceAction.Error;
        lock (_gate)
        {
            PublishInitialSizes();
            _recentFileCreations.Clear();
            _nameWatcherFailed |= action == LocalChangeSourceAction.Error;
            PublishCore(new(action, string.Empty));
        }
    }

    internal void OnSecurityError(int error, bool terminal)
    {
        if (terminal) { _beforeTerminalSecurityDelivery?.Invoke(); }
        LocalChangeSourceAction action = terminal ? LocalChangeSourceAction.SecuritySubscriptionFailed
            : error == 1022 ? LocalChangeSourceAction.Overflow : LocalChangeSourceAction.Error;
        lock (_gate)
        {
            if (_securityWatcher is not null)
            {
                PublishCore(new(action, string.Empty, error), fromSecurityPump: true);
            }
        }
    }

    private void Publish(LocalChangeSourceEvent sourceEvent)
    {
        lock (_gate)
        {
            PublishCore(sourceEvent);
        }
    }

    private void PublishCore(LocalChangeSourceEvent sourceEvent, bool fromSecurityPump = false)
    {
        if (_eventHandler is null || (!fromSecurityPump && Volatile.Read(ref _disposed) != 0))
        {
            return;
        }

        try
        {
            ValueTask delivery = _eventHandler(sourceEvent);
            if (!delivery.IsCompletedSuccessfully)
            {
                _ = ObserveDeliveryAsync(delivery);
            }
        }
        catch
        {
            // The feed owns the bounded channel and turns write failures into its terminal state;
            // an event callback must never escape into FileSystemWatcher.
        }
    }

    private static async Task ObserveDeliveryAsync(ValueTask delivery)
    {
        try
        {
            await delivery.ConfigureAwait(false);
        }
        catch
        {
            // The feed records processing failures independently; never leak an exception into
            // FileSystemWatcher callback dispatch.
        }
    }

    private string GetRelativePath(string fullPath)
    {
        string relativePath = Path.GetRelativePath(_rootPath, fullPath);
        return relativePath == "." ? string.Empty : relativePath;
    }
}
