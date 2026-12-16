using CfSharp.Native;

using Microsoft.Win32.SafeHandles;

namespace CfSharp;

public sealed partial class CloudFileSystem
{
    internal async ValueTask<CloudDirectoryMoveProof> PrepareDirectoryMoveAsync(CloudDirectory source,
        CloudDirectory destination, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        string validatedName = CloudPlaceholderSpec.ValidateName(name);
        if (!destination.IsOwnedBy(this))
        {
            throw new ArgumentException("The destination must belong to this file system.", nameof(destination));
        }

        CloudDirectory target = destination.GetDirectory(validatedName);
        if (source.RelativePath.Length == 0 ||
            string.Equals(source.FullPath, target.FullPath, StringComparison.Ordinal) ||
            IsStrictDescendant(target.FullPath, source.FullPath))
        {
            throw new InvalidOperationException("The sync root, same path, or descendant cannot be selected for a move.");
        }

        using CloudFileSystemOperationLease operation = await AcquireOperationAsync(
            [CloudItemOperationScope.Subtree(source.FullPath), CloudItemOperationScope.Subtree(target.FullPath)],
            cancellationToken).ConfigureAwait(false);
        if (!CloudItemInspector.Inspect(destination.FullPath, CloudItemKind.Directory).Exists)
        {
            throw new DirectoryNotFoundException("The destination parent does not exist.");
        }

        target = ResolveDirectoryMoveTarget(destination, validatedName);
        return await PrepareDirectoryMoveCoreAsync(source, target, operation, cancellationToken).ConfigureAwait(false);
    }

    private CloudDirectory ResolveDirectoryMoveTarget(CloudDirectory destination, string name) =>
        (CloudDirectory)CreateItemReference(Path.GetRelativePath(SyncRootPath,
            Path.Combine(ReadDirectoryMovePath(destination), name)), CloudItemKind.Directory);

