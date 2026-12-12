using System.Buffers.Binary;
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
    private const int FingerprintLength = SHA256.HashSizeInBytes;
    private const int ProofLength = FingerprintLength + 16 + sizeof(long);
    private static readonly Guid RuntimeId = Guid.NewGuid();
    private static long s_order;

    internal static long NextOrder() => Interlocked.Increment(ref s_order);

    internal static string Name(Guid itemId) => $"cfsharp/namespace/files/{itemId:N}/binding/v2";

    internal static async ValueTask RetainAsync(ICloudStateTransaction transaction, CloudPlaceholderIdentity identity,
        CloudLocalFileBinding? binding, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string name = Name(identity.ItemId);
        if (binding is null)
        {
            await transaction.Checkpoints.RemoveAsync(name, cancellationToken).ConfigureAwait(false);
            return;
        }

        byte[] fingerprint = Fingerprint(identity.ItemId, identity.RemoteId, binding);
        CloudStateCheckpoint? existing = await transaction.Checkpoints.GetAsync(name, cancellationToken).ConfigureAwait(false);
        // Replaying an existing projection must not invalidate observations already in flight.
        if (existing?.Value.Length == ProofLength && existing.Value.Span[..FingerprintLength].SequenceEqual(fingerprint))
        { return; }

        byte[] proof = new byte[ProofLength];
        fingerprint.CopyTo(proof, 0);
        RuntimeId.TryWriteBytes(proof.AsSpan(FingerprintLength));
        BinaryPrimitives.WriteInt64LittleEndian(proof.AsSpan(ProofLength - sizeof(long)), NextOrder());
        await transaction.Checkpoints.UpsertAsync(new(name, proof, now), cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<bool> MatchesAsync(ICloudStateTransaction transaction, CloudItemState owner,
        CloudLocalFileBinding binding, long readBoundary, long feedCreated, CancellationToken cancellationToken)
    {
        if (readBoundary <= 0) { return false; }
        CloudStateCheckpoint? proof = await transaction.Checkpoints.GetAsync(Name(owner.ItemId), cancellationToken)
            .ConfigureAwait(false);
        if (proof?.Value.Length != ProofLength ||
            !proof.Value.Span[..FingerprintLength].SequenceEqual(Fingerprint(owner.ItemId, owner.RemoteId, binding)))
        { return false; }

        // A native subscription cannot survive its owning process. A projection from
        // a previous runtime requires a fresh read after the store owner opened the
        // feed. Within one runtime the order also covers owner and feed restarts.
        Guid runtime = new(proof.Value.Span.Slice(FingerprintLength, 16));
        long projected = BinaryPrimitives.ReadInt64LittleEndian(proof.Value.Span[^sizeof(long)..]);
        return runtime != Guid.Empty && projected > 0 &&
            readBoundary > (runtime == RuntimeId ? projected : feedCreated);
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
