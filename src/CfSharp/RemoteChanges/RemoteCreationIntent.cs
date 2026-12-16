using System.Security.Cryptography;
using System.Text;

namespace CfSharp;

internal sealed record RemoteCreationIntent(
    string RelativePath, CloudItemKind Kind, CloudPlaceholderIdentity Identity, byte[] Fingerprint, bool Committed,
    Guid StoreScope = default, string? RootPath = null, IReadOnlyList<RemoteNamespaceObject>? Parents = null,
    RemoteNamespaceObject? CreatedObject = null, bool PreserveContent = true,
    CloudRemoteConflictDecision? Resolution = null, uint? Attributes = null, byte[]? LocalOperationsFingerprint = null,
    bool? NativeCreateStarted = null, Guid? ResolutionConflictId = null, RemoteCreationBatchOwner? BatchOwner = null)
{
    internal const string Prefix = "cfsharp/remote-creation/v1";
    internal const string ObservationsPrefix = "cfsharp/remote-creation-observations/v1";
    internal const string CreatedObservationsPrefix = ObservationsPrefix + "/Create/";
    private const string ReconciledPrefix = "cfsharp/remote-creation-reconciled/v1";
    private static ReadOnlySpan<byte> EchoMarker => "cfsharp-create/v1:"u8;

    internal static string Name(CloudRemoteChange change) => Prefix + "/" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(change.RemoteId + "\0" + change.ChangeId)));

    internal static string ReconciledName(CloudRemoteChange change) => ReconciledPrefix + "/change" + Name(change)[Prefix.Length..];

    internal static string ReconciledItemName(Guid itemId) => ReconciledPrefix + "/item/" + itemId.ToString("N");

    internal static string ReconciledRemoteName(string remoteId) => ReconciledPrefix + "/remote/" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(remoteId)));

    internal static string IdentityConflictName(string batchId, int index) => "cfsharp/remote-identity-conflict/v1/" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(batchId))) + "/" +
        index.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal static byte[] GetFingerprint(CloudRemoteChange change) =>
        new CloudRemoteChangeBatch("creation", Array.Empty<byte>(), [change], Array.Empty<byte>()).Fingerprint.ToArray();

    internal CloudRemoteChange EffectiveChange(CloudRemoteChange original) => Resolution is null ? original :
        new(Resolution == CloudRemoteConflictDecision.KeepBoth ? original.ChangeId + ":keep-both" : original.ChangeId,
            original.Kind, Identity.RemoteId, original.RemoteRevision, original.ItemKind, RelativePath,
            Resolution == CloudRemoteConflictDecision.KeepBoth ? Identity.ItemId : original.ItemId,
            previousRemoteRevision: null,
            previousRelativePath: Resolution == CloudRemoteConflictDecision.KeepBoth ? null : original.PreviousRelativePath,
            original.Length, original.Metadata, original.CursorAfter);

    internal byte[] Encode()
    {
        // A zero ID identifies an inline resolver. Null means an older record carried
        // no provenance, or no resolver was involved.
        if (ResolutionConflictId.HasValue && (Resolution is null || !NativeCreateStarted.HasValue || Parents is null))
        {
            throw new InvalidDataException("The creation lacks a resolution to bind to this conflict.");
        }
        if (BatchOwner is { } owner && (Parents is null || !NativeCreateStarted.HasValue ||
            ResolutionConflictId.GetValueOrDefault() != Guid.Empty || Resolution.HasValue != ResolutionConflictId.HasValue ||
            owner.EntryIndex < 0 || owner.Fingerprint.Length != 32))
        {
            throw new InvalidDataException("The creation has invalid original batch ownership.");
        }
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream, CloudDirectoryEvidenceCodec.Utf8, leaveOpen: true);
        writer.Write(BatchOwner is not null ? 7 : Parents is null ? 1 : ResolutionConflictId.HasValue ? 6 : NativeCreateStarted.HasValue ? 5 : 4);
        writer.Write(RelativePath);
        writer.Write((int)Kind);
        writer.Write(Committed);
        writer.Write(Fingerprint.Length);
        writer.Write(Fingerprint);
        byte[] identity = Identity.Encode();
        writer.Write(identity.Length);
        writer.Write(identity);
        if (Parents is not null)
        {
            writer.Write(StoreScope.ToByteArray());
            writer.Write(RootPath!);
            writer.Write(PreserveContent);
            writer.Write(Parents.Count);
            foreach (RemoteNamespaceObject parent in Parents) { RemoteNamespaceEvidence.WriteObject(writer, parent); }
            writer.Write(CreatedObject is not null);
            if (CreatedObject is not null)
            {
                RemoteNamespaceEvidence.WriteObject(writer, CreatedObject);
                writer.Write(Attributes ?? throw new InvalidDataException("The creation receipt lacks its original attributes."));
            }
            writer.Write(Resolution is null ? -1 : (int)Resolution.Value);
            if (LocalOperationsFingerprint is not { Length: 32 }) { throw new InvalidDataException("The creation preparation lacks its local journal binding."); }
            writer.Write(LocalOperationsFingerprint);
            if (NativeCreateStarted is bool started) { writer.Write(started); }
            if (BatchOwner is { } batch)
            {
                writer.Write(batch.EntryIndex);
                writer.Write(batch.Fingerprint);
            }
            else if (ResolutionConflictId is Guid conflictId) { writer.Write(conflictId.ToByteArray()); }
        }
        long preparedLength = stream.Length;
        if (Parents is not null && CreatedObject is null)
        {
            if (Parents.Count is < 1 or > 1024) { throw new InvalidDataException("Invalid creation parent count."); }
            // Reserve the entire future native receipt before an irreversible creation. Native
            // bindings/timestamps have fixed widths; guarded parents supply their actual spelling.
            // This sizing object is discarded and never becomes durable ownership evidence.
            string parent = Parents.MaxBy(value => value.RelativePath.Length)!.RelativePath;
            RemoteNamespaceEvidence.WriteObject(writer, new(Path.Combine(parent, Path.GetFileName(RelativePath)),
                Parents[0].Binding, identity, 0, 0, 0));
            writer.Write(0U);
        }
        if (stream.Length > 4 * 1024 * 1024) { throw new InvalidDataException("The creation evidence exceeds its bounded size including native receipt capacity."); }
        stream.SetLength(preparedLength);
        return stream.ToArray();
    }

    internal static RemoteCreationIntent Decode(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            if (bytes.Length is < 20 or > 4 * 1024 * 1024)
            {
                throw new InvalidDataException("Invalid creation evidence length.");
            }
            using MemoryStream stream = new(bytes.ToArray(), writable: false);
            using BinaryReader reader = new(stream, CloudDirectoryEvidenceCodec.Utf8);
            int version = reader.ReadInt32();
            if (version is < 1 or > 7)
            {
                throw new InvalidDataException("Unsupported remote creation intent version.");
            }

            string path = CloudRemotePathValidation.Canonicalize(reader.ReadString(), "path");
            CloudItemKind kind = CloudStateModelValidation.RequireDefined((CloudItemKind)reader.ReadInt32(), "kind");
            bool committed = reader.ReadBoolean();
            int fingerprintLength = reader.ReadInt32();
            if (fingerprintLength != 32)
            {
                throw new InvalidDataException("Invalid creation fingerprint length.");
            }

            byte[] fingerprint = reader.ReadBytes(fingerprintLength);
            int identityLength = reader.ReadInt32();
            if (identityLength <= 0 || identityLength > 4096 || identityLength > stream.Length - stream.Position)
            {
                throw new InvalidDataException("Invalid creation identity length.");
            }

            CloudPlaceholderIdentity identity = CloudPlaceholderIdentity.Decode(reader.ReadBytes(identityLength));
            Guid scope = default;
            string? root = null;
            RemoteNamespaceObject[]? parents = null;
            RemoteNamespaceObject? created = null;
            bool preserve = true;
            CloudRemoteConflictDecision? resolution = null;
            uint? attributes = null;
            byte[]? operations = null;
            if (version >= 2)
            {
                scope = CloudDirectoryEvidenceCodec.ReadGuid(reader);
                root = reader.ReadString();
                preserve = reader.ReadBoolean();
                int count = reader.ReadInt32();
                if (scope == Guid.Empty || !Path.IsPathFullyQualified(root) || count is < 1 or > 1024)
                {
                    throw new InvalidDataException("Invalid creation ancestry evidence.");
                }
                parents = new RemoteNamespaceObject[count];
                for (int index = 0; index < count; index++) { parents[index] = RemoteNamespaceEvidence.ReadObject(reader); }
                created = reader.ReadBoolean() ? RemoteNamespaceEvidence.ReadObject(reader) : null;
                if (version >= 4 && created is not null) { attributes = reader.ReadUInt32(); }
                if ((committed && created is null) || (created is not null &&
                    (created.RelativePath.Length == 0 || !created.Identity.AsSpan().SequenceEqual(identity.Encode()))) ||
                    parents.Select(parent => parent.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != count)
                {
                    throw new InvalidDataException("Invalid original creation object evidence.");
                }
            }
            if (version >= 3)
            {
                int decision = reader.ReadInt32();
                if (decision != -1 && decision != (int)CloudRemoteConflictDecision.KeepRemote && decision != (int)CloudRemoteConflictDecision.KeepBoth)
                {
                    throw new InvalidDataException("Invalid durable creation authorization.");
                }
                resolution = decision == -1 ? null : (CloudRemoteConflictDecision)decision;
                if (resolution.HasValue && preserve) { throw new InvalidDataException("A creation authorization has inconsistent preservation policy."); }
            }
            if (version >= 4)
            {
                operations = reader.ReadBytes(32);
                if (operations.Length != 32) { throw new InvalidDataException("Invalid creation journal binding length."); }
            }
            // An older intent without a receipt carries no proof that native creation never started.
            byte? attempt = version >= 5 ? reader.ReadByte() : null;
            if (attempt > 1 || (attempt == 0 && (committed || created is not null)))
            {
                throw new InvalidDataException("The creation attempt state is invalid.");
            }
            bool? nativeCreateStarted = attempt.HasValue ? attempt == 1 : null;
            // A batch-owned resolution is inline. Standalone conflict IDs use version 6.
            Guid? conflictId = version == 6 ? new Guid(reader.ReadBytes(16)) :
                version == 7 && resolution.HasValue ? Guid.Empty : null;
            if (conflictId.HasValue && resolution is null)
            { throw new InvalidDataException("The creation conflict has no original resolution."); }
            RemoteCreationBatchOwner? batch = version == 7 ? new(reader.ReadInt32(), reader.ReadBytes(32)) : null;
            if (batch is { } owner && (owner.EntryIndex < 0 || owner.Fingerprint.Length != 32))
            { throw new InvalidDataException("The creation has invalid original batch ownership."); }
            if (stream.Position != stream.Length || fingerprint.Length != 32)
            {
                throw new InvalidDataException("Invalid creation evidence boundary.");
            }
            return new(path, kind, identity, fingerprint, committed, scope, root, parents, created, preserve, resolution, attributes, operations,
                nativeCreateStarted, conflictId, batch);
        }
        catch (Exception exception) when (exception is EndOfStreamException or ArgumentException or NotSupportedException or FormatException)
        {
            throw new InvalidDataException("The remote creation intent is corrupt.", exception);
        }
    }

    internal static byte[] EchoPayload(CloudPlaceholderIdentity identity) =>
        [.. EchoMarker, .. identity.Encode()];

    internal static bool IsCreationEcho(CloudEchoSuppressionState suppression) =>
        suppression.Payload.Span.StartsWith(EchoMarker);

    internal static CloudPlaceholderIdentity EchoIdentity(CloudEchoSuppressionState suppression) =>
        CloudPlaceholderIdentity.Decode(suppression.Payload.Span[EchoMarker.Length..]);
}

internal sealed record RemoteCreationBatchOwner(int EntryIndex, byte[] Fingerprint)
{
    internal bool Matches(CloudRemoteChangeBatch batch, int entryIndex) =>
        EntryIndex == entryIndex && Fingerprint.AsSpan().SequenceEqual(batch.Fingerprint.Span);
}
