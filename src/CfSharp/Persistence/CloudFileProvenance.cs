using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

using CfSharp.Native;

using Microsoft.Win32.SafeHandles;

namespace CfSharp;

// Truncation can remove the placeholder tag without replacing the NTFS object.
// Keep proof from the identity projection, independent of the mutable path and revision.
internal static class CloudFileProvenance
{
    internal static string Name(Guid itemId) => $"cfsharp/namespace/files/{itemId:N}/binding/v1";

    internal static ValueTask RetainAsync(ICloudStateTransaction transaction, CloudPlaceholderIdentity identity,
        CloudLocalFileBinding? binding, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string name = Name(identity.ItemId);
        if (binding is null)
        {
            return transaction.Checkpoints.RemoveAsync(name, cancellationToken);
        }

        byte[] proof = Fingerprint(identity.ItemId, identity.RemoteId, binding);
        return transaction.Checkpoints.UpsertAsync(new(name, proof, now), cancellationToken);
    }

    internal static async ValueTask<bool> MatchesAsync(ICloudStateTransaction transaction, CloudItemState owner,
        CloudLocalFileBinding binding, long changeTime, CancellationToken cancellationToken)
    {
        CloudStateCheckpoint? proof = await transaction.Checkpoints.GetAsync(Name(owner.ItemId), cancellationToken)
            .ConfigureAwait(false);
        // The same NTFS object can lose its tag and be confirmed as another item.
        // Use the kernel observation time, never the arrival time of a queued notice.
        // Equal timestamps cannot establish which side of the projection it belongs to.
        return proof is not null && changeTime > proof.UpdatedAt.ToFileTime() &&
            proof.Value.Span.SequenceEqual(Fingerprint(owner.ItemId, owner.RemoteId, binding));
    }

    private static byte[] Fingerprint(Guid itemId, string remoteId, CloudLocalFileBinding binding)
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream, Encoding.UTF8);
        writer.Write(itemId.ToByteArray());
        writer.Write(remoteId);
        writer.Write(binding.VolumeSerialNumber);
        writer.Write(binding.SyncRootFileId.ToByteArray());
        writer.Write(binding.LocalFileId.ToByteArray());
        return SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }

    [SupportedOSPlatform("windows10.0.16299")]
    internal static CloudLocalFileBinding? TryCaptureMutation(CloudItem file, CloudPlaceholderIdentity identity, long expectedUsn)
    {
        if (expectedUsn <= 0) { return null; }
        try
        {
            using SafeFileHandle handle = WindowsFileMetadata.Open(file.FullPath);
            LocalCloudItemInspection native = CloudItemInspector.Inspect(handle, file.FullPath, CloudItemKind.File, file.SyncRootPath);
            // A path can already hold another placeholder with the same identity. For
            // creation or conversion, verify the returned USN on the inspected handle.
            if (native.LocalBinding is null || !native.PlaceholderIdentity.AsSpan().SequenceEqual(identity.Encode()) ||
                !CloudDirectoryStateProjection.SamePath(WindowsFileMetadata.ReadFinalPath(handle.DangerousGetHandle()), file.FullPath) ||
                WindowsFileUsn.Read(handle, expectedDirectory: false) != expectedUsn)
            {
                return null;
            }
            return native.LocalBinding;
        }
        catch (Exception error) when (error is Win32Exception or CloudFilesException or IOException or
            UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            // Existing batch creation supports storage without USN or complete file IDs.
            return null;
        }
    }
}
