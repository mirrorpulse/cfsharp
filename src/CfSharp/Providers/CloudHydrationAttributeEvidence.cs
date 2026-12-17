using System.ComponentModel;
using System.Runtime.Versioning;

using CfSharp.Native;

using Microsoft.Win32.SafeHandles;

namespace CfSharp;

// A successful transfer or validation can change the Windows residency bits of a clean file. Keep
// one notification's evidence in the owning provider session. The journal remains
// authoritative whenever an exact match is unavailable.
internal sealed class CloudHydrationAttributeEvidence
{
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes ResidencyAttributes = RecallOnDataAccess | FileAttributes.Offline | FileAttributes.SparseFile;
    private const int MaximumProbes = 4096;
    private readonly object _gate = new();
    private readonly Dictionary<CloudLocalFileBinding, Probe> _probes = [];
    private volatile bool _watching;

    internal bool IsWatching => _watching;

    internal CloudHydrationSizeEvidence Sizes { get; } = new();

    internal void SetWatching(bool watching)
    {
        lock (_gate)
        {
            _watching = watching;
            if (!watching) { _probes.Clear(); }
        }
    }

    internal sealed class Probe
    {
        internal TaskCompletionSource<Receipt?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ActiveTransfers { get; set; } = 1;
    }

    internal sealed record Receipt(string Path, LocalCloudItemInspection After, bool SparseBitMayLag);

    internal Probe? Begin(CloudLocalFileBinding binding)
    {
        lock (_gate)
        {
            if (!_watching) { return null; }
            if (_probes.TryGetValue(binding, out Probe? existing) && existing.ActiveTransfers != 0)
            {
                // Overlapping transfers cannot independently identify which call
                // produced the transition. Keep the unresolved notification.
                existing.ActiveTransfers++;
                existing.Completion.TrySetResult(null);
                return existing;
            }
            if (_probes.Count >= MaximumProbes)
            {
                foreach (CloudLocalFileBinding completed in _probes.Where(pair => pair.Value.ActiveTransfers == 0).Select(pair => pair.Key).ToArray())
                { _probes.Remove(completed); }
                if (_probes.Count >= MaximumProbes) { return null; }
            }
            Probe probe = new();
            _probes[binding] = probe;
            return probe;
        }
    }

    internal static bool IsClean(LocalCloudItemInspection item) =>
        item.SynchronizationState == CloudSynchronizationState.InSync && item.ModifiedDataSize == 0 &&
        item.OnDiskDataSize.HasValue && item.OnDiskDataSize == item.ValidatedDataSize;

    internal void Complete(CloudLocalFileBinding binding, Probe probe, string path, LocalCloudItemInspection before,
        LocalCloudItemInspection? after)
    {
        Receipt? receipt = null;
        // Windows can finish hydration without advancing ChangeTime. Use the
        // residency transition as evidence and match the reported time exactly.
        if (after is { ContentAvailability: CloudContentAvailability.FullyAvailable, Attributes: { } current } &&
            before.Attributes is { } original && (original & RecallOnDataAccess) != 0 &&
            current == (original & ~ResidencyAttributes) && after.LocalBinding == binding && IsClean(after) &&
            after.ValidatedDataSize > before.ValidatedDataSize &&
            after.Length == before.Length && after.PinState == before.PinState &&
            after.CreationTime == before.CreationTime && after.LastWriteTime == before.LastWriteTime &&
            before.ChangeTime > 0 && after.ChangeTime >= before.ChangeTime &&
            after.PlaceholderIdentity.AsSpan().SequenceEqual(before.PlaceholderIdentity))
        {
            receipt = new(path, after, original.HasFlag(FileAttributes.SparseFile));
        }

        lock (_gate)
        {
            if (--probe.ActiveTransfers != 0) { return; }
            probe.Completion.TrySetResult(receipt);
            if (probe.Completion.Task.Result is null && _probes.TryGetValue(binding, out Probe? retained) && ReferenceEquals(retained, probe))
            { _probes.Remove(binding); }
        }
    }

    internal async ValueTask<bool> TryConsumeAsync(string path, LocalCloudItemInspection current, LocalAttributeChange notice,
        string? revision, Func<LocalCloudItemInspection> refresh, CancellationToken cancellationToken)
    {
        if (current is not { LocalBinding: { } binding, ContentAvailability: CloudContentAvailability.FullyAvailable } ||
            !CloudPlaceholderIdentity.TryDecode(current.PlaceholderIdentity, out CloudPlaceholderIdentity? identity) ||
            identity.RemoteRevision != revision || !IsClean(current))
        { return false; }

        Probe? probe;
        lock (_gate) { _probes.TryGetValue(binding, out probe); }
        if (probe is null) { return false; }

        Receipt? receipt;
        try
        {
            // Windows may deliver the notification before CfExecute returns on the provider
            // thread. That thread has no store dependency while the probe is outstanding.
            receipt = await probe.Completion.Task.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException) { return false; }
        if (receipt is null || !string.Equals(receipt.Path, path, StringComparison.OrdinalIgnoreCase) || !Matches(receipt, current, notice) ||
            !Matches(receipt, refresh(), notice)) { return false; }

        lock (_gate)
        {
            if (!_probes.TryGetValue(binding, out Probe? retained) || !ReferenceEquals(retained, probe)) { return false; }
            return _probes.Remove(binding);
        }
    }

    private static bool Matches(Receipt receipt, LocalCloudItemInspection current, LocalAttributeChange notice) =>
        current.ContentAvailability == CloudContentAvailability.FullyAvailable && IsClean(current) &&
        current.Attributes is { } attributes && attributes == receipt.After.Attributes &&
        (notice.Attributes == attributes || (receipt.SparseBitMayLag && notice.Attributes == (attributes | FileAttributes.SparseFile))) &&
        notice.PlaceholderState == current.PlaceholderState && current.PlaceholderState == receipt.After.PlaceholderState &&
        notice.Length == current.Length && current.Length == receipt.After.Length && current.PinState == receipt.After.PinState &&
        current.CreationTime == receipt.After.CreationTime && current.LastWriteTime == receipt.After.LastWriteTime &&
        notice.CreationTime == current.CreationTime?.ToFileTime() &&
        notice.LastWriteTime == current.LastWriteTime?.ToFileTime() && notice.ChangeTime == current.ChangeTime &&
        current.ChangeTime == receipt.After.ChangeTime && current.PlaceholderIdentity.AsSpan().SequenceEqual(receipt.After.PlaceholderIdentity);

    [SupportedOSPlatform("windows10.0.16299")]
    internal static LocalCloudItemInspection? TryInspect(string path, string root, long length, ReadOnlySpan<byte> identity)
    {
        try
        {
            using SafeFileHandle handle = WindowsFileMetadata.OpenMetadataReference(path);
            string actual = WindowsFileMetadata.ReadFinalPath(handle.DangerousGetHandle());
            if (!string.Equals(actual, path, StringComparison.OrdinalIgnoreCase)) { return null; }
            LocalCloudItemInspection item = CloudItemInspector.Inspect(handle, path, CloudItemKind.File, root);
            return item.Length == length && item.PlaceholderIdentity.AsSpan().SequenceEqual(identity) ? item : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or Win32Exception or UnauthorizedAccessException or
            InvalidOperationException or CloudFilesException or NotSupportedException)
        { return null; }
    }
}
