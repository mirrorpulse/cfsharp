using System.Text.Json;

namespace CfSharp;

public sealed partial class CloudFileSystem
{
    /// <summary>Closes an unresolved remote creation as a durable conflict without changing the namespace.</summary>
    /// <param name="batch">The unchanged original batch, including its cursor envelope and entry order.</param>
    /// <param name="entryIndex">The zero-based ordinal of the original file or directory upsert.</param>
    /// <param name="cancellationToken">Cancels admission or the transaction before it commits.</param>
    /// <returns>The new durable prefix, safe cursor and conflict. Repeating the request after commit reports the current
    /// prefix with <see cref="CloudRemoteApplyEntryStatus.AlreadyApplied"/> for the closed entry.</returns>
    /// <exception cref="ArgumentNullException">The batch is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The entry ordinal is outside the batch.</exception>
    /// <exception cref="ArgumentException">The entry is not an upsert or the batch differs from the durable request.</exception>
    /// <exception cref="InvalidOperationException">The owner is not started, the entry is not next, ordinary replay can
    /// verify the original receipt, or an unstarted preparation has no evidence of an identity overlap.</exception>
    /// <exception cref="InvalidDataException">Retained progress or creation evidence is incompatible.</exception>
    /// <exception cref="IOException">The preparation belongs to another batch entry or the namespace could not be verified during inspection.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">Windows rejected a native metadata query.</exception>
    /// <exception cref="NotSupportedException">The filesystem could not provide a complete native binding for the target.</exception>
    /// <exception cref="ObjectDisposedException">The owner is stopping or disposed.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was observed before the transaction completed.</exception>
    /// <remarks>
    /// Requires a started Windows owner with a transactional store. Calls serialize with remote application and
    /// resolution, and disposal drains admitted work. Use this when the native result is unknown, a receipted creation
    /// fails replay validation, or a placeholder sharing the item or remote ID was verified at an unstarted target.
    /// Use ordinary replay while the receipt and its local state still satisfy replay validation. The conflict, retained
    /// evidence, identity protection, full-rescan requirement and one entry of progress commit atomically.
    /// No native mutation, provider callback, item projection or local journal acknowledgment occurs. Neither resolving
    /// nor dismissing the conflict authorizes another native creation with either of the retained identities.
    /// Complete a new full-rescan boundary and acknowledge it before resuming local journal delivery.
    /// Dismiss a standalone resolution using its original conflict ID. For an older unscoped resolution whose
    /// original batch entry has already been processed, this method can close a matching preparation and leave
    /// the cursor at its current position. For a legacy native receipt, the corresponding conflict must already
    /// be closed. An unstarted preparation still requires an observed placeholder sharing its item or remote ID.
    /// </remarks>
    public async ValueTask<CloudRemoteApplyResult> ReconcileRemoteCreationAsync(CloudRemoteChangeBatch batch,
        int entryIndex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentOutOfRangeException.ThrowIfNegative(entryIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(entryIndex, batch.Changes.Count);
        CloudRemoteChange change = batch.Changes[entryIndex];
        if (change.Kind is not (CloudRemoteChangeKind.FileUpsert or CloudRemoteChangeKind.DirectoryUpsert))
        {
            throw new ArgumentException("Only an original remote upsert can be reconciled as a creation.", nameof(entryIndex));
        }

        EnsureStarted();
        await _remoteApplyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using CloudFileSystemOperationLease operation = await AcquireStateOperationAsync(cancellationToken).ConfigureAwait(false);
            using IDisposable publication = await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false);
            await using ICloudStateTransaction transaction = await operation.StateStore.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            CloudRemoteBatchState progress = await transaction.RemoteBatches.GetAsync(batch.BatchId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The original remote creation batch has no durable progress.");
            if (!MatchesReconciliationBatch(batch, progress))
            { throw new ArgumentException("The original batch fingerprint differs from the retained progress.", nameof(batch)); }
            ValidateReconciliationProgress(batch, progress);
            await ValidateAcceptedRemoteIdentitiesAsync(transaction, batch, progress.AppliedEntryCount, cancellationToken).ConfigureAwait(false);
            if (progress.AppliedEntryCount > entryIndex)
            {
                RemoteCreationIntent? abandoned = await ReadRemoteCreationIntentCoreAsync(transaction, change, cancellationToken,
                    ignoreMismatchedChange: true).ConfigureAwait(false);
                if (abandoned is { Resolution: not null, ResolutionConflictId: null, BatchOwner: null } &&
                    (abandoned.CreatedObject is null
                        ? await RequiresRemoteCreationArchiveAsync(transaction, abandoned, cancellationToken).ConfigureAwait(false)
                        : !await HasOpenLegacyCreationConflictAsync(transaction, change, cancellationToken).ConfigureAwait(false)))
                {
                    return await CloseUnresolvedRemoteCreationAsync(transaction, batch, progress, entryIndex, abandoned, cancellationToken)
                        .ConfigureAwait(false);
                }
                return CreateReconciliationApplyResult(batch, progress, entryIndex, conflict: null, conflictId: null);
            }
            if (progress.AppliedEntryCount != entryIndex)
            { throw new InvalidOperationException("The creation is not the next entry in the original batch."); }

            RemoteCreationIntent? intent = await ReadRemoteCreationIntentCoreAsync(transaction, change, cancellationToken).ConfigureAwait(false);
            RequireRemoteCreationBatchOwner(intent, batch, entryIndex);
            if (intent is null)
            { throw new InvalidOperationException("The upsert has no pending creation. Use ordinary replay."); }
            if (intent.ResolutionConflictId is Guid ownerId && ownerId != Guid.Empty)
            {
                throw new InvalidOperationException("Dismiss the interrupted standalone creation using its original conflict ID.");
            }
            if (intent.CreatedObject is not null)
            {
                if (await CanReplayReceiptedRemoteCreationAsync(transaction, change, intent, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The original creation receipt still satisfies replay validation. Replay the original batch.");
                }
            }
            else if (!await RequiresRemoteCreationArchiveAsync(transaction, intent, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The unstarted creation has no verifiable placeholder sharing its identity. Use ordinary replay.");
            }

            return await CloseUnresolvedRemoteCreationAsync(transaction, batch, progress, entryIndex, intent, cancellationToken)
                .ConfigureAwait(false);
        }
        finally { _remoteApplyGate.Release(); }
    }

    private static async ValueTask<bool> HasOpenLegacyCreationConflictAsync(ICloudStateTransaction transaction,
        CloudRemoteChange change, CancellationToken cancellationToken)
    {
        // Older preparations have no conflict ID. Match the same creation key that selects the preparation.
        foreach (CloudConflictState conflict in await transaction.Conflicts.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                RemoteConflictEnvelope? envelope = JsonSerializer.Deserialize(conflict.Payload.Span,
                    RemoteChangesJsonContext.Default.RemoteConflictEnvelope);
                if (envelope is not null && envelope.Kind == (int)change.Kind &&
                    envelope.ChangeId == change.ChangeId && envelope.RemoteId == change.RemoteId)
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // Custom stores can keep application conflicts with a different payload format.
            }
        }
        return false;
    }

    private async ValueTask<CloudRemoteApplyResult> CloseUnresolvedRemoteCreationAsync(ICloudStateTransaction transaction,
        CloudRemoteChangeBatch batch, CloudRemoteBatchState progress, int entryIndex, RemoteCreationIntent intent, CancellationToken cancellationToken)
    {
        CloudRemoteChange change = batch.Changes[entryIndex];
        DateTimeOffset now = DateTimeOffset.UtcNow;
        CloudItemState? owner = await transaction.Items.GetByItemIdAsync(intent.Identity.ItemId, cancellationToken).ConfigureAwait(false);
        CloudRemoteConflict conflict = new(change, owner, CloudRemoteConflictReason.RemoteCreationReconciliationRequired, now);
        Guid conflictId = Guid.NewGuid();
        await transaction.Conflicts.UpsertAsync(new(conflictId, owner?.ItemId, ToDurableConflictKind(conflict.Reason),
            EncodeConflict(conflict), now), cancellationToken).ConfigureAwait(false);
        if (progress.AppliedEntryCount == entryIndex)
        {
            if (change.ItemId.HasValue)
            {
                await transaction.Checkpoints.UpsertAsync(new(RemoteCreationIntent.IdentityConflictName(batch.BatchId, entryIndex),
                    batch.Fingerprint.Span, now), cancellationToken).ConfigureAwait(false);
            }
            int prefix = entryIndex + 1;
            progress = new(batch.BatchId, ReconciliationCursor(batch, prefix).Span, prefix, batch.Changes.Count,
                prefix == batch.Changes.Count ? CloudRemoteBatchStatus.Applied : CloudRemoteBatchStatus.Applying,
                progress.Payload.Span, now, batch.Fingerprint, change.ChangeId);
            await transaction.RemoteBatches.UpsertAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        await ArchiveRemoteCreationReconciliationAsync(transaction, change, intent, now, cancellationToken).ConfigureAwait(false);
        await CommitAndSignalLocalChangeFeedAsync(transaction, cancellationToken).ConfigureAwait(false);
        return CreateReconciliationApplyResult(batch, progress, entryIndex, conflict, conflictId);
    }

    private async ValueTask<bool> DismissRemoteCreationResolutionAsync(ICloudStateTransaction transaction, CloudRemoteChange change,
        Guid conflictId, CancellationToken cancellationToken)
    {
        RemoteCreationIntent? intent = await ReadRemoteCreationIntentCoreAsync(transaction, change, cancellationToken,
            ignoreMismatchedChange: true).ConfigureAwait(false);
        if (intent?.Resolution is null || (intent.ResolutionConflictId is Guid owner && owner != conflictId))
        { return false; }

        if (await RequiresRemoteCreationArchiveAsync(transaction, intent, cancellationToken).ConfigureAwait(false))
        {
            await ArchiveRemoteCreationReconciliationAsync(transaction, change, intent, DateTimeOffset.UtcNow, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await transaction.Checkpoints.RemoveAsync(RemoteCreationIntent.Name(change), cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    private async ValueTask<bool> RequiresRemoteCreationArchiveAsync(ICloudStateTransaction transaction,
        RemoteCreationIntent intent, CancellationToken cancellationToken)
    {
        if (intent.NativeCreateStarted != false ||
            await RequiresRemoteCreationReconciliationAsync(transaction, intent.Identity.ItemId, intent.Identity.RemoteId, cancellationToken)
                .ConfigureAwait(false))
        {
            return true;
        }
        if (FindRelatedRemoteCreationOccupant(intent) is not { } occupant)
        {
            return false;
        }
        await RetainRemoteCreationIdentityProtectionAsync(transaction, occupant, DateTimeOffset.UtcNow, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private async ValueTask ArchiveRemoteCreationReconciliationAsync(ICloudStateTransaction transaction, CloudRemoteChange change,
        RemoteCreationIntent intent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (intent.CreatedObject is not null && FindRelatedRemoteCreationOccupant(intent) is { } occupant &&
            (occupant.ItemId != intent.Identity.ItemId || occupant.RemoteId != intent.Identity.RemoteId))
        {
            await RetainRemoteCreationIdentityProtectionAsync(transaction, occupant, now, cancellationToken).ConfigureAwait(false);
        }
        await transaction.Checkpoints.UpsertAsync(new(RemoteCreationIntent.ReconciledName(change), intent.Encode(), now),
            cancellationToken).ConfigureAwait(false);
        await RetainRemoteCreationIdentityProtectionAsync(transaction, intent.Identity, now, cancellationToken).ConfigureAwait(false);
        if (intent.Committed)
        {
            // A copied placeholder identity can match the original creation ticket on a replacement object.
            byte[] payload = RemoteCreationIntent.EchoPayload(intent.Identity);
            IReadOnlyList<CloudEchoSuppressionState> tickets = await transaction.EchoSuppressions.ListActiveAsync(now, cancellationToken)
                .ConfigureAwait(false);
            foreach (CloudEchoSuppressionState ticket in tickets)
            {
                if (ticket.Kind == CloudStateOperationKind.Create && ticket.ItemId == intent.Identity.ItemId &&
                    CloudDirectoryStateProjection.SamePath(ticket.RelativePath, intent.RelativePath) &&
                    ticket.Payload.Span.SequenceEqual(payload))
                {
                    await transaction.EchoSuppressions.RemoveAsync(ticket.SuppressionId, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        await transaction.Checkpoints.RemoveAsync(RemoteCreationIntent.Name(change), cancellationToken).ConfigureAwait(false);
        await CloudLocalChangeFeed.RetainFullRescanRequirementAsync(transaction, now, cancellationToken).ConfigureAwait(false);
        _metadataEchoAuthority.TrackReconciliationChange();
    }

    private static async ValueTask RetainRemoteCreationIdentityProtectionAsync(ICloudStateTransaction transaction,
        CloudPlaceholderIdentity identity, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await transaction.Checkpoints.UpsertAsync(new(RemoteCreationIntent.ReconciledItemName(identity.ItemId), [1], now),
            cancellationToken).ConfigureAwait(false);
        await transaction.Checkpoints.UpsertAsync(new(RemoteCreationIntent.ReconciledRemoteName(identity.RemoteId), [1], now),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask CommitAndSignalLocalChangeFeedAsync(ICloudStateTransaction transaction, CancellationToken cancellationToken)
    {
        try { await transaction.CommitAsync(cancellationToken).ConfigureAwait(false); }
        finally { Volatile.Read(ref _localChangeFeed)?.SignalAvailable(); }
    }

    private static async ValueTask<bool> RequiresRemoteCreationReconciliationAsync(ICloudStateTransaction transaction,
        Guid itemId, string remoteId, CancellationToken cancellationToken) =>
        await transaction.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledItemName(itemId), cancellationToken).ConfigureAwait(false) is not null ||
        await transaction.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledRemoteName(remoteId), cancellationToken).ConfigureAwait(false) is not null;
}
