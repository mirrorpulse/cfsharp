using System.Buffers.Binary;
using System.ComponentModel;

using CfSharp.Native;

using Microsoft.Win32.SafeHandles;

namespace CfSharp;

public sealed partial class CloudLocalChangeFeed
{
    private static readonly long FileTimeEpochTicks = DateTime.FromFileTimeUtc(0).Ticks;

    private enum SizeObservationDisposition { Content, CleanPlaceholder, CoveredByCreate, Unbound }

    private enum ContentEchoTarget { Unverified, OrdinaryFile, CleanPlaceholder }

    private sealed record SizeObservationBinding(CloudLocalFileBinding Local, CloudItemKind Kind,
        CloudPlaceholderIdentity? Placeholder, LocalSizeChange? ContentObservation = null);

    private sealed record StagedSizeObservation(CloudItemPath Path, SizeObservationBinding Binding,
        CloudOperationJournalEntry Entry) : IStagedObservation
    {
        public ValueTask PublishAsync(CloudLocalChangeFeed feed, CancellationToken cancellationToken)
        {
            feed.ValidateSizeObservationBinding(Path, Binding);
            return feed.CompleteValidatedObservationAsync(Entry.OperationId, Entry.Sequence, cancellationToken);
        }

        public void Dispose() { }
    }

    private SizeObservationDisposition InspectSizeObservation(CloudItemPath path, CloudItemState? owner, LocalSizeChange size,
        out SizeObservationBinding? binding)
    {
        binding = null;
        LocalSecurityChangeIdentity identity = size.Identity;
        CloudItemKind kind = identity.IsDirectory ? CloudItemKind.Directory : CloudItemKind.File;
        bool capturedPlaceholder = size.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            throw new CloudNamespaceObservationUncertainException(identity.IsDirectory);
        }
        try
        {
            using SafeFileHandle reference = WindowsFileMetadata.OpenMetadataReference(path.FullPath);
            if (!MatchesAttributePath(reference, path))
            {
                throw new CloudNamespaceObservationUncertainException(identity.IsDirectory);
            }
            LocalCloudItemInspection item = CloudItemInspector.Inspect(reference, path.FullPath, kind, _syncRootPath);
            // Match the notice to the current object before relying on a preceding
            // native creation or a recorded owner.
            if (NtfsFileId(item.LocalBinding) is not long fileId || unchecked((ulong)fileId) != identity.FileId ||
                item.LocalBinding?.VolumeSerialNumber != identity.VolumeSerialNumber ||
                item.LocalBinding.SyncRootFileId != identity.RootFileId ||
                capturedPlaceholder != item.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder) ||
                !MatchesAttributePath(reference, path))
            {
                throw new CloudNamespaceObservationUncertainException(identity.IsDirectory);
            }
            if (owner is null)
            {
                return size.FollowsNativeCreate && kind == CloudItemKind.File && !capturedPlaceholder
                    ? SizeObservationDisposition.CoveredByCreate
                    : SizeObservationDisposition.Unbound;
            }
            // Reusing an ordinary item's row requires a recorded FileId for this object.
            if (owner.IsTombstone || owner.Kind != kind || (!capturedPlaceholder && owner.LocalFileId is null) ||
                (owner.LocalFileId is long recorded && recorded != fileId))
            {
                throw new CloudNamespaceObservationUncertainException(identity.IsDirectory);
            }
            CloudPlaceholderIdentity? placeholder = null;
            // A revision ACK can advance the official row without rewriting the native
            // revision. Capture the actual native value for both publication checks.
            if (capturedPlaceholder &&
                (!CloudPlaceholderIdentity.TryDecode(item.PlaceholderIdentity, out placeholder) ||
                    placeholder.ItemId != owner.ItemId || placeholder.RemoteId != owner.RemoteId))
            {
                throw new CloudNamespaceObservationUncertainException(identity.IsDirectory);
            }
            if (kind != CloudItemKind.File || !capturedPlaceholder)
            {
                binding = new(item.LocalBinding, kind, placeholder);
                return SizeObservationDisposition.Content;
            }

            // Hydration can signal Size when allocation grows. Metadata changes can
            // already have cleared in-sync, so that flag alone cannot prove a data edit.
            // Keep last-write notifications independent, including overlapping writes.
            bool capturedInSync = size.PlaceholderState.HasFlag(CloudPlaceholderState.InSync);
            bool inSyncNow = item.SynchronizationState == CloudSynchronizationState.InSync;
            if (capturedInSync != inSyncNow || item.Length != size.Length ||
                (inSyncNow
                    ? item.ModifiedDataSize != 0 || item.OnDiskDataSize != item.ValidatedDataSize
                    : !MatchesSizeContentObservation(item, size)))
            {
                // The current dirty ranges may belong to a later write. Preserve the
                // original for reconciliation if its native timestamps disagree.
                throw new CloudNamespaceObservationUncertainException(isDirectory: false);
            }
            if (inSyncNow) { return SizeObservationDisposition.CleanPlaceholder; }

