using System.ComponentModel;

namespace CfSharp;

public sealed partial class CloudFileSystem
{
    private const string ConflictDismissalPrefix = "cfsharp/remote-conflict-dismissals/v1";

    /// <summary>Preserves current local content and durably dismisses one unresolved remote conflict.</summary>
    /// <param name="conflictId">The stable identifier returned by remote batch application.</param>
    /// <param name="cancellationToken">Cancels admission or the transaction before its commit point.</param>
    /// <returns>A durable dismissal, a previous dismissal, or an identifier not known to this API.</returns>
    /// <exception cref="ArgumentException">The identifier is empty.</exception>
    /// <exception cref="InvalidOperationException">The file system has not started.</exception>
    /// <exception cref="InvalidDataException">The conflict envelope, dismissal receipt, or directory move proof is unsupported or corrupt.</exception>
    /// <exception cref="IOException">The namespace could not be verified during inspection of an unstarted standalone creation.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">Windows rejected a native metadata query during that inspection.</exception>
    /// <remarks>
    /// Requires a started Windows file system and a transactional state store. Safe for concurrent
    /// callers. Dismissal is ordered with remote apply, resolution, and managed namespace changes,
    /// and admitted against disposal. The conflict removal and receipt commit atomically. Receipts
    /// persist across restart without automatic expiry. Storage errors propagate and permit retry. No native mutation, upload,
    /// batch-cursor advance, or local-operation acknowledgement occurs. KeepLocal retains its
    /// existing unresolved semantics. A later remote change may create a new conflict. NotFound
    /// does not claim that an unknown identifier was successfully resolved by some other action.
    /// Dismissing an interrupted metadata resolution closes its recovery evidence. Any pending
    /// local observations and their full reconciliation requirements are preserved.
    /// Dismissing an interrupted standalone creation retires its preparation for this conflict.
    /// If native creation may have run or a placeholder was verified to share its item or remote ID,
    /// the evidence and creation identity protections persist and the feed requires a new full rescan.
    /// Dismissing an unfinished file or directory move resolution leaves both paths protected until full reconciliation.
    /// Dismissing a directory move conflict retires its unfinished path index when it still identifies
    /// that conflict's preparation. Completed evidence and other preparations remain available.
    /// </remarks>
    public async ValueTask<CloudRemoteConflictDismissalStatus> DismissRemoteConflictAsync(
        Guid conflictId,
        CancellationToken cancellationToken = default)
    {
        if (conflictId == Guid.Empty)
        {
            throw new ArgumentException("The conflict identifier cannot be empty.", nameof(conflictId));
        }

        EnsureStarted();
        await _remoteApplyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Directory preparations and their completion receipts can also be published by
            // local namespace operations. Order dismissal with those writers and the feed.
            using CloudFileSystemOperationLease operation = await AcquireOperationCoreAsync(
                [CloudItemOperationScope.Subtree(SyncRootPath)], protectNamespace: false, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            using IDisposable publication = await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false);
            await using ICloudStateTransaction transaction = await operation.StateStore
                .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            string receiptName = ConflictDismissalPrefix + "/" + conflictId.ToString("N");
            CloudStateCheckpoint? receipt = await transaction.Checkpoints.GetAsync(receiptName, cancellationToken)
                .ConfigureAwait(false);
            if (receipt is not null)
            {
                if (!receipt.Value.Span.SequenceEqual(new byte[] { 1 }))
                {
                    throw new InvalidDataException($"The dismissal receipt for '{conflictId}' is unsupported.");
                }

                return CloudRemoteConflictDismissalStatus.AlreadyDismissed;
            }

            CloudConflictState? conflict = await transaction.Conflicts.GetAsync(conflictId, cancellationToken)
                .ConfigureAwait(false);
            if (conflict is null)
            {
                return CloudRemoteConflictDismissalStatus.NotFound;
            }

            // Only dismiss a valid remote envelope. Arbitrary custom/local conflict payloads
            // must not be silently removed by a remote-only API.
            CloudRemoteConflict remote = await DecodeRemoteConflictAsync(conflict, transaction, cancellationToken).ConfigureAwait(false);
            bool signalFeed = remote.Change.Kind is CloudRemoteChangeKind.FileUpsert or CloudRemoteChangeKind.DirectoryUpsert &&
                await DismissRemoteCreationResolutionAsync(transaction, remote.Change, conflictId, cancellationToken).ConfigureAwait(false);
            if (remote.Change.Kind == CloudRemoteChangeKind.MetadataUpdate)
            {
                await DismissRemoteMetadataEvidenceAsync(transaction.Checkpoints, conflictId, cancellationToken).ConfigureAwait(false);
            }
            if (remote.Change.Kind == CloudRemoteChangeKind.Move)
            {
                if (remote.Change.ItemKind == CloudItemKind.Directory)
                {
                    signalFeed = await DismissRemoteDirectoryMoveEvidenceAsync(transaction, conflictId, remote.Reason, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    signalFeed = await DismissRemoteFileMoveEvidenceAsync(transaction, conflictId, cancellationToken).ConfigureAwait(false);
                }
            }
            await transaction.Checkpoints.UpsertAsync(
                new CloudStateCheckpoint(receiptName, new byte[] { 1 }, DateTimeOffset.UtcNow), cancellationToken)
                .ConfigureAwait(false);
            await transaction.Conflicts.RemoveAsync(conflictId, cancellationToken).ConfigureAwait(false);
            if (signalFeed)
            {
                await CommitAndSignalLocalChangeFeedAsync(transaction, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            return CloudRemoteConflictDismissalStatus.Dismissed;
        }
        finally
        {
            _remoteApplyGate.Release();
        }
    }

    private async ValueTask<bool> DismissRemoteDirectoryMoveEvidenceAsync(ICloudStateTransaction transaction,
        Guid conflictId, CloudRemoteConflictReason reason, CancellationToken cancellationToken)
    {
        ICloudCheckpointRepository checkpoints = transaction.Checkpoints;
        string resolutionName = RemoteMoveIntent.DirectoryResolutionName(conflictId);
        string conflictName = RemoteMoveIntent.DirectoryConflictName(conflictId);
        CloudStateCheckpoint? resolution = await checkpoints.GetAsync(resolutionName, cancellationToken).ConfigureAwait(false);
        CloudStateCheckpoint? saved = resolution ?? await checkpoints.GetAsync(conflictName, cancellationToken).ConfigureAwait(false);
        if (saved is null)
        {
            return false;
        }

        CloudDirectoryMoveProof proof = RemoteDirectoryMoveIntent.Decode(saved.Value.Span).Proof;
        bool needsRescan = resolution is not null ||
            (reason is CloudRemoteConflictReason.Move or CloudRemoteConflictReason.Metadata or CloudRemoteConflictReason.PathCollision &&
                proof.SourceRelativePath != proof.DestinationRelativePath &&
                await checkpoints.GetAsync(CloudDirectoryMoveEvidence.ReceiptName(proof.ProofId), cancellationToken).ConfigureAwait(false) is null &&
                IsLegacyDirectoryMoveAtDestination(proof));
        if (needsRescan)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            CloudItemState? owner = await transaction.Items.GetByItemIdAsync(proof.RootItemId, cancellationToken).ConfigureAwait(false);
            await CloudLocalChangeFeed.RetainMetadataObservationProtectionAsync(transaction, proof.SourceRelativePath, owner,
                originalItemId: null, now, cancellationToken).ConfigureAwait(false);
            await CloudLocalChangeFeed.RetainMetadataObservationProtectionAsync(transaction, proof.DestinationRelativePath, owner,
                originalItemId: null, now, cancellationToken).ConfigureAwait(false);
            await CloudLocalChangeFeed.RetainFullRescanRequirementAsync(transaction, now, cancellationToken).ConfigureAwait(false);
            _metadataEchoAuthority.TrackReconciliationChange();
        }
        if (resolution is not null)
        {
            await checkpoints.RemoveAsync(resolutionName, cancellationToken).ConfigureAwait(false);
        }
        await RetireUnfinishedDirectoryMoveIndexAsync(checkpoints, proof, cancellationToken).ConfigureAwait(false);
        await checkpoints.RemoveAsync(RemoteDirectoryMoveRevision.Name(proof.ProofId), cancellationToken).ConfigureAwait(false);
        await checkpoints.RemoveAsync(conflictName, cancellationToken).ConfigureAwait(false);
        return needsRescan;
    }

    private bool IsLegacyDirectoryMoveAtDestination(CloudDirectoryMoveProof proof)
    {
        // Older versions can leave the original object at its destination with only the
        // conflict's pre-move proof. Check the guarded path without projecting durable state.
        string path = CloudItemPathResolver.ResolveLexically(SyncRootPath, proof.DestinationRelativePath, allowRoot: false).FullPath;
        try
        {
            using CloudPathHandleLease parents = CloudPathHandleLease.OpenDirectoryChain(SyncRootPath, Path.GetDirectoryName(path)!,
                protectRename: true, allowSyncRootReparsePoint: false);
            DirectoryNativeObservation? target = TryObserveDirectory(path, SyncRootPath);
            return target is not null && MatchesProof(target, proof) &&
                Path.GetRelativePath(SyncRootPath, target.ActualPath) == proof.DestinationRelativePath;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or InvalidDataException or
            IOException or Win32Exception or CloudFilesException or UnauthorizedAccessException or NotSupportedException)
        {
            // Independent occupancy and inaccessible paths cannot prove a legacy rename.
            return false;
        }
    }

    private static async ValueTask RetireUnfinishedDirectoryMoveIndexAsync(ICloudCheckpointRepository checkpoints,
        CloudDirectoryMoveProof proof, CancellationToken cancellationToken)
    {
        string indexName = CloudDirectoryMoveEvidence.IntentName(proof.SourceRelativePath, proof.DestinationRelativePath);
        CloudStateCheckpoint? indexed = await checkpoints.GetAsync(indexName, cancellationToken).ConfigureAwait(false);
        // A completed move still needs its index for late rename notifications. A later
        // preparation can also have replaced this index with its own independent proof.
        if (indexed is not null && indexed.Value.Span.SequenceEqual(proof.Encode()) &&
            await checkpoints.GetAsync(CloudDirectoryMoveEvidence.ReceiptName(proof.ProofId), cancellationToken).ConfigureAwait(false) is null)
        {
            await checkpoints.RemoveAsync(indexName, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> DismissRemoteFileMoveEvidenceAsync(ICloudStateTransaction transaction, Guid conflictId,
        CancellationToken cancellationToken)
    {
        string resolutionName = RemoteMoveIntent.FileResolutionName(conflictId);
        CloudStateCheckpoint? resolution = await transaction.Checkpoints.GetAsync(resolutionName, cancellationToken).ConfigureAwait(false);
        if (resolution is not null)
        {
            RemoteMoveIntent intent = RemoteMoveIntent.Decode(resolution.Value);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            CloudItemState? owner = await transaction.Items.GetByItemIdAsync(intent.Original.ItemId, cancellationToken).ConfigureAwait(false);
            LocalChangePayload observation = new(intent.TargetRelativePath, intent.Object.RelativePath, false, now);
            _metadataEchoAuthority.TrackReconciliationChange();
            await CloudLocalChangeFeed.RetainMetadataObservationProtectionAsync(transaction, intent.Object.RelativePath, owner,
                originalItemId: null, now, cancellationToken).ConfigureAwait(false);
            await CloudLocalChangeFeed.RetainMetadataObservationProtectionAsync(transaction, intent.TargetRelativePath, owner,
                originalItemId: null, now, cancellationToken).ConfigureAwait(false);
            await transaction.Checkpoints.UpsertAsync(new(CloudLocalChangeFeed.NamespaceObservationsPrefix + "/dismissed-file-move/" +
                conflictId.ToString("N"), observation.Encode(), now), cancellationToken).ConfigureAwait(false);
            await transaction.Checkpoints.RemoveAsync(resolutionName, cancellationToken).ConfigureAwait(false);
        }
        await transaction.Checkpoints.RemoveAsync(RemoteMoveIntent.FileConflictName(conflictId), cancellationToken).ConfigureAwait(false);
        return resolution is not null;
    }
}
