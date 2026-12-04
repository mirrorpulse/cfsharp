namespace CfSharp;

public sealed partial class CloudFileSystem
{
    /// <summary>Closes a prepared remote directory move as a durable conflict without issuing a rename.</summary>
    /// <param name="batch">The unchanged original remote batch, including its order and cursors.</param>
    /// <param name="entryIndex">The zero-based ordinal of the prepared directory move.</param>
    /// <param name="cancellationToken">Cancels admission or the transaction before it commits.</param>
    /// <returns>The current durable prefix and safe cursor. The first successful call records a conflict.
    /// Repeating it after commit reports the entry as <see cref="CloudRemoteApplyEntryStatus.AlreadyApplied"/>.</returns>
    /// <exception cref="ArgumentNullException">The batch is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The ordinal is outside the batch.</exception>
    /// <exception cref="ArgumentException">The entry is not a directory move or the original batch differs.</exception>
    /// <exception cref="InvalidOperationException">The owner is not started, the entry is not next, or it has no preparation.</exception>
    /// <exception cref="InvalidDataException">The retained batch prefix or directory move evidence is inconsistent.</exception>
    /// <exception cref="ObjectDisposedException">The owner is stopping or disposed.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was observed before the transaction completed.</exception>
    /// <remarks>
    /// Use ordinary replay when the original move can still be completed. This explicit decision is for
    /// a host that has examined its namespace and elects to close the original attempt without replay.
    /// The operation requires a started Windows owner and a transactional store. It serializes with
    /// remote apply, managed namespace changes, and local change publication. Disposal drains admitted calls.
    /// No native mutation, provider callback, item projection, or local journal acknowledgment occurs.
    /// The conflict, one entry of progress, and retirement of the active preparation commit together.
    /// Native completion is unproven. Start and acknowledge a fresh full rescan before resuming local delivery.
    /// Resolving the recorded conflict cannot issue another move. Storage failures propagate to the caller.
    /// </remarks>
    public async ValueTask<CloudRemoteApplyResult> ReconcileRemoteDirectoryMoveAsync(CloudRemoteChangeBatch batch,
        int entryIndex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentOutOfRangeException.ThrowIfNegative(entryIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(entryIndex, batch.Changes.Count);
        CloudRemoteChange change = batch.Changes[entryIndex];
        if (change is not { Kind: CloudRemoteChangeKind.Move, ItemKind: CloudItemKind.Directory })
        {
            throw new ArgumentException("Only an original remote directory move can be reconciled.", nameof(entryIndex));
        }

        EnsureStarted();
        await _remoteApplyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using CloudFileSystemOperationLease operation = await AcquireOperationCoreAsync(
                [CloudItemOperationScope.Subtree(SyncRootPath)], protectNamespace: false, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            using IDisposable publication = await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false);
            await using ICloudStateTransaction transaction = await operation.StateStore.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            CloudRemoteBatchState progress = await transaction.RemoteBatches.GetAsync(batch.BatchId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The original directory move batch has no durable progress.");
            if (!MatchesReconciliationBatch(batch, progress))
            {
                throw new ArgumentException("The original batch fingerprint differs from the retained progress.", nameof(batch));
            }
            ValidateReconciliationProgress(batch, progress);
            await ValidateAcceptedRemoteIdentitiesAsync(transaction, batch, progress.AppliedEntryCount, cancellationToken).ConfigureAwait(false);
            if (progress.AppliedEntryCount > entryIndex)
            {
                return CreateReconciliationApplyResult(batch, progress, entryIndex, conflict: null, conflictId: null);
            }
            if (progress.AppliedEntryCount != entryIndex)
            {
                throw new InvalidOperationException("The directory move is not the next entry in the original batch.");
            }

            string name = RemoteMoveIntent.DirectoryName(batch.BatchId, entryIndex);
            RemoteDirectoryMoveIntent intent = await ReadRemoteDirectoryMoveIntentCoreAsync(transaction.Checkpoints,
                name, change, preserveContent: null, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The original remote directory move has no pending preparation.");
            if (await CloudDirectoryMoveEvidence.AuthenticateAsync(transaction, intent.Proof, cancellationToken).ConfigureAwait(false) is null)
            {
                throw new InvalidDataException("The original remote directory move proof is missing or belongs to another store.");
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            CloudItemState? owner = await transaction.Items.GetByItemIdAsync(intent.Proof.RootItemId, cancellationToken).ConfigureAwait(false);
            CloudRemoteConflict conflict = new(change, owner, CloudRemoteConflictReason.RemoteDirectoryMoveReconciliationRequired, now);
            Guid conflictId = Guid.NewGuid();
            await transaction.Conflicts.UpsertAsync(new(conflictId, owner?.ItemId, CloudStateConflictKind.Move,
                EncodeConflict(conflict), now), cancellationToken).ConfigureAwait(false);
            int prefix = entryIndex + 1;
            CloudRemoteBatchState next = new(batch.BatchId, ReconciliationCursor(batch, prefix).Span, prefix, batch.Changes.Count,
                prefix == batch.Changes.Count ? CloudRemoteBatchStatus.Applied : CloudRemoteBatchStatus.Applying,
                progress.Payload.Span, now, batch.Fingerprint, change.ChangeId);
            await transaction.RemoteBatches.UpsertAsync(next, cancellationToken).ConfigureAwait(false);
            await transaction.Checkpoints.UpsertAsync(new(RemoteMoveIntent.DirectoryConflictName(conflictId), intent.Encode(), now),
                cancellationToken).ConfigureAwait(false);
            await RetireUnfinishedDirectoryMoveIndexAsync(transaction.Checkpoints, intent.Proof, cancellationToken).ConfigureAwait(false);
            await transaction.Checkpoints.RemoveAsync(name, cancellationToken).ConfigureAwait(false);
            await CloudLocalChangeFeed.RetainFullRescanRequirementAsync(transaction, now, cancellationToken).ConfigureAwait(false);
            _metadataEchoAuthority.TrackReconciliationChange();
            await CommitAndSignalLocalChangeFeedAsync(transaction, cancellationToken).ConfigureAwait(false);
            return CreateReconciliationApplyResult(batch, next, entryIndex, conflict, conflictId);
        }
        finally { _remoteApplyGate.Release(); }
    }
}