    private async ValueTask<RemoteDirectoryMoveIntent?> ReadRemoteDirectoryMoveIntentAsync(string name,
        CloudRemoteChange change, bool? preserveContent, CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        return await ReadRemoteDirectoryMoveIntentCoreAsync(transaction.Checkpoints, name, change, preserveContent, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask<RemoteDirectoryMoveIntent?> ReadRemoteDirectoryMoveIntentCoreAsync(
        ICloudCheckpointRepository checkpoints, string name, CloudRemoteChange change, bool? preserveContent, CancellationToken cancellationToken)
    {
        CloudStateCheckpoint? checkpoint = await checkpoints.GetAsync(name, cancellationToken).ConfigureAwait(false);
        if (checkpoint is null)
        {
            return null;
        }

        RemoteDirectoryMoveIntent intent = RemoteDirectoryMoveIntent.Decode(checkpoint.Value.Span);
        if (preserveContent.HasValue && intent.PreserveContent != preserveContent.Value)
        {
            throw new InvalidDataException("The remote directory move preparation does not match the requested preservation policy.");
        }

        CloudDirectoryMoveProof proof = intent.Proof;
        CloudPlaceholderIdentity identity = CloudPlaceholderIdentity.Decode(proof.ExpectedPlaceholderIdentity.Span);
        if (identity.RemoteId != change.RemoteId || (change.ItemId.HasValue && change.ItemId != proof.RootItemId) ||
            !CloudDirectoryStateProjection.SamePath(proof.SourceRelativePath, change.PreviousRelativePath!) ||
            !CloudDirectoryStateProjection.SamePath(proof.DestinationRelativePath, change.RelativePath) ||
            Path.GetFileName(proof.DestinationRelativePath) != Path.GetFileName(change.RelativePath))
        {
            throw new InvalidDataException("The directory move preparation does not match this remote batch entry.");
        }

        return intent;
    }

    private async ValueTask BeginRemoteDirectoryMoveResolutionAsync(ICloudStateStore store, Guid conflictId,
        CancellationToken cancellationToken)
    {
        using IDisposable publication = await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false);
        await using ICloudStateTransaction transaction = await store.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string name = RemoteMoveIntent.DirectoryResolutionName(conflictId);
        if (await transaction.Checkpoints.GetAsync(name, cancellationToken).ConfigureAwait(false) is not null) { return; }

        CloudStateCheckpoint evidence = await transaction.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryConflictName(conflictId),
            cancellationToken).ConfigureAwait(false) ?? throw new InvalidDataException("The directory move conflict lost its original preparation.");
        // Commit before calling Windows. The active directory move prefix also holds the
        // feed's reconciliation acknowledgement across a crash in the rename or projection.
        await transaction.Checkpoints.UpsertAsync(new(name, evidence.Value.Span, DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        _metadataEchoAuthority.TrackReconciliationChange();
        await CommitAndSignalLocalChangeFeedAsync(transaction, cancellationToken).ConfigureAwait(false);
    }

    private static string ReadDirectoryMovePath(CloudDirectory directory)
    {
        using SafeFileHandle guard = WindowsFileMetadata.Open(directory.FullPath, preventDelete: true);
        string actualPath = WindowsFileMetadata.ReadFinalPath(guard.DangerousGetHandle());
        if (!string.Equals(actualPath, directory.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The native directory is outside the requested namespace path.");
        }

        // References may vary in parent casing. Preserve the requested child name separately:
        // normalizing the whole target would erase an intended case-only leaf rename.
        return actualPath;
    }

    private async ValueTask<CloudDirectoryMoveProof> PrepareDirectoryMoveCoreAsync(CloudDirectory source,
        CloudDirectory target, CloudFileSystemOperationLease operation, CancellationToken cancellationToken,
        RemoteDirectoryMove? remoteMove = null, RemoteDirectoryMoveParent? targetParent = null)
    {
        // A metadata-only no-delete guard stabilizes this object during preparation. It does not
        // freeze descendant writes or placeholder identity changes and is never CFAPI protection.
        using SafeFileHandle guard = WindowsFileMetadata.Open(source.FullPath, preventDelete: true);
        DirectoryNativeObservation captured = CloudDirectoryMoveEvidence.Capture(guard.DangerousGetHandle(), SyncRootPath);
        if (!string.Equals(captured.ActualPath, source.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The captured directory is outside the requested namespace path.");
        }

        if (remoteMove?.Source is { } expected && (captured.Binding != expected.LocalBinding ||
            !captured.Identity.AsSpan().SequenceEqual(expected.PlaceholderIdentity.Span)))
        {
            if (remoteMove.ForceApply)
            {
                throw new RemoteDirectoryMoveConflictException(CloudRemoteConflictReason.Move);
            }
            throw new IOException("The source changed before the remote directory move was prepared.");
        }

        CloudPlaceholderIdentity identity = CloudPlaceholderIdentity.Decode(captured.Identity);
        await using ICloudStateTransaction transaction = await operation.StateStore.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        CloudItemState? root = await transaction.Items.GetByItemIdAsync(identity.ItemId, cancellationToken).ConfigureAwait(false);
        if (root is null || root.IsTombstone || root.Kind != CloudItemKind.Directory ||
            !string.Equals(root.RelativePath.Replace('/', '\\'), source.RelativePath.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase) ||
            root.RemoteId != identity.RemoteId)
        {
            throw new InvalidOperationException("The native directory identity does not match its live durable source.");
        }

        Guid scope = await CloudDirectoryMoveEvidence.GetScopeAsync(transaction, create: true, cancellationToken).ConfigureAwait(false);
        string actualSourceRelativePath = Path.GetRelativePath(SyncRootPath, captured.ActualPath);
        CloudDirectoryMoveProof proof = new(Guid.NewGuid(), scope, actualSourceRelativePath, target.RelativePath,
            root.ItemId, captured.Binding, captured.Identity);
        IReadOnlyList<CloudItemState> members = await transaction.Items.ListSubtreeAsync(source.RelativePath, cancellationToken).ConfigureAwait(false);
        members = CloudDirectoryStateProjection.CurrentGenerations(members);
        await CloudDirectoryMoveEvidence.PrepareAsync(transaction, proof, members, cancellationToken).ConfigureAwait(false);
        // The bounded pair index selects the latest preparation for legacy MoveTo retry. It may
        // change without overwriting any immutable proof, member manifest, or completion receipt.
        await transaction.Checkpoints.UpsertAsync(new CloudStateCheckpoint(
            CloudDirectoryMoveEvidence.IntentName(proof.SourceRelativePath, proof.DestinationRelativePath),
            proof.Encode(), DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        if (remoteMove?.Request is { } request)
        {
            string remoteName = RemoteMoveIntent.DirectoryName(request.Batch.BatchId, request.EntryIndex);
            if (await transaction.Checkpoints.GetAsync(remoteName, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new InvalidOperationException("A remote directory move must reuse its original preparation.");
            }
            RemoteDirectoryMoveIntent intent = new(proof, request.Options.PreserveUnsynchronizedLocalContent, remoteMove.ForceApply,
                targetParent ?? throw new InvalidOperationException("A remote directory move requires target parent evidence."));
            await transaction.Checkpoints.UpsertAsync(new(remoteName, intent.Encode(), DateTimeOffset.UtcNow),
                cancellationToken).ConfigureAwait(false);
            await transaction.Checkpoints.UpsertAsync(new(RemoteDirectoryMoveRevision.Name(proof.ProofId),
                RemoteDirectoryMoveRevision.Before(root.RemoteRevision), DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        }
        if (!captured.Matches(CloudDirectoryMoveEvidence.Capture(guard.DangerousGetHandle(), SyncRootPath)))
        {
            throw new InvalidOperationException("The native directory changed during preparation.");
        }

        try
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (!captured.Matches(CloudDirectoryMoveEvidence.Capture(guard.DangerousGetHandle(), SyncRootPath)))
            {
                throw new InvalidOperationException("The native directory changed after preparation committed; capture a new proof.");
            }
        }
        catch (CloudDirectoryEvidenceUnavailableException exception) when (remoteMove is not null)
        {
            // The preparation may already be durable. Keep the batch at this entry so
            // replay can authenticate it rather than recording a preparation conflict.
            throw new IOException("Replay the original remote move after the directory preparation commit was attempted.", exception);
        }

        return proof;
    }
}