            binding = new(item.LocalBinding, kind, placeholder, size);
            return SizeObservationDisposition.Content;
        }
        catch (Win32Exception exception) when (kind == CloudItemKind.File && !capturedPlaceholder && exception.NativeErrorCode is 2 or 3)
        {
            return SizeObservationDisposition.Unbound;
        }
        catch (CloudNamespaceObservationUncertainException) when (kind == CloudItemKind.File && !capturedPlaceholder &&
            IsMissingSizeObservationPath(path.FullPath))
        {
            return SizeObservationDisposition.Unbound;
        }
        catch (Exception exception) when (exception is not CloudNamespaceObservationUncertainException &&
            exception is (CloudPathReparsePointException or CloudFilesException or Win32Exception or
                UnauthorizedAccessException or InvalidOperationException or IOException))
        {
            throw new CloudNamespaceObservationUncertainException(identity.IsDirectory, exception);
        }
    }

    private void ValidateSizeObservationBinding(CloudItemPath path, SizeObservationBinding binding)
    {
        bool isDirectory = binding.Kind == CloudItemKind.Directory;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            throw new CloudNamespaceObservationUncertainException(isDirectory);
        }
        try
        {
            using SafeFileHandle reference = WindowsFileMetadata.OpenMetadataReference(path.FullPath);
            LocalCloudItemInspection item = CloudItemInspector.Inspect(reference, path.FullPath, binding.Kind, _syncRootPath);
            // An in-place CFAPI update can change the cloud identity while preserving the NTFS file ID.
            bool sameIdentity = binding.Placeholder is null
                ? !item.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder)
                : CloudPlaceholderIdentity.TryDecode(item.PlaceholderIdentity, out CloudPlaceholderIdentity? current) &&
                    binding.Placeholder.Equals(current);
            if (item.LocalBinding == binding.Local && sameIdentity && MatchesAttributePath(reference, path) &&
                (binding.ContentObservation is not { } observation || MatchesSizeContentObservation(item, observation)))
            {
                return;
            }
        }
        catch (Exception exception) when (exception is CloudPathReparsePointException or CloudFilesException or
            Win32Exception or UnauthorizedAccessException or InvalidOperationException or IOException)
        {
            throw new CloudNamespaceObservationUncertainException(isDirectory, exception);
        }
        throw new CloudNamespaceObservationUncertainException(isDirectory);
    }

    private static bool MatchesSizeContentObservation(LocalCloudItemInspection item, LocalSizeChange size) =>
        item.SynchronizationState == CloudSynchronizationState.NotInSync &&
        item.Length == size.Length && item.ModifiedDataSize is > 0 &&
        size.LastWriteTime > 0 && item.LastWriteTime?.ToFileTime() == size.LastWriteTime &&
        size.ChangeTime > 0 && item.ChangeTime == size.ChangeTime;

    private static string AcknowledgedContentName(Guid itemId) => "cfsharp/local-content-ack/v1/" + itemId.ToString("N");

    private static async ValueTask<long> ReadAcknowledgedContentTimeAsync(ICloudStateTransaction transaction, string name,
        CancellationToken cancellationToken)
    {
        CloudStateCheckpoint? checkpoint = await transaction.Checkpoints.GetAsync(name, cancellationToken).ConfigureAwait(false);
        return checkpoint is null ? 0 : BinaryPrimitives.ReadInt64LittleEndian(checkpoint.Value.Span);
    }

    private static async ValueTask RecordAcknowledgedContentTimeAsync(ICloudStateTransaction transaction,
        CloudOperationJournalEntry operation, Guid itemId, CancellationToken cancellationToken)
    {
        // Use observation time so an edit that occurs while an upload is in flight
        // can still have a newer native timestamp when its separate notice arrives.
        string name = AcknowledgedContentName(itemId);
        long time = operation.CreatedAt.UtcTicks - FileTimeEpochTicks;
        if (time <= await ReadAcknowledgedContentTimeAsync(transaction, name, cancellationToken).ConfigureAwait(false)) { return; }
        byte[] value = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(value, time);
        await transaction.Checkpoints.UpsertAsync(new(name, value, DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
    }

    private ContentEchoTarget InspectContentEchoTarget(CloudItemPath path, CloudItemState? owner)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299)) { return ContentEchoTarget.Unverified; }
        try
        {
            using SafeFileHandle reference = WindowsFileMetadata.OpenMetadataReference(path.FullPath);
            LocalCloudItemInspection current = CloudItemInspector.Inspect(reference, path.FullPath, CloudItemKind.File);
            if (!MatchesAttributePath(reference, path)) { return ContentEchoTarget.Unverified; }
            if (!current.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder))
            {
                // The ordered rename may still be queued while its old path already
                // contains another file. A tracked owner requires a native ID match.
                bool matchesOwner = owner is null ||
                    (owner is { Kind: CloudItemKind.File, IsTombstone: false, LocalFileId: long expected } &&
                     NtfsFileId(CloudLocalFileBindingPlatform.TryRead(reference.DangerousGetHandle(), _syncRootPath)) == expected);
                return matchesOwner ? ContentEchoTarget.OrdinaryFile : ContentEchoTarget.Unverified;
            }
            if (current.SynchronizationState != CloudSynchronizationState.InSync || current.ModifiedDataSize != 0)
            {
                return ContentEchoTarget.Unverified;
            }
            if (owner is not null && (owner.IsTombstone || owner.Kind != CloudItemKind.File ||
                !CloudPlaceholderIdentity.TryDecode(current.PlaceholderIdentity, out CloudPlaceholderIdentity? identity) ||
                identity.ItemId != owner.ItemId || identity.RemoteId != owner.RemoteId ||
                (owner.LocalFileId is long recorded && recorded != current.LocalFileId)))
            {
                return ContentEchoTarget.Unverified;
            }
            return ContentEchoTarget.CleanPlaceholder;
        }
        catch (Exception exception) when (exception is CloudPathReparsePointException or CloudFilesException or
            Win32Exception or UnauthorizedAccessException or InvalidOperationException or IOException)
        {
            // A queued LastWrite can precede a rename whose filesystem change has
            // already taken effect. A missing path does not establish an ordinary file.
            return ContentEchoTarget.Unverified;
        }
    }

    private static bool IsMissingSizeObservationPath(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return true; }
        return false;
    }
}
