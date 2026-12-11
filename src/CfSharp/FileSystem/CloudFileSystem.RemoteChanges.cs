using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using CfSharp.Native;

using Microsoft.Win32.SafeHandles;

namespace CfSharp;

public sealed partial class CloudFileSystem
{
    private const int RemoteConflictEnvelopeVersion = 1;
    private readonly SemaphoreSlim _remoteApplyGate = new(1, 1);
    private readonly CloudMetadataEchoAuthority _metadataEchoAuthority = new();
    private CloudMetadataEchoAuthority.Call? _metadataEchoCall;

    /// <summary>
    /// Applies an immutable application-supplied remote change batch to this sync root.
    /// </summary>
    /// <param name="batch">Ordered remote changes and their opaque cursor envelope.</param>
    /// <param name="options">Apply policy, or the conservative defaults.</param>
    /// <param name="cancellationToken">
    /// Token observed between durable entries and before native namespace mutations. A native call
    /// that has already started cannot be interrupted.
    /// </param>
    /// <returns>
    /// Per-entry outcomes and the cursor after the highest durably completed entry. Entries after
    /// a failure or the per-call limit are reported as not processed.
    /// </returns>
    /// <exception cref="ArgumentNullException">The batch is null.</exception>
    /// <exception cref="ArgumentException">The batch conflicts with existing durable progress.</exception>
    /// <exception cref="InvalidDataException">
    /// Retained recovery evidence is corrupt or incompatible, or an accepted explicit upsert
    /// prefix references a different item identity and requires explicit reconciliation.
    /// </exception>
    /// <exception cref="InvalidOperationException">The file system has not started.</exception>
    /// <exception cref="IOException">Metadata outcome publication cannot verify the original
    /// native object or its durable projection, or an I/O operation fails.</exception>
    /// <exception cref="CloudFilesException">Windows rejects a requested namespace mutation.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was observed at a safe boundary.</exception>
    /// <remarks>
    /// Remote content bytes never enter this method. File upserts update placeholder length,
    /// metadata, identity, and revision while leaving hydration to the configured provider. A
    /// Delete under the default preservation policy retains the object, including clean files
    /// and empty directories, and records a durable conflict. Explicit KeepRemote resolution
    /// or disabled preservation authorizes deletion without promising concurrent attribute
    /// isolation. A durable conflict is a processed batch entry under the existing cursor
    /// contract, not proof that its object was deleted. A durable batch record is written
    /// after each entry, so a process restart resumes from the last committed entry without
    /// publishing an unsafe cursor.
    /// File moves retain versioned original object, ancestry, batch, and apply-policy evidence
    /// before native mutation. Replay authenticates that evidence before checking previous
    /// revisions, including when both revisions are equal. Successful recovery reports
    /// <see cref="CloudRemoteApplyEntryStatus.Applied"/> after durable outcome publication;
    /// completed batch prefixes report <see cref="CloudRemoteApplyEntryStatus.AlreadyApplied"/>.
    /// Explicit upsert identities survive recreation at retired paths. Historical tombstones and
    /// their journal references remain available by identity. Creation retains store/root, ancestry
    /// and native-object evidence across projection and outcome commits; unproven or incompatible
    /// legacy creations remain fenced. Already-applied historical entries are acknowledgements,
    /// not instructions to restore an old generation over the current occupant. Incompatible
    /// accepted explicit identities are rejected without rewriting their original fingerprints.
    /// Changed objects, ancestry, or local work leave the entry failed and retryable with its
    /// preparation retained. Mismatched policy or preparation is rejected before progress changes.
    /// Storage failures during preparation reads or outcome publication propagate to the
    /// caller; replay rereads durable state, including when a commit completed before throwing.
    /// A metadata update whose native object changes before outcome publication retains its
    /// recovery evidence and the prior safe cursor.
    /// An entry that encounters a local journal association awaiting identity validation
    /// fails with a retryable outcome and retains the prior safe cursor.
    /// Cancellation after native success finishes item projection without cancellation and may
    /// leave outcome publication for replay. Directory move preparation also binds the original
    /// native directory and preservation policy to its batch entry. Replay requires the original
    /// preservation option and verifies the original object before resuming the move. Legacy
    /// directory proofs without a policy support protected replay. Use one active file-system owner
    /// per root/store; calls on that owner serialize and disposal drains admitted work.
    /// </remarks>
    public async ValueTask<CloudRemoteApplyResult> ApplyRemoteChangesAsync(
        CloudRemoteChangeBatch batch,
        CloudRemoteApplyOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        EnsureStarted();
        await _remoteApplyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Keep one admitted operation for the complete batch. This covers the head/tail
            // journal transactions as well as every native entry mutation, so DisposeAsync cannot
            // release the state store between entries. Establish the nested-operation context in
            // this caller frame after the asynchronous acquisition has completed.
            using CloudFileSystemOperationLease operation = await AcquireOperationAsync(
                    [CloudItemOperationScope.Subtree(SyncRootPath)],
                    cancellationToken)
                .ConfigureAwait(false);
            operation.EstablishContext();
            CloudMetadataEchoAuthority.Call metadataCall = _metadataEchoAuthority.Begin();
            _metadataEchoCall = metadataCall;
            CloudRemoteApplyOptions? coordinatedOptions = null;
            try
            {
                CloudRemoteApplyResult result = await ApplyRemoteChangesCoreAsync(batch, options, cancellationToken).ConfigureAwait(false);
                if (result.Status == CloudRemoteBatchStatus.Applied && !result.RequiresRetry)
                {
                    coordinatedOptions = options ?? CloudRemoteApplyOptions.Default;
                }
                return result;
            }
            finally { await EndRemoteMetadataCallAsync(operation.StateStore, metadataCall, coordinatedOptions).ConfigureAwait(false); }
        }
        finally
        {
            _remoteApplyGate.Release();
        }
    }

    private async ValueTask<CloudRemoteApplyResult> ApplyRemoteChangesCoreAsync(
        CloudRemoteChangeBatch batch,
        CloudRemoteApplyOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        CloudRemoteApplyOptions selectedOptions = options ?? CloudRemoteApplyOptions.Default;
        selectedOptions.Validate();
        EnsureStarted();

        CloudRemoteBatchState progress = await ReadOrInitializeRemoteBatchAsync(
                batch,
                selectedOptions,
                cancellationToken)
            .ConfigureAwait(false);
        List<CloudRemoteApplyEntryResult> results = [];
        List<Guid> conflictIds = [];
        for (int index = 0; index < progress.AppliedEntryCount; index++)
        {
            results.Add(new CloudRemoteApplyEntryResult(
                batch.Changes[index].ChangeId,
                CloudRemoteApplyEntryStatus.AlreadyApplied));
        }

        if (progress.Status is CloudRemoteBatchStatus.Applied)
        {
            for (int index = progress.AppliedEntryCount; index < batch.Changes.Count; index++)
            {
                results.Add(new CloudRemoteApplyEntryResult(
                    batch.Changes[index].ChangeId,
                    CloudRemoteApplyEntryStatus.AlreadyApplied));
            }

            return CreateRemoteApplyResult(progress, results, requiresRetry: false, conflictIds);
        }

        int attempted = 0;
        while (progress.AppliedEntryCount < batch.Changes.Count &&
               attempted < selectedOptions.MaximumEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int index = progress.AppliedEntryCount;
            CloudRemoteChange change = batch.Changes[index];
            RemoteChangeRequest request = new(batch, index, selectedOptions);
            // Reject a mismatched pending preparation before changing any batch progress.
            RemoteMoveIntent? pendingMove = change.Kind == CloudRemoteChangeKind.Move && change.ItemKind == CloudItemKind.File
                ? await ReadRemoteMoveIntentAsync(request, cancellationToken).ConfigureAwait(false)
                : null;
            RemoteDirectoryMoveIntent? pendingDirectoryMove = change is { Kind: CloudRemoteChangeKind.Move, ItemKind: CloudItemKind.Directory }
                ? await ReadRemoteDirectoryMoveIntentAsync(RemoteMoveIntent.DirectoryName(batch.BatchId, index), change,
                    selectedOptions.PreserveUnsynchronizedLocalContent, cancellationToken).ConfigureAwait(false)
                : null;
            RemoteEntryOutcome outcome;
            try
            {
                if (pendingMove is not null)
                {
                    outcome = await CompleteRemoteFileMoveAsync(change, pendingMove, cancellationToken).ConfigureAwait(false);
                }
                else if (pendingDirectoryMove is not null)
                {
                    CloudRemoteChange preparedChange = pendingDirectoryMove.ForceApply ? CreateForceApplyChange(change) : change;
                    CloudRemoteApplyOptions preparedOptions = selectedOptions with
                    {
                        PreserveUnsynchronizedLocalContent = pendingDirectoryMove.PreserveContent && !pendingDirectoryMove.ForceApply,
                    };
                    outcome = await CompletePreparedRemoteDirectoryMoveAsync(preparedChange, preparedOptions,
                        pendingDirectoryMove, RemoteMoveIntent.DirectoryName(batch.BatchId, index), cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    outcome = await ApplyRemoteEntryAsync(change, selectedOptions, request, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                if (change is { Kind: CloudRemoteChangeKind.Move, ItemKind: CloudItemKind.File })
                {
                    // A failed commit may have published the preparation without a native notification.
                    Volatile.Read(ref _localChangeFeed)?.SignalAvailable();
                }
                if (exception is OperationCanceledException) { throw; }
                try
                {
                    progress = await PersistRemoteBatchFailureAsync(
                            batch,
                            progress,
                            exception,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception persistenceError)
                {
                    throw new AggregateException("Remote entry application and failure-state persistence both failed; retain the original batch.",
                        exception, persistenceError);
                }
                results.Add(new CloudRemoteApplyEntryResult(
                    change.ChangeId,
                    CloudRemoteApplyEntryStatus.Failed,
                    error: exception));
                for (int remaining = index + 1; remaining < batch.Changes.Count; remaining++)
                {
                    results.Add(new CloudRemoteApplyEntryResult(
                        batch.Changes[remaining].ChangeId,
                        CloudRemoteApplyEntryStatus.NotProcessed));
                }

                return CreateRemoteApplyResult(progress, results, requiresRetry: true, conflictIds);
            }

            Guid? conflictId = null;
            if (outcome.Conflict is not null)
            {
                conflictId = Guid.NewGuid();
                conflictIds.Add(conflictId.Value);
            }

            ReadOnlyMemory<byte> cursor = change.CursorAfter.IsEmpty
                ? progress.Cursor
                : change.CursorAfter;
            CloudRemoteBatchStatus status = index == batch.Changes.Count - 1
                ? CloudRemoteBatchStatus.Applied
                : CloudRemoteBatchStatus.Applying;
            if (status is CloudRemoteBatchStatus.Applied && change.CursorAfter.IsEmpty)
            {
                cursor = batch.FinalCursor;
            }

            progress = await PersistRemoteBatchOutcomeAsync(
                    batch,
                    progress,
                    index + 1,
                    change,
                    outcome,
                    conflictId,
                    cursor,
                    status,
                    cancellationToken)
                .ConfigureAwait(false);
            // Confirmation requires both a native write and a successful outcome commit.
            if (outcome.Status == CloudRemoteApplyEntryStatus.Applied && outcome.RecoveredMetadataProjection is null)
            {
                _metadataEchoCall?.RecordCommittedOutcome(outcome.MetadataIntent);
            }
            results.Add(new CloudRemoteApplyEntryResult(
                change.ChangeId,
                outcome.Status,
                outcome.Conflict));
            attempted++;
        }

        bool requiresRetry = progress.Status is not CloudRemoteBatchStatus.Applied;
        if (requiresRetry)
        {
            for (int remaining = progress.AppliedEntryCount; remaining < batch.Changes.Count; remaining++)
            {
                results.Add(new CloudRemoteApplyEntryResult(
                    batch.Changes[remaining].ChangeId,
                    CloudRemoteApplyEntryStatus.NotProcessed));
            }
        }

        return CreateRemoteApplyResult(progress, results, requiresRetry, conflictIds);
    }

    /// <summary>
    /// Resolves one durable remote conflict after an earlier batch recorded it safely.
    /// </summary>
    /// <param name="conflictId">Stable identifier returned by a remote apply result.</param>
    /// <param name="resolution">Explicit keep-local, keep-remote, keep-both, or defer decision.</param>
    /// <param name="cancellationToken">Token observed before durable and native work.</param>
    /// <returns>The resulting entry status. A deferred decision leaves the conflict durable.</returns>
    /// <remarks>
    /// KeepRemote explicitly authorizes destructive deletion, including an otherwise clean
    /// object retained by default preservation. Native identity, sealed evidence and final
    /// transaction checks still apply, but user-mode deletion does not exclude concurrent
    /// external attribute writes. The conflict is removed only after validated completion.
    /// For a metadata update, retry KeepRemote with the same conflict identifier to
    /// settle a verified native write without changing the placeholder again. If the
    /// outcome cannot be verified, reconcile the root before dismissing the conflict.
    /// For a file upsert blocked by metadata, KeepRemote checks the current file content
    /// again. A content conflict leaves the original conflict identifier unresolved.
    /// Calls serialize on this file-system instance; no ownership of caller resources changes.
    /// Delete and metadata reconciliation conflicts remain Conflict for every decision.
    /// Directory moves with unavailable recovery evidence also remain Conflict.
    /// Explicit dismissal closes these records after application reconciliation.
    /// KeepRemote for a move requires its original native evidence.
    /// A conflict without that evidence remains unresolved.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">The conflict no longer exists.</exception>
    /// <exception cref="InvalidDataException">The durable conflict envelope is corrupt.</exception>
    /// <exception cref="IOException">A local observation for the item is still awaiting
    /// identity validation. Retry with the same conflict identifier.</exception>
    public async ValueTask<CloudRemoteApplyEntryResult> ResolveRemoteConflictAsync(
        Guid conflictId,
        CloudRemoteConflictResolution resolution,
        CancellationToken cancellationToken = default)
    {
        EnsureStarted();
        await _remoteApplyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using CloudFileSystemOperationLease operation = await AcquireOperationAsync(
                    [CloudItemOperationScope.Subtree(SyncRootPath)],
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            operation.EstablishContext();
            CloudMetadataEchoAuthority.Call metadataCall = _metadataEchoAuthority.Begin();
            _metadataEchoCall = metadataCall;
            try { return await ResolveRemoteConflictCoreAsync(conflictId, resolution, cancellationToken).ConfigureAwait(false); }
            finally { await EndRemoteMetadataCallAsync(operation.StateStore, metadataCall).ConfigureAwait(false); }
        }
        finally
        {
            _remoteApplyGate.Release();
        }
    }

    private async ValueTask<CloudRemoteApplyEntryResult> ResolveRemoteConflictCoreAsync(
        Guid conflictId,
        CloudRemoteConflictResolution resolution,
        CancellationToken cancellationToken)
    {
        EnsureStarted();
        if (conflictId == Guid.Empty)
        {
            throw new ArgumentException("The conflict identifier cannot be empty.", nameof(conflictId));
        }

        ArgumentNullException.ThrowIfNull(resolution);
        (CloudRemoteConflict conflict, CloudConflictState durableState) =
            await ReadRemoteConflictAsync(conflictId, cancellationToken).ConfigureAwait(false);
        if (conflict.Reason is CloudRemoteConflictReason.LocalDeleteReconciliationRequired or
            CloudRemoteConflictReason.RemoteMetadataReconciliationRequired or
            CloudRemoteConflictReason.RemoteCreationReconciliationRequired or
            CloudRemoteConflictReason.RemoteDirectoryMoveReconciliationRequired or
            CloudRemoteConflictReason.RemoteFileMoveReconciliationRequired or
            CloudRemoteConflictReason.DirectoryMoveRecoveryUnavailable)
        {
            // These conflicts require application reconciliation before new native work.
            return new(conflict.Change.ChangeId, CloudRemoteApplyEntryStatus.Conflict, conflict);
        }
        if (resolution.Decision is CloudRemoteConflictDecision.Defer or
            CloudRemoteConflictDecision.KeepLocal)
        {
            return new CloudRemoteApplyEntryResult(
                conflict.Change.ChangeId,
                CloudRemoteApplyEntryStatus.Conflict,
                conflict);
        }

        if (resolution.Decision is CloudRemoteConflictDecision.KeepBoth &&
            (conflict.Change.Kind is not CloudRemoteChangeKind.FileUpsert and
             not CloudRemoteChangeKind.DirectoryUpsert))
        {
            return new CloudRemoteApplyEntryResult(
                conflict.Change.ChangeId,
                CloudRemoteApplyEntryStatus.Conflict,
                conflict);
        }

        CloudRemoteChange retry = resolution.Decision is CloudRemoteConflictDecision.KeepBoth
            ? CreateConflictCopyChange(conflict.Change, resolution.KeepBothRelativePath!)
            : CreateForceApplyChange(conflict.Change);
        CloudRemoteApplyOptions resolutionOptions = CloudRemoteApplyOptions.Default with
        {
            PreserveUnsynchronizedLocalContent = false,
            ConflictResolver = null,
        };
        RemoteChangeRequest? deleteRequest = retry.Kind == CloudRemoteChangeKind.Delete
            ? new(new CloudRemoteChangeBatch("cfsharp.resolve-delete/" + conflictId.ToString("N"), ReadOnlyMemory<byte>.Empty, [retry], ReadOnlyMemory<byte>.Empty), 0, resolutionOptions)
            : null;
        string? metadataProjectionName = retry.Kind == CloudRemoteChangeKind.MetadataUpdate
            ? RemoteMetadataProjection.ConflictName(conflictId) : null;
        RemoteDirectoryMoveIntent? directoryMoveIntent = retry is { Kind: CloudRemoteChangeKind.Move, ItemKind: CloudItemKind.Directory }
            ? await ReadRemoteDirectoryMoveIntentAsync(RemoteMoveIntent.DirectoryConflictName(conflictId), retry,
                preserveContent: null, cancellationToken).ConfigureAwait(false)
            : null;
        bool resolveFileMove = retry is { Kind: CloudRemoteChangeKind.Move, ItemKind: CloudItemKind.File };
        RemoteEntryOutcome outcome;
        if (directoryMoveIntent is not null)
        {
            outcome = await CompletePreparedRemoteDirectoryMoveAsync(retry, resolutionOptions, directoryMoveIntent,
                RemoteMoveIntent.DirectoryConflictName(conflictId), cancellationToken, conflictId).ConfigureAwait(false);
        }
        else if (resolveFileMove)
        {
            try
            {
                outcome = await ResolvePreparedRemoteFileMoveAsync(conflictId, conflict, retry, resolutionOptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                Volatile.Read(ref _localChangeFeed)?.SignalAvailable();
                throw;
            }
        }
        else if (retry.Kind == CloudRemoteChangeKind.Move)
        {
            outcome = RemoteEntryOutcome.ConflictResult(conflict);
        }
        else
        {
            outcome = await ApplyRemoteEntryCoreAsync(
                retry,
                resolutionOptions,
                cancellationToken,
                deleteRequest,
                new(conflict.Change, resolution.Decision, conflictId),
                metadataProjectionName,
                requireCleanFileForResolution: RequiresCleanFileForResolution(conflict, resolution.Decision)).ConfigureAwait(false);
        }
        if (outcome.Status is not CloudRemoteApplyEntryStatus.Applied)
        {
            return new CloudRemoteApplyEntryResult(
                conflict.Change.ChangeId,
                outcome.Status,
                outcome.Conflict);
        }

        using IDisposable? publication = outcome.MetadataIntent is null && retry.Kind != CloudRemoteChangeKind.Move ? null :
            await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false);
        await using (ICloudStateTransaction transaction = await (_stateStore ?? throw new InvalidOperationException(
                "The cloud file system has no open state store.")).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false))
        {
            using IDisposable? metadata = metadataProjectionName is null ? null :
                await HoldRemoteMetadataOutcomeAsync(transaction, retry, metadataProjectionName, outcome,
                    cancellationToken).ConfigureAwait(false);
            using RemoteNamespaceParentLease? deleteParents = deleteRequest is not null
                ? await HoldRemoteDeleteOutcomeParentsAsync(transaction, deleteRequest.Batch, 0, cancellationToken).ConfigureAwait(false)
                : null;
            RemoteCreationIntent? creationIntent = retry.Kind is CloudRemoteChangeKind.FileUpsert or CloudRemoteChangeKind.DirectoryUpsert
                ? await ReadRemoteCreationIntentCoreAsync(transaction, conflict.Change, cancellationToken).ConfigureAwait(false) : null;
            RequireRemoteCreationBatchOwner(creationIntent, batch: null, entryIndex: -1);
            using RemoteCreationOutcomeLease? creation = creationIntent is not null
                ? await HoldRemoteCreationOutcomeAsync(transaction, conflict.Change, creationIntent, cancellationToken).ConfigureAwait(false) : null;
            using RemoteMoveOutcomeLease? move = retry.Kind == CloudRemoteChangeKind.Move
                ? await HoldRemoteMoveOutcomeAsync(transaction, retry, resolveFileMove ? RemoteMoveIntent.FileResolutionName(conflictId) :
                    RemoteMoveIntent.DirectoryConflictName(conflictId), resolvingConflict: true, cancellationToken).ConfigureAwait(false) : null;
            if (deleteRequest is not null && deleteParents is not null)
            {
                await ValidateRemoteDeleteOutcomeAsync(transaction, deleteRequest.Batch, 0, deleteParents.Parents, cancellationToken)
                    .ConfigureAwait(false);
            }
            await transaction.Conflicts.RemoveAsync(durableState.ConflictId, cancellationToken)
                .ConfigureAwait(false);
            if (deleteRequest is not null)
            {
                await transaction.Checkpoints.RemoveAsync(RemoteDeleteIntent.Name(deleteRequest.Batch.BatchId, 0), cancellationToken).ConfigureAwait(false);
            }
            if (metadataProjectionName is not null)
            {
                await transaction.Checkpoints.RemoveAsync(metadataProjectionName, cancellationToken).ConfigureAwait(false);
            }
            if (directoryMoveIntent is not null)
            {
                await transaction.Checkpoints.RemoveAsync(RemoteMoveIntent.DirectoryConflictName(conflictId), cancellationToken).ConfigureAwait(false);
                await transaction.Checkpoints.RemoveAsync(RemoteMoveIntent.DirectoryResolutionName(conflictId), cancellationToken).ConfigureAwait(false);
            }
            if (resolveFileMove)
            {
                await transaction.Checkpoints.RemoveAsync(RemoteMoveIntent.FileConflictName(conflictId), cancellationToken).ConfigureAwait(false);
                await transaction.Checkpoints.RemoveAsync(RemoteMoveIntent.FileResolutionName(conflictId), cancellationToken).ConfigureAwait(false);
            }
            if (creation is not null)
            {
                await transaction.Checkpoints.RemoveAsync(RemoteCreationIntent.Name(conflict.Change), cancellationToken).ConfigureAwait(false);
                creation.Validate();
            }
            await CompleteRemoteMetadataIntentAsync(transaction, outcome, cancellationToken).ConfigureAwait(false);
            move?.Validate();
            if (directoryMoveIntent is not null)
            {
                await CommitAndSignalLocalChangeFeedAsync(transaction, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        _metadataEchoCall?.RecordCommittedOutcome(outcome.MetadataIntent);
        return new CloudRemoteApplyEntryResult(
            conflict.Change.ChangeId,
            CloudRemoteApplyEntryStatus.Applied);
    }

    private async ValueTask<CloudRemoteBatchState> ReadOrInitializeRemoteBatchAsync(
        CloudRemoteChangeBatch batch,
        CloudRemoteApplyOptions options,
        CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await (_stateStore ?? throw new InvalidOperationException(
                "The cloud file system has no open state store.")).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        CloudRemoteBatchState? existing = await transaction.RemoteBatches
            .GetAsync(batch.BatchId, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.TotalEntryCount != batch.Changes.Count ||
                (!existing.Fingerprint.IsEmpty &&
                 !existing.Fingerprint.Span.SequenceEqual(batch.Fingerprint.Span)))
            {
                throw new ArgumentException(
                    $"Remote batch '{batch.BatchId}' does not match its durable fingerprint.",
                    nameof(batch));
            }

            if (existing.AppliedEntryCount > batch.Changes.Count)
            {
                throw new InvalidOperationException(
                    $"Remote batch '{batch.BatchId}' has invalid durable progress.");
            }

            await ValidateAcceptedRemoteIdentitiesAsync(transaction, batch, existing.AppliedEntryCount, cancellationToken).ConfigureAwait(false);

            if (existing.AppliedEntryCount < batch.Changes.Count &&
                batch.Changes[existing.AppliedEntryCount] is { Kind: CloudRemoteChangeKind.Move, ItemKind: CloudItemKind.File })
            {
                await ReadRemoteMoveIntentCoreAsync(transaction, new(batch, existing.AppliedEntryCount, options), cancellationToken)
                    .ConfigureAwait(false);
            }

            if (existing.AppliedEntryCount < batch.Changes.Count &&
                batch.Changes[existing.AppliedEntryCount].Kind == CloudRemoteChangeKind.Delete)
            {
                await ReadRemoteDeleteIntentCoreAsync(transaction, new(batch, existing.AppliedEntryCount, options), cancellationToken)
                    .ConfigureAwait(false);
            }

            if (existing.Status is CloudRemoteBatchStatus.Applied)
            {
                if (existing.AppliedEntryCount != batch.Changes.Count ||
                    (batch.Changes.Count > 0 &&
                     !string.Equals(
                         existing.LastAppliedChangeId,
                         batch.Changes[^1].ChangeId,
                         StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException(
                        $"Remote batch '{batch.BatchId}' is marked applied without a complete terminal entry.");
                }
            }
            else if (existing.AppliedEntryCount == batch.Changes.Count && batch.Changes.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Remote batch '{batch.BatchId}' has complete progress but is not marked applied.");
            }

            CloudRemoteBatchStatus status = existing.Status is CloudRemoteBatchStatus.Applied
                ? CloudRemoteBatchStatus.Applied
                : CloudRemoteBatchStatus.Applying;
            CloudRemoteBatchState normalized = new(
                existing.BatchId,
                existing.Cursor.Span,
                existing.AppliedEntryCount,
                existing.TotalEntryCount,
                status,
                existing.Payload.Span,
                DateTimeOffset.UtcNow,
                batch.Fingerprint,
                existing.LastAppliedChangeId);
            if (existing.Status is not CloudRemoteBatchStatus.Applied ||
                existing.Fingerprint.IsEmpty)
            {
                await transaction.RemoteBatches.UpsertAsync(normalized, cancellationToken)
                    .ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            return normalized;
        }

        CloudRemoteBatchStatus initialStatus = batch.Changes.Count == 0
            ? CloudRemoteBatchStatus.Applied
            : CloudRemoteBatchStatus.Applying;
        CloudRemoteBatchState initial = new(
            batch.BatchId,
            (initialStatus is CloudRemoteBatchStatus.Applied
                ? batch.FinalCursor
                : batch.InitialCursor).Span,
            0,
            batch.Changes.Count,
            initialStatus,
            [],
            DateTimeOffset.UtcNow,
            batch.Fingerprint);
        await transaction.RemoteBatches.UpsertAsync(initial, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return initial;
    }

    private static async ValueTask ValidateAcceptedRemoteIdentitiesAsync(ICloudStateTransaction transaction,
        CloudRemoteChangeBatch batch, int appliedEntryCount, CancellationToken cancellationToken)
    {
        // preview.7 could acknowledge an explicit successor while projecting its remote
        // metadata onto a predecessor ID. An accepted fingerprint cannot repair that
        // ambiguity. Fence incompatible historical success without rewriting any evidence.
        for (int completedIndex = 0; completedIndex < appliedEntryCount; completedIndex++)
        {
            CloudRemoteChange completed = batch.Changes[completedIndex];
            if (completed.ItemId is Guid requestedId &&
                completed.Kind is CloudRemoteChangeKind.FileUpsert or CloudRemoteChangeKind.DirectoryUpsert)
            {
                CloudStateCheckpoint? conflictReceipt = await transaction.Checkpoints.GetAsync(
                    RemoteCreationIntent.IdentityConflictName(batch.BatchId, completedIndex), cancellationToken).ConfigureAwait(false);
                if (conflictReceipt is not null && conflictReceipt.Value.Span.SequenceEqual(batch.Fingerprint.Span))
                {
                    continue;
                }
                CloudItemState? projected = await transaction.Items.GetByRemoteIdAsync(completed.RemoteId, cancellationToken).ConfigureAwait(false);
                if (projected is not null && projected.ItemId != requestedId)
                {
                    throw new InvalidDataException("The accepted remote prefix has an incompatible explicit item identity; retain the original batch and reconcile native and durable ownership before resuming.");
                }
            }
        }

    }

    private async ValueTask<RemoteEntryOutcome> ApplyRemoteEntryAsync(
        CloudRemoteChange change,
        CloudRemoteApplyOptions options,
        RemoteChangeRequest request,
        CancellationToken cancellationToken)
    {
        RemoteEntryOutcome outcome = await ApplyRemoteEntryCoreAsync(change, options, cancellationToken, request)
            .ConfigureAwait(false);
        if (outcome.Conflict is null || outcome.DeferConflictResolution || options.ConflictResolver is null)
        {
            return outcome;
        }

        // A stale revision may be overridden inline if the source can be authenticated
        // before calling application code and retained through native preparation.
        CloudItemSnapshot? moveSource = change.Kind == CloudRemoteChangeKind.Move &&
            outcome.Conflict.Reason == CloudRemoteConflictReason.StaleRemoteRevision
            ? await CaptureInlineMoveSourceAsync(outcome.Conflict, cancellationToken).ConfigureAwait(false) : null;
        CloudRemoteConflictResolution resolution = await options.ConflictResolver
            .ResolveAsync(outcome.Conflict, cancellationToken)
            .ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(resolution);
        if (resolution.Decision is CloudRemoteConflictDecision.Defer or
            CloudRemoteConflictDecision.KeepLocal)
        {
            return outcome;
        }

        if (resolution.Decision is CloudRemoteConflictDecision.KeepBoth &&
            (change.Kind is not CloudRemoteChangeKind.FileUpsert and
             not CloudRemoteChangeKind.DirectoryUpsert))
        {
            return outcome;
        }

        if (change.Kind == CloudRemoteChangeKind.Move && moveSource is null)
        {
            return outcome;
        }

        CloudRemoteChange retry = resolution.Decision is CloudRemoteConflictDecision.KeepBoth
            ? CreateConflictCopyChange(change, resolution.KeepBothRelativePath!)
            : CreateForceApplyChange(change);
        CloudRemoteApplyOptions resolutionOptions = options with
        {
            PreserveUnsynchronizedLocalContent = false,
            ConflictResolver = null,
        };
        if (moveSource is not null)
        {
            RemoteEntryContext context = await ReadRemoteEntryContextAsync(retry, cancellationToken).ConfigureAwait(false);
            return await ApplyRemoteMoveAsync(retry, context, resolutionOptions, request, cancellationToken,
                moveSource).ConfigureAwait(false);
        }
        return await ApplyRemoteEntryCoreAsync(
                retry,
                resolutionOptions,
                cancellationToken,
                request,
                new(change, resolution.Decision),
                requireCleanFileForResolution: RequiresCleanFileForResolution(outcome.Conflict, resolution.Decision))
            .ConfigureAwait(false);
    }

    private static bool RequiresCleanFileForResolution(CloudRemoteConflict conflict, CloudRemoteConflictDecision decision) =>
        decision == CloudRemoteConflictDecision.KeepRemote && conflict.Reason == CloudRemoteConflictReason.Metadata &&
        conflict.Change.Kind == CloudRemoteChangeKind.FileUpsert;

    private async ValueTask<RemoteEntryOutcome> ApplyRemoteEntryCoreAsync(
        CloudRemoteChange change,
        CloudRemoteApplyOptions options,
        CancellationToken cancellationToken,
        RemoteChangeRequest? request = null,
        RemoteCreationResolution? creationResolution = null,
        string? conflictMetadataProjectionName = null,
        bool requireCleanFileForResolution = false)
    {
        string? metadataProjectionName = conflictMetadataProjectionName;
        if (change.Kind == CloudRemoteChangeKind.MetadataUpdate && request is not null)
        {
            metadataProjectionName = RemoteMetadataProjection.Name(request.Batch, request.EntryIndex);
        }
        if (metadataProjectionName is not null && (creationResolution is null || conflictMetadataProjectionName is not null))
        {
            RemoteEntryOutcome? recovered = await RecoverRemoteMetadataAsync(change, metadataProjectionName,
                conflictMetadataProjectionName is not null, cancellationToken).ConfigureAwait(false);
            if (recovered is not null) { return recovered; }
        }

        if (change.Kind == CloudRemoteChangeKind.Delete && request is not null)
        {
            RemoteDeleteIntent? pending = await ReadRemoteDeleteIntentAsync(request, cancellationToken).ConfigureAwait(false);
            if (pending is not null)
            {
                return await CompleteRemoteDeleteAsync(request, pending, cancellationToken).ConfigureAwait(false);
            }
        }

        if (change.Kind is CloudRemoteChangeKind.FileUpsert or CloudRemoteChangeKind.DirectoryUpsert)
        {
            CloudRemoteChange original = creationResolution?.Original ?? change;
            (RemoteCreationIntent? pending, bool reconciled, bool identityProtected) = await ReadRemoteCreationReplayAsync(original, request, cancellationToken)
                .ConfigureAwait(false);
            if (reconciled)
            {
                return RemoteEntryOutcome.ConflictResult(CreateConflict(original, null, CloudRemoteConflictReason.RemoteCreationReconciliationRequired)) with
                {
                    DeferConflictResolution = true,
                };
            }
            if (pending is not null)
            {
                if (pending.ResolutionConflictId is Guid owner && owner != (creationResolution?.ConflictId ?? Guid.Empty))
                {
                    throw new IOException("The pending creation belongs to another conflict resolution or its original batch.");
                }
                if (creationResolution is not null && (pending.Resolution != creationResolution.Decision ||
                    (pending.Resolution == CloudRemoteConflictDecision.KeepBoth && pending.RelativePath != change.RelativePath)))
                {
                    throw new InvalidDataException("The requested conflict decision differs from the original retained creation authorization.");
                }
                if (identityProtected)
                {
                    // Resolve the recorded identity overlap before path checks can retire the preparation.
                    throw RemoteCreationIdentityReconciliationRequired(pending);
                }
                return await CreateRemotePlaceholderCoordinatedAsync(pending.EffectiveChange(original), pending.Identity.ItemId,
                    options, pending, original, pending.Resolution, pending.ResolutionConflictId, request, cancellationToken).ConfigureAwait(false);
            }
        }

        RemoteEntryContext context = await ReadRemoteEntryContextAsync(change, cancellationToken)
            .ConfigureAwait(false);
        bool upsert = change.Kind is CloudRemoteChangeKind.FileUpsert or CloudRemoteChangeKind.DirectoryUpsert;
        bool explicitIdMismatch = change.ItemId is Guid explicitId && context.LocalState is { } resolved &&
            resolved.ItemId != explicitId;
        if (((upsert || change.Kind == CloudRemoteChangeKind.MetadataUpdate) && explicitIdMismatch) ||
            (upsert && ((context.ByItemId is not null && context.ByItemId.RemoteId != change.RemoteId) ||
                (context.LocalState is not null && context.LocalState.Kind != change.ItemKind))))
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change, context.LocalState, CloudRemoteConflictReason.PathCollision));
        }
        if (change.Kind is CloudRemoteChangeKind.Move)
        {
            return await ApplyRemoteMoveAsync(change, context, options, request, cancellationToken)
                .ConfigureAwait(false);
        }

        if (change.Kind is CloudRemoteChangeKind.Delete)
        {
            return await ApplyRemoteDeleteAsync(change, context, options, request!, cancellationToken)
                .ConfigureAwait(false);
        }

        bool pathExists = File.Exists(ToFullPath(change.RelativePath)) ||
            Directory.Exists(ToFullPath(change.RelativePath));

        bool pathBelongsToAnotherItem = context.ByPath is not null &&
            !context.ByPath.IsTombstone &&
            (context.ByRemoteId is null || context.ByRemoteId.ItemId != context.ByPath.ItemId) &&
            (change.ItemId is null || context.ByItemId is null ||
             context.ByItemId.ItemId != context.ByPath.ItemId);
        if (pathBelongsToAnotherItem ||
            (context.ByPath is not null &&
             context.LocalState is not null &&
             context.ByPath.ItemId != context.LocalState.ItemId &&
             !context.ByPath.IsTombstone))
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                context.LocalState,
                CloudRemoteConflictReason.PathCollision));
        }

        if (pathExists && context.LocalState is null && context.ByPath is null)
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                localState: null,
                CloudRemoteConflictReason.PathCollision));
        }

        if (change.Kind == CloudRemoteChangeKind.MetadataUpdate && request is not null && creationResolution is null &&
            context.LocalState is { } metadataOwner && metadataOwner.RemoteRevision == change.RemoteRevision)
        {
            await RequireCorrelatedRemoteMetadataProjectionAsync(change, metadataOwner.ItemId, cancellationToken).ConfigureAwait(false);
        }

        if (change.PreviousRemoteRevision is not null &&
            (context.LocalState is null || !string.Equals(
                context.LocalState.RemoteRevision,
                change.PreviousRemoteRevision,
                StringComparison.Ordinal)))
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                context.LocalState,
                CloudRemoteConflictReason.StaleRemoteRevision));
        }

        bool fileMetadataConflict = false;
        if (options.PreserveUnsynchronizedLocalContent &&
            context.LocalState is not null && context.LocalOperations.Count != 0)
        {
            CloudRemoteConflictReason reason = GetLocalUpdateConflictReason(change, context.LocalOperations);
            if (change.Kind != CloudRemoteChangeKind.FileUpsert || reason != CloudRemoteConflictReason.Metadata)
            {
                return RemoteEntryOutcome.ConflictResult(CreateConflict(change, context.LocalState, reason));
            }
            fileMetadataConflict = true;
        }

        if (!upsert && context.LocalState is null)
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                localState: null,
                CloudRemoteConflictReason.MissingItem));
        }

        if (context.LocalState is not null &&
            !string.Equals(
                context.LocalState.RelativePath,
                change.RelativePath,
                StringComparison.OrdinalIgnoreCase))
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                context.LocalState,
                fileMetadataConflict ? CloudRemoteConflictReason.Content : CloudRemoteConflictReason.Move));
        }

        Guid itemId = context.LocalState?.ItemId ?? change.ItemId ?? Guid.NewGuid();
        bool localExists = change.ItemKind is CloudItemKind.Directory
            ? Directory.Exists(ToFullPath(change.RelativePath))
            : File.Exists(ToFullPath(change.RelativePath));
        CloudLocalFileBinding? metadataBinding = null;
        IReadOnlyList<RemoteMetadataIntent> metadataGrants = [];
        if (context.LocalState is not null && localExists)
        {
            CloudItem item = CreateItemReference(change.RelativePath, change.ItemKind);
            CloudItemSnapshot snapshot = await item.InspectAsync(cancellationToken)
                .ConfigureAwait(false);
            metadataBinding = snapshot.LocalBinding;
            if (!snapshot.IsPlaceholder || ((options.PreserveUnsynchronizedLocalContent || requireCleanFileForResolution) &&
                HasUnverifiedFileContent(change, snapshot.SynchronizationState, snapshot.ModifiedDataSize)))
            {
                return RemoteEntryOutcome.ConflictResult(CreateConflict(
                    change,
                    context.LocalState,
                    CloudRemoteConflictReason.Content));
            }

            // All update variants can write attributes. Consult the durable attribution
            // evidence even if the watcher has not published an observation yet.
            if (options.PreserveUnsynchronizedLocalContent)
            {
                if (fileMetadataConflict)
                {
                    return RemoteEntryOutcome.ConflictResult(CreateConflict(change, context.LocalState, CloudRemoteConflictReason.Metadata));
                }
                await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                (bool requiresReconciliation, IReadOnlyList<RemoteMetadataIntent> grants) = await ReadRemoteMetadataProtectionAsync(
                    transaction, itemId, change.RelativePath, metadataBinding, preparation: null, cancellationToken).ConfigureAwait(false);
                if (requiresReconciliation)
                {
                    return RemoteEntryOutcome.ConflictResult(CreateConflict(change, context.LocalState, CloudRemoteConflictReason.Metadata));
                }
                metadataGrants = grants;
            }

            if (options.PreserveUnsynchronizedLocalContent &&
                snapshot.SynchronizationState is CloudSynchronizationState.NotInSync)
            {
                return RemoteEntryOutcome.ConflictResult(CreateConflict(
                    change,
                    context.LocalState,
                    change.Kind is CloudRemoteChangeKind.MetadataUpdate
                        ? CloudRemoteConflictReason.Metadata
                        : CloudRemoteConflictReason.Content));
            }
        }

        if (fileMetadataConflict)
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(change, context.LocalState, CloudRemoteConflictReason.Content));
        }

        if (!upsert && (context.LocalState is null || !localExists))
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                context.LocalState,
                CloudRemoteConflictReason.MissingItem));
        }

        if (upsert && (context.LocalState is null || !localExists))
        {
            return await CreateRemotePlaceholderCoordinatedAsync(change, itemId, options, pending: null,
                creationResolution?.Original ?? change, creationResolution?.Decision, creationResolution?.ConflictId,
                request, cancellationToken).ConfigureAwait(false);
        }

        // Register suppression only after all conflict checks that can return
        // without mutating the namespace. A conflict must not leave behind a
        // record that could consume an unrelated future local observation.
        Guid? suppressionId = null;
        RemoteMetadataIntent? metadataIntent = null;
        bool metadataPreparationCommitStarted = false;
        bool nativeMetadataAttempted = false;
        try
        {
            metadataIntent = await PrepareRemoteMetadataIntentAsync(change, itemId, metadataBinding, options, metadataProjectionName,
                () => metadataPreparationCommitStarted = true, cancellationToken)
                .ConfigureAwait(false);
            if (upsert && options.SuppressLocalEcho)
            {
                suppressionId = await RegisterRemoteEchoSuppressionAsync(
                        change,
                        itemId,
                        CloudStateOperationKind.ContentUpdate,
                        options,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (context.LocalState is null || !localExists)
            {
                await CreateRemotePlaceholderAsync(change, itemId, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                CloudPlaceholderMutationResult updated = await UpdateRemotePlaceholderAsync(
                    change, context.LocalState!, options, metadataBinding, metadataIntent, metadataGrants, metadataProjectionName,
                    requireCleanFileForResolution, () => nativeMetadataAttempted = true, cancellationToken)
                    .ConfigureAwait(false);
                if (metadataIntent is not null && (metadataIntent.Binding is null || updated.Snapshot.LocalBinding != metadataIntent.Binding))
                { metadataIntent = metadataIntent with { RequiresReconciliation = true }; }
                if (metadataIntent is { Coordinated: true, RequiresReconciliation: false, Binding: { } completedBinding })
                { _metadataEchoCall?.Record(metadataIntent.ItemId, completedBinding); }
            }
        }
        catch (Exception exception)
        {
            if (metadataProjectionName is not null && metadataPreparationCommitStarted && !nativeMetadataAttempted)
            {
                // A failed preparation commit can itself be durable. Look it up even
                // when preparation did not return an intent to this call.
                try
                {
                    if (await RecordUnattemptedRemoteMetadataAsync(metadataProjectionName).ConfigureAwait(false))
                    { metadataIntent = null; }
                }
                catch (Exception cleanup)
                {
                    exception.Data["CfSharp.RemoteMetadataPreparationCleanup"] = cleanup;
                    ExceptionDispatchInfo.Throw(exception);
                }
            }
            if (suppressionId is Guid registeredSuppressionId)
            {
                await RemoveRemoteEchoSuppressionAsync(registeredSuppressionId).ConfigureAwait(false);
            }

            if (exception is RemotePlaceholderWriteConflictException conflict)
            {
                // Preserve reconciliation evidence when the final guard rejects a prepared write.
                return RemoteEntryOutcome.ConflictResult(CreateConflict(change, context.LocalState, conflict.Reason)) with
                {
                    MetadataIntent = metadataIntent is null ? null : metadataIntent with { RequiresReconciliation = true },
                };
            }
            throw;
        }

        return RemoteEntryOutcome.AppliedResult with { MetadataIntent = metadataIntent };
    }

    private async ValueTask<CloudItemSnapshot?> CaptureInlineMoveSourceAsync(CloudRemoteConflict conflict,
        CancellationToken cancellationToken)
    {
        CloudRemoteChange change = conflict.Change;
        if (conflict.LocalState is not { IsTombstone: false } owner || owner.Kind != change.ItemKind ||
            owner.RemoteId != change.RemoteId || (change.ItemId.HasValue && change.ItemId != owner.ItemId) ||
            !CloudDirectoryStateProjection.SamePath(owner.RelativePath, change.PreviousRelativePath!))
        {
            return null;
        }

        try
        {
            CloudItemSnapshot source = await CreateItemReference(change.PreviousRelativePath!, change.ItemKind)
                .InspectAsync(cancellationToken).ConfigureAwait(false);
            return source.IsPlaceholder && source.LocalBinding is not null &&
                (!owner.LocalFileId.HasValue || owner.LocalFileId == source.LocalFileId) &&
                CloudPlaceholderIdentity.TryDecode(source.PlaceholderIdentity.Span, out CloudPlaceholderIdentity? identity) &&
                identity.ItemId == owner.ItemId && identity.RemoteId == owner.RemoteId ? source : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or CloudFilesException or ArgumentException)
        {
            return null;
        }
    }

    private async ValueTask<RemoteEntryOutcome> ApplyRemoteMoveAsync(
        CloudRemoteChange change,
        RemoteEntryContext context,
        CloudRemoteApplyOptions options,
        RemoteChangeRequest? request,
        CancellationToken cancellationToken,
        CloudItemSnapshot? authorizedSource = null)
    {
        CloudItemState? localState = context.LocalState;
        bool directoryMove = change.ItemKind == CloudItemKind.Directory;
        if (localState is null)
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                localState: null,
                CloudRemoteConflictReason.MissingItem));
        }

        if (change.PreviousRemoteRevision is not null && !string.Equals(
                localState.RemoteRevision,
                change.PreviousRemoteRevision,
                StringComparison.Ordinal))
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                localState,
                CloudRemoteConflictReason.StaleRemoteRevision));
        }

        if (!string.Equals(
                localState.RelativePath,
                change.PreviousRelativePath,
                StringComparison.OrdinalIgnoreCase))
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                localState,
                CloudRemoteConflictReason.Move));
        }

        if (options.PreserveUnsynchronizedLocalContent && context.LocalOperations.Count != 0)
        {
            RemoteMoveIntent? evidence = !directoryMove && request is not null
                ? await CaptureRemoteFileMoveConflictAsync(change, localState, request, context.LocalOperations, cancellationToken)
                    .ConfigureAwait(false)
                : null;
            return RemoteEntryOutcome.ConflictResult(CreateConflict(change, localState, CloudRemoteConflictReason.Move)) with
            {
                FileMoveIntent = evidence,
            };
        }

        if (context.ByPath is not null &&
            context.ByPath.ItemId != localState.ItemId &&
            !context.ByPath.IsTombstone)
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                localState,
                CloudRemoteConflictReason.PathCollision));
        }

        string sourceFullPath = ToFullPath(change.PreviousRelativePath!);
        bool sourceExists = change.ItemKind is CloudItemKind.Directory
            ? Directory.Exists(sourceFullPath)
            : File.Exists(sourceFullPath);
        if (!sourceExists)
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                localState,
                localState.IsTombstone
                    ? CloudRemoteConflictReason.MissingItem
                    : CloudRemoteConflictReason.Move));
        }

        CloudItem source = CreateItemReference(change.PreviousRelativePath!, change.ItemKind);
        CloudItemSnapshot snapshot = await source.InspectAsync(cancellationToken).ConfigureAwait(false);
        if (authorizedSource is not null && (snapshot.LocalBinding != authorizedSource.LocalBinding ||
            !snapshot.PlaceholderIdentity.Span.SequenceEqual(authorizedSource.PlaceholderIdentity.Span)))
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(change, localState, CloudRemoteConflictReason.Move));
        }
        if (!snapshot.IsPlaceholder ||
            (options.PreserveUnsynchronizedLocalContent &&
             snapshot.SynchronizationState is CloudSynchronizationState.NotInSync))
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(
                change,
                localState,
                CloudRemoteConflictReason.Move));
        }
        if (directoryMove && (!CloudPlaceholderIdentity.TryDecode(snapshot.PlaceholderIdentity.Span, out CloudPlaceholderIdentity? identity) ||
            identity.ItemId != localState.ItemId || identity.RemoteId != localState.RemoteId ||
            (change.ItemId.HasValue && change.ItemId != localState.ItemId)))
        {
            return RemoteEntryOutcome.ConflictResult(CreateConflict(change, localState, CloudRemoteConflictReason.Move));
        }

        if (request is not null && change.ItemKind == CloudItemKind.File)
        {
            RemoteMoveIntent? intent = await PrepareRemoteFileMoveAsync(change, localState, options, request,
                cancellationToken, authorizedSource: authorizedSource).ConfigureAwait(false);
            if (intent is null)
            {
                return RemoteEntryOutcome.ConflictResult(CreateConflict(change, localState,
                    authorizedSource is null ? CloudRemoteConflictReason.Metadata : CloudRemoteConflictReason.Move));
            }
            return await CompleteRemoteFileMoveAsync(change, intent, cancellationToken).ConfigureAwait(false);
        }

        if (options.PreserveUnsynchronizedLocalContent)
        {
            await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (await HasPendingMoveObservationAsync(transaction, localState, change.RelativePath, cancellationToken).ConfigureAwait(false))
            {
                return RemoteEntryOutcome.ConflictResult(CreateConflict(change, localState, CloudRemoteConflictReason.Metadata));
            }
        }

        return await MoveTrackedRemoteItemAsync(change, localState, options, CloudMoveOptions.Default,
            directoryMove ? new(authorizedSource ?? snapshot, request, ForceApply: authorizedSource is not null) : null,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<RemoteEntryOutcome> CompletePreparedRemoteDirectoryMoveAsync(CloudRemoteChange change,
        CloudRemoteApplyOptions options, RemoteDirectoryMoveIntent intent, string preparationName,
        CancellationToken cancellationToken, Guid? conflictId = null)
    {
        CloudDirectoryMoveProof proof = intent.Proof;
        CloudItemState? localState = (await ReadRemoteEntryContextAsync(change, cancellationToken).ConfigureAwait(false)).LocalState;
        if (localState is null || localState.IsTombstone || localState.Kind != CloudItemKind.Directory ||
            localState.ItemId != proof.RootItemId || localState.RemoteId != change.RemoteId ||
            (!CloudDirectoryStateProjection.SamePath(localState.RelativePath, proof.SourceRelativePath) &&
             !CloudDirectoryStateProjection.SamePath(localState.RelativePath, proof.DestinationRelativePath)))
        {
            throw new IOException("The remote directory move no longer has its original durable owner.");
        }
        // The previous revision gates the original rename. A verified projection can
        // still settle its outcome after a later acknowledgement changes the revision.
        if (change.PreviousRemoteRevision is { } previous && localState.RemoteRevision != previous &&
            !await HasProjectedRemoteDirectoryMoveAsync(proof, localState, cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("The durable revision changed while the remote directory move was pending.");
        }

        return await MoveTrackedRemoteItemAsync(change, localState, options, new(proof),
            new(null, null) { OriginalTargetParent = intent.TargetParent, PreparationName = preparationName, ResolutionConflictId = conflictId }, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<RemoteEntryOutcome> MoveTrackedRemoteItemAsync(CloudRemoteChange change, CloudItemState localState,
        CloudRemoteApplyOptions options, CloudMoveOptions moveOptions, RemoteDirectoryMove? directoryMove,
        CancellationToken cancellationToken)
    {
        CloudItem source = CreateItemReference(change.PreviousRelativePath!, change.ItemKind);
        CloudDirectory destination = GetDirectory(Path.GetDirectoryName(change.RelativePath) ?? string.Empty);
        string destinationName = Path.GetFileName(change.RelativePath);
        Guid? suppressionId = null;
        if (options.SuppressLocalEcho)
        {
            if (directoryMove is not null && moveOptions.DirectoryMoveProof is not null)
            {
                // Replay can complete an already-issued rename without another native notification.
                directoryMove = directoryMove with { RegisterEchoBeforeRename = RegisterMoveEchoAsync };
            }
            else
            {
                await RegisterMoveEchoAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        CloudItemMoveResult? moved;
        try
        {
            moved = await MoveCoreAsync(source, destination, destinationName, moveOptions,
                options.PreserveUnsynchronizedLocalContent ? (localState, suppressionId) : null,
                directoryMove, cancellationToken).ConfigureAwait(false);
            if (moved is null)
            {
                return RemoteEntryOutcome.ConflictResult(CreateConflict(change, localState, CloudRemoteConflictReason.Metadata));
            }
        }
        catch (Exception exception)
        {
            if (directoryMove?.Request is not null)
            {
                // Preparation can be durable even when CommitAsync throws. The reader
                // must recheck the recovery fence without waiting for a rename notification.
                Volatile.Read(ref _localChangeFeed)?.SignalAvailable();
            }
            if (suppressionId is Guid registeredSuppressionId)
            {
                await RemoveRemoteEchoSuppressionAsync(registeredSuppressionId).ConfigureAwait(false);
            }

            if (exception is RemoteDirectoryMoveConflictException conflict)
            {
                return RemoteEntryOutcome.ConflictResult(CreateConflict(change, localState, conflict.Reason)) with
                {
                    DeferConflictResolution = true,
                    DirectoryMoveIntent = conflict.Proof is { } proof
                        ? new(proof, PreserveContent: true, ForceApply: false, conflict.TargetParent) : null,
                };
            }
            throw;
        }
        string? preparationName = directoryMove?.Request is { } request
            ? RemoteMoveIntent.DirectoryName(request.Batch.BatchId, request.EntryIndex) : directoryMove?.PreparationName;
        if (preparationName is not null && moved.DirectoryReconciliation is { } projection)
        {
            await SettleRemoteDirectoryMoveRevisionAsync(change, localState, preparationName, projection, cancellationToken).ConfigureAwait(false);
            return RemoteEntryOutcome.AppliedResult;
        }
        await UpdateRemoteItemRevisionAsync(
                localState.ItemId,
                change.RemoteId,
                change.RelativePath,
                change.ItemKind,
                change.RemoteRevision,
                isTombstone: false,
                cancellationToken)
            .ConfigureAwait(false);
        return RemoteEntryOutcome.AppliedResult;

        async ValueTask RegisterMoveEchoAsync(CancellationToken token)
        {
            suppressionId = await RegisterRemoteEchoSuppressionAsync(change, localState.ItemId,
                CloudStateOperationKind.Move, options, token).ConfigureAwait(false);
        }
    }

    private async ValueTask<RemoteEntryContext> ReadRemoteEntryContextAsync(
        CloudRemoteChange change,
        CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await (_stateStore ?? throw new InvalidOperationException(
                "The cloud file system has no open state store.")).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        CloudItemState? byRemoteId = await transaction.Items
            .GetByRemoteIdAsync(change.RemoteId, cancellationToken)
            .ConfigureAwait(false);
        CloudItemState? byItemId = change.ItemId is Guid itemId
            ? await transaction.Items.GetByItemIdAsync(itemId, cancellationToken).ConfigureAwait(false)
            : null;
        CloudItemState? byPath = await transaction.Items
            .GetByRelativePathAsync(change.RelativePath, cancellationToken)
            .ConfigureAwait(false);
        CloudItemState? byPreviousPath = change.PreviousRelativePath is null
            ? null
            : await transaction.Items
                .GetByRelativePathAsync(change.PreviousRelativePath, cancellationToken)
                .ConfigureAwait(false);
        // A retired path is history, not an identity match for a distinct birth. Explicit
        // identity/remote lookup still permits intentional resurrection of that same item.
        bool birth = change.Kind is CloudRemoteChangeKind.FileUpsert or CloudRemoteChangeKind.DirectoryUpsert;
        CloudItemState? pathState = birth && byPath?.IsTombstone == true ? null : byPath;
        CloudItemState? localState = byRemoteId ?? byItemId ?? byPreviousPath ?? pathState;
        IReadOnlyList<CloudOperationJournalEntry> operations = localState is null
            ? []
            : await ReadValidatedRemoteLocalOperationsAsync(
                    transaction,
                    localState.ItemId,
                    maximumCount: int.MaxValue,
                    cancellationToken)
                .ConfigureAwait(false);
        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        return new RemoteEntryContext(
            localState,
            byRemoteId,
            byItemId,
            byPath,
            byPreviousPath,
            operations);
    }

    private static async ValueTask<IReadOnlyList<CloudOperationJournalEntry>> ReadValidatedRemoteLocalOperationsAsync(
        ICloudStateTransaction transaction, Guid itemId, int maximumCount, CancellationToken cancellationToken)
    {
        IReadOnlyList<CloudOperationJournalEntry> operations = await transaction.Operations.ListByItemIdAsync(
            itemId, maximumCount, cancellationToken).ConfigureAwait(false);
        if (operations.Count == 0) { return operations; }

        // Inspect the receipt in the same transaction as the journal row. Waiting
        // while holding that transaction could block the worker that clears it.
        HashSet<string>? pending = await CloudLocalChangeFeed.ReadPendingObservationValidationsAsync(
            transaction, cancellationToken).ConfigureAwait(false);
        if (pending is not null && operations.Any(operation => pending.Contains(CloudLocalChangeFeed.SecurityValidationName(operation.OperationId))))
        {
            throw new IOException($"A local journal observation for item '{itemId}' is awaiting identity validation. Retry the original remote change.");
        }
        return operations;
    }

    private async ValueTask<Guid> RegisterRemoteEchoSuppressionAsync(
        CloudRemoteChange change,
        Guid itemId,
        CloudStateOperationKind kind,
        CloudRemoteApplyOptions options,
        CancellationToken cancellationToken)
    {
        Guid suppressionId = Guid.NewGuid();
        await using ICloudStateTransaction transaction = await (_stateStore ?? throw new InvalidOperationException(
                "The cloud file system has no open state store.")).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        await transaction.EchoSuppressions.UpsertAsync(
            new CloudEchoSuppressionState(
                suppressionId,
                itemId,
                kind,
                change.RelativePath,
                Encoding.UTF8.GetBytes(CloudEchoSuppressionState.RemoteChangePayloadPrefix + change.ChangeId),
                DateTimeOffset.UtcNow + options.EchoSuppressionLifetime,
                change.PreviousRelativePath,
                options.EchoSuppressionObservationCount),
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return suppressionId;
    }

    private async ValueTask RemoveRemoteEchoSuppressionAsync(Guid suppressionId)
    {
        try
        {
            await using ICloudStateTransaction transaction = await (_stateStore ?? throw new InvalidOperationException(
                    "The cloud file system has no open state store.")).BeginTransactionAsync(CancellationToken.None)
                .ConfigureAwait(false);
            await transaction.EchoSuppressions.RemoveAsync(suppressionId, CancellationToken.None)
                .ConfigureAwait(false);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Preserve the original namespace failure; a later expiry cleanup can remove a
            // record if the state store is temporarily unavailable during rollback.
        }
    }

    private async ValueTask CreateRemotePlaceholderAsync(
        CloudRemoteChange change,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        CloudPlaceholderIdentity identity = new(itemId, change.RemoteId, change.RemoteRevision);
        string parentPath = Path.GetDirectoryName(change.RelativePath) ?? string.Empty;
        string name = Path.GetFileName(change.RelativePath);
        CloudDirectory parent = GetDirectory(parentPath);
        if (change.Kind is CloudRemoteChangeKind.FileUpsert)
        {
            CloudFilePlaceholderSpec specification = CloudFilePlaceholderSpec
                .CreateBuilder(name, identity, change.Length!.Value)
                .WithMetadata(change.Metadata!)
                .WithInSyncState(true)
                .Build();
            await parent.CreatePlaceholderAsync(specification, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        CloudDirectoryPlaceholderSpec directory = CloudDirectoryPlaceholderSpec
            .CreateBuilder(name, identity)
            .WithMetadata(change.Metadata!)
            .WithInSyncState(true)
            .Build();
        await parent.CreatePlaceholderAsync(directory, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<CloudPlaceholderMutationResult> UpdateRemotePlaceholderAsync(
        CloudRemoteChange change,
        CloudItemState localState,
        CloudRemoteApplyOptions options,
        CloudLocalFileBinding? metadataBinding,
        RemoteMetadataIntent? metadataIntent,
        IReadOnlyList<RemoteMetadataIntent> metadataGrants,
        string? metadataProjectionName,
        bool requireCleanFileForResolution,
        Action recordNativeAttempt,
        CancellationToken cancellationToken)
    {
        CloudPlaceholderIdentity identity = new(
            localState.ItemId,
            change.RemoteId,
            change.RemoteRevision);
        CloudPlaceholderPatch.Builder builder = CloudPlaceholderPatch.CreateBuilder()
            .WithIdentity(identity)
            .WithMetadata(change.Metadata!)
            .WithInSyncState(true);
        if (change.Kind is CloudRemoteChangeKind.FileUpsert)
        {
            // Changing the identity alone leaves hydrated ranges readable as the old
            // revision. Invalidate them atomically with the new identity and metadata.
            // Windows rejects dehydration when pin/content policy forbids it; do not
            // silently unpin the file or publish a revision with stale cached bytes.
            builder.WithFileSize(change.Length!.Value);
            if (change.Length.Value != 0)
            {
                builder.WithFullDehydration();
            }
            else
            {
                // The default native metadata filter skips zero-valued fields on some
                // supported builds. Pass through the explicit zero length to truncate.
                builder.WithMetadata(change.Metadata!, CloudMetadataWriteMode.PassThrough);
            }
        }

        bool verifyInSync = options.PreserveUnsynchronizedLocalContent || requireCleanFileForResolution;
        if (verifyInSync)
        {
            builder.WithInSyncVerification();
        }

        CloudItem item = CreateItemReference(change.RelativePath, change.ItemKind);
        bool fileMetadataConflict = false;
        return await UpdatePlaceholderAsync(item, builder.Build(), cancellationToken,
            verifyInSync ? AcquireGuardAsync : null,
            handle =>
            {
                using SafeFileHandle reference = new(handle, ownsHandle: false);
                LocalCloudItemInspection target = CloudItemInspector.Inspect(reference, item.FullPath, item.Kind, SyncRootPath);
                if (target.LocalBinding != metadataBinding ||
                    !CloudPlaceholderIdentity.TryDecode(target.PlaceholderIdentity, out CloudPlaceholderIdentity? identity) ||
                    identity.ItemId != localState.ItemId ||
                    !CloudDirectoryStateProjection.SamePath(WindowsFileMetadata.ReadFinalPath(handle), item.FullPath))
                {
                    throw new RemotePlaceholderWriteConflictException(CloudRemoteConflictReason.PathCollision);
                }
                if (verifyInSync && (target.SynchronizationState == CloudSynchronizationState.NotInSync ||
                    HasUnverifiedFileContent(change, target.SynchronizationState, target.ModifiedDataSize)))
                {
                    throw new RemotePlaceholderWriteConflictException(change.Kind == CloudRemoteChangeKind.MetadataUpdate
                        ? CloudRemoteConflictReason.Metadata : CloudRemoteConflictReason.Content);
                }
                if ((!requireCleanFileForResolution && fileMetadataConflict) || metadataGrants.Any(grant => !_metadataEchoAuthority.IsAuthorized(grant)))
                {
                    throw new RemotePlaceholderWriteConflictException(CloudRemoteConflictReason.Metadata);
                }
                recordNativeAttempt();
            },
            metadataProjectionName is not null && metadataIntent is not null
                ? () => RecordRemoteMetadataNativeWriteAsync(metadataProjectionName, metadataIntent)
                : null,
            metadataProjectionName is not null && metadataIntent is not null
                ? (transaction, projectedAt, token) => StageRemoteMetadataProjectionAsync(transaction, metadataProjectionName,
                    metadataIntent, projectedAt, token)
                : null).ConfigureAwait(false);

        async ValueTask<IDisposable> AcquireGuardAsync(CancellationToken token)
        {
            (IDisposable publication, fileMetadataConflict) = await GuardRemotePlaceholderWriteAsync(
                change, localState.ItemId, metadataBinding, metadataIntent, token).ConfigureAwait(false);
            return publication;
        }
    }

    private async ValueTask<(IDisposable Publication, bool FileMetadataConflict)> GuardRemotePlaceholderWriteAsync(CloudRemoteChange change, Guid itemId,
        CloudLocalFileBinding? binding, RemoteMetadataIntent? preparation, CancellationToken cancellationToken)
    {
        IDisposable publication = await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            CloudItemState? owner = await transaction.Items.GetByRelativePathAsync(change.RelativePath, cancellationToken).ConfigureAwait(false);
            if (owner is null || owner.IsTombstone || owner.ItemId != itemId)
            {
                throw new RemotePlaceholderWriteConflictException(CloudRemoteConflictReason.PathCollision);
            }
            (bool requiresReconciliation, _) = await ReadRemoteMetadataProtectionAsync(transaction, itemId, change.RelativePath,
                binding, preparation, cancellationToken).ConfigureAwait(false);
            bool fileUpsert = change.Kind == CloudRemoteChangeKind.FileUpsert;
            if (requiresReconciliation && !fileUpsert)
            {
                throw new RemotePlaceholderWriteConflictException(CloudRemoteConflictReason.Metadata);
            }
            IReadOnlyList<CloudOperationJournalEntry> operations = await ReadValidatedRemoteLocalOperationsAsync(
                transaction, itemId, maximumCount: int.MaxValue, cancellationToken).ConfigureAwait(false);
            CloudRemoteConflictReason? journalConflict = operations.Count == 0 ? null : GetLocalUpdateConflictReason(change, operations);
            if (journalConflict is { } reason && (!fileUpsert || reason != CloudRemoteConflictReason.Metadata))
            {
                throw new RemotePlaceholderWriteConflictException(reason);
            }
            // An already published metadata observation cannot establish that the
            // file is still clean. Classify it using the native update handle.
            return (publication, requiresReconciliation || journalConflict.HasValue);
        }
        catch
        {
            publication.Dispose();
            throw;
        }
    }

    private static bool HasUnverifiedFileContent(CloudRemoteChange change, CloudSynchronizationState state, long? modifiedDataSize) =>
        change.Kind == CloudRemoteChangeKind.FileUpsert && (state != CloudSynchronizationState.InSync || modifiedDataSize != 0);

    private static CloudRemoteConflictReason GetLocalUpdateConflictReason(CloudRemoteChange change,
        IReadOnlyList<CloudOperationJournalEntry> operations) =>
        change.Kind == CloudRemoteChangeKind.MetadataUpdate || operations.All(operation => operation.Kind == CloudStateOperationKind.MetadataUpdate)
            ? CloudRemoteConflictReason.Metadata : CloudRemoteConflictReason.Content;

    private async ValueTask<RemoteMetadataIntent?> PrepareRemoteMetadataIntentAsync(CloudRemoteChange change,
        Guid itemId, CloudLocalFileBinding? binding, CloudRemoteApplyOptions options, string? metadataProjectionName,
        Action recordPreparationCommit, CancellationToken cancellationToken)
    {
        bool passthrough = !options.SuppressLocalEcho;
        bool coordinated = !passthrough && options.AttributeEchoPolicy == CloudRemoteAttributeEchoPolicy.CallerCoordinated;
        using IDisposable publication = await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false);
        await using ICloudStateTransaction preparation = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<CloudStateCheckpoint> checkpoints = await preparation.Checkpoints.ListAsync(
            RemoteMetadataIntent.ItemPrefix(itemId), cancellationToken).ConfigureAwait(false);
        RemoteMetadataIntent[] previousIntents = checkpoints.Select(RemoteMetadataIntent.Decode)
            .Where(intent => intent.Covers(change.RelativePath) || (binding is not null && intent.Binding == binding))
            .ToArray();
        Guid callId = _metadataEchoCall?.Id ?? Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool retainTimeHistory = change.ItemKind == CloudItemKind.Directory ||
            (change.Kind == CloudRemoteChangeKind.MetadataUpdate && !passthrough &&
             (change.Metadata!.CreationTime.HasValue || change.Metadata.LastWriteTime.HasValue));
        if (retainTimeHistory)
        {
            // A directory's generic notification does not carry the cause or generation.
            // Even an attribute-only update needs history if a file later occupies the path.
            // Keep markers from calls that can still write into a replacement watcher.
            string timeObservation = change.ItemKind == CloudItemKind.Directory
                ? RemoteMetadataIntent.DirectoryTimeObservationName(change.RelativePath)
                : RemoteMetadataIntent.FileTimeObservationName(change.RelativePath);
            await preparation.Checkpoints.UpsertAsync(new(timeObservation, callId.ToByteArray(), now),
                cancellationToken).ConfigureAwait(false);
        }
        // Unrelated default upserts keep their existing echo handling. An upsert with
        // attribution history must establish its own policy before writing attributes.
        if (change.Kind != CloudRemoteChangeKind.MetadataUpdate && !passthrough && !coordinated && previousIntents.Length == 0)
        {
            if (retainTimeHistory)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _metadataEchoCall?.TrackPreparation();
                await preparation.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            return null;
        }

        RemoteMetadataIntent intent = new(Guid.NewGuid(), callId, itemId,
            change.RelativePath, binding, coordinated, Completed: false)
        { Passthrough = passthrough };
        HashSet<string>? retainedProjections = previousIntents.Length == 0 ? null :
            await RemoteMetadataProjection.ReadRetainedReceiptNamesAsync(preparation.Checkpoints, cancellationToken).ConfigureAwait(false);
        if (passthrough && change.ItemKind == CloudItemKind.File)
        {
            if (change.Kind == CloudRemoteChangeKind.MetadataUpdate &&
                (change.Metadata!.CreationTime.HasValue || change.Metadata.LastWriteTime.HasValue))
            {
                // Only confirmation of this write can retire its marker. A later
                // confirmed write cannot account for an earlier queued notification.
                await preparation.Checkpoints.UpsertAsync(new(intent.ProvisionalFileTimeObservationName, callId.ToByteArray(), now),
                    cancellationToken).ConfigureAwait(false);
            }

            // Revoke earlier provider-issued upsert tickets in the same transaction
            // that switches policy, before the native write can queue a notification.
            // A queued observation can carry a time earlier than this switch.
            IReadOnlyList<CloudEchoSuppressionState> tickets = await preparation.EchoSuppressions
                .ListActiveAsync(DateTimeOffset.MinValue, cancellationToken).ConfigureAwait(false);
            foreach (CloudEchoSuppressionState ticket in tickets)
            {
                if (ticket.ItemId == itemId && ticket.IsRemoteUpsertContentEcho)
                {
                    await preparation.EchoSuppressions.RemoveAsync(ticket.SuppressionId, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        foreach (RemoteMetadataIntent previous in previousIntents)
        {
            // Keep unresolved observations and other generations for reconciliation,
            // while revoking any earlier permission before the native write.
            bool replaceable = previous.Reconciled || previous.IsConfirmedPassthrough ||
                _metadataEchoAuthority.IsAuthorized(previous) ||
                (previous.CallId == intent.CallId && !previous.UsesReconciliationPolicy &&
                    !previous.RequiresReconciliation && !previous.Superseded);
            bool replacesPriorReceipt = previous.Completed && replaceable && !previous.RequiresReconciliation && previous.Binding == binding;
            if (replacesPriorReceipt && previous.Covers(change.RelativePath) && retainedProjections?.Contains(previous.Name) != true)
            {
                await previous.RemoveAsync(preparation.Checkpoints, cancellationToken).ConfigureAwait(false);
            }
            else if (!previous.Superseded)
            {
                // After a move, retire replaceable evidence but keep its historical path.
                // The new preparation protects the same binding and the native guard still
                // checks the original grant's expiry before attempting the write.
                RemoteMetadataIntent superseded = previous with
                {
                    Superseded = true,
                    Reconciled = previous.Reconciled || replacesPriorReceipt,
                };
                await superseded.PersistAsync(preparation.Checkpoints, now, cancellationToken).ConfigureAwait(false);
            }
        }
        await intent.PersistAsync(preparation.Checkpoints, now, cancellationToken).ConfigureAwait(false);
        if (metadataProjectionName is not null)
        {
            CloudItemState? original = await preparation.Items.GetByRelativePathAsync(change.RelativePath, cancellationToken).ConfigureAwait(false);
            if (original is null || original.IsTombstone || original.ItemId != itemId)
            { throw MetadataProjectionUnresolved(change, "the original official item is unavailable"); }
            RemoteMetadataProjection projection = new(itemId, intent.Id, ProjectedAtTicks: 0,
                OriginalRowFingerprint: RemoteMetadataProjection.Fingerprint(original));
            await preparation.Checkpoints.UpsertAsync(projection.ToCheckpoint(metadataProjectionName, now), cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        _metadataEchoCall?.TrackPreparation();
        recordPreparationCommit();
        await preparation.CommitAsync(cancellationToken).ConfigureAwait(false);
        return intent;
    }

    private static async ValueTask CompleteRemoteMetadataIntentAsync(ICloudStateTransaction transaction,
        RemoteEntryOutcome outcome, CancellationToken cancellationToken)
    {
        if (outcome.MetadataIntent is { } intent)
        {
            RemoteMetadataIntent retained = await ReadPreparedRemoteMetadataIntentAsync(transaction, intent, cancellationToken).ConfigureAwait(false);

            // The feed can record a local observation after preparation commits.
            // Complete the retained receipt and merge any uncertainty found during the native update.
            // Completion shares the outcome commit. A failed/ambiguous commit cannot grant
            // authority: activation also requires this public call to return successfully.
            RemoteMetadataIntent completed = retained with
            {
                Completed = true,
                NativeWriteApplied = outcome.Status == CloudRemoteApplyEntryStatus.Applied,
                RequiresReconciliation = retained.RequiresReconciliation || intent.RequiresReconciliation,
            };
            await completed.PersistAsync(transaction.Checkpoints, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<RemoteMetadataIntent> ReadPreparedRemoteMetadataIntentAsync(
        ICloudStateTransaction transaction, RemoteMetadataIntent intent, CancellationToken cancellationToken)
    {
        CloudStateCheckpoint checkpoint = await transaction.Checkpoints.GetAsync(intent.Name, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The prepared remote metadata receipt is missing.");
        RemoteMetadataIntent retained = RemoteMetadataIntent.Decode(checkpoint);
        if (retained.Name != intent.Name || retained.CallId != intent.CallId || retained.Completed ||
            retained.RelativePath != intent.RelativePath || retained.Binding != intent.Binding ||
            retained.Coordinated != intent.Coordinated || retained.Passthrough != intent.Passthrough)
        {
            throw new InvalidDataException("The prepared remote metadata receipt changed before completion.");
        }
        return retained;
    }

    private static async ValueTask<bool> HasPendingLocalObservationAsync(ICloudStateTransaction transaction, Guid itemId,
        string path, CancellationToken cancellationToken) =>
        await transaction.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(path), cancellationToken).ConfigureAwait(false) is not null ||
        await transaction.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(itemId), cancellationToken).ConfigureAwait(false) is not null;

    private async ValueTask<(bool RequiresReconciliation, IReadOnlyList<RemoteMetadataIntent> Grants)> ReadRemoteMetadataProtectionAsync(
        ICloudStateTransaction transaction, Guid itemId, string path, CloudLocalFileBinding? binding,
        RemoteMetadataIntent? preparation, CancellationToken cancellationToken)
    {
        if (await HasPendingLocalObservationAsync(transaction, itemId, path, cancellationToken).ConfigureAwait(false))
        { return (true, []); }
        if (preparation is not null)
        {
            RemoteMetadataIntent retained = await ReadPreparedRemoteMetadataIntentAsync(transaction, preparation, cancellationToken).ConfigureAwait(false);
            if (retained.RequiresReconciliation || retained.Reconciled || retained.Superseded) { return (true, []); }
        }
        IReadOnlyList<CloudStateCheckpoint> checkpoints = await transaction.Checkpoints.ListAsync(
            RemoteMetadataIntent.ItemPrefix(itemId), cancellationToken).ConfigureAwait(false);
        List<RemoteMetadataIntent> grants = [];
        foreach (CloudStateCheckpoint checkpoint in checkpoints)
        {
            RemoteMetadataIntent intent = RemoteMetadataIntent.Decode(checkpoint);
            bool sameObject = binding is not null && intent.Binding == binding;
            if (intent.Id == preparation?.Id || intent.Reconciled || (!intent.Covers(path) && !sameObject)) { continue; }

            // The declared writer guarantee covers entries in the current call. A
            // later call needs a live grant even when the earlier outcome was confirmed.
            bool currentCall = intent.CallId == _metadataEchoCall?.Id;
            bool lostCoordination = intent.Coordinated && (!sameObject || intent.Superseded ||
                (!currentCall && !_metadataEchoAuthority.IsAuthorized(intent)));
            if (intent.RequiresReconciliation || intent.UsesReconciliationPolicy || lostCoordination ||
                (intent.HasUnconfirmedOutcome && !currentCall))
            {
                return (true, []);
            }
            if (intent.Coordinated && !currentCall) { grants.Add(intent); }
        }
        return (false, grants);
    }

    private sealed class RemotePlaceholderWriteConflictException(CloudRemoteConflictReason reason) : Exception
    {
        internal CloudRemoteConflictReason Reason { get; } = reason;
    }

    private async ValueTask EndRemoteMetadataCallAsync(ICloudStateStore store, CloudMetadataEchoAuthority.Call call,
        CloudRemoteApplyOptions? coordinatedOptions = null)
    {
        using IDisposable? publication = call.HasMetadataPreparation
            ? await _metadataEchoAuthority.AcquirePublicationAsync(CancellationToken.None).ConfigureAwait(false) : null;
        try
        {
            await ConfirmRemoteMetadataOutcomesAsync(store, call).ConfigureAwait(false);
            if (coordinatedOptions is not null) { call.Authorize(coordinatedOptions); }
        }
        finally
        {
            _metadataEchoCall = null;
            call.Dispose();
            // A preparation commit can throw before any native call runs. Wake a legacy reader
            // even when no watcher event will arrive. Readers check retained evidence directly.
            if (call.HasMetadataPreparation) { Volatile.Read(ref _localChangeFeed)?.SignalAvailable(); }
        }
    }

    private static async ValueTask ConfirmRemoteMetadataOutcomesAsync(ICloudStateStore store, CloudMetadataEchoAuthority.Call call)
    {
        if (call.CommittedOutcomes.Count == 0) { return; }
        try
        {
            await using ICloudStateTransaction transaction = await store.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
            foreach (RemoteMetadataIntent outcome in call.CommittedOutcomes)
            {
                if (outcome.CallId != call.Id) { continue; }
                CloudStateCheckpoint? checkpoint = await transaction.Checkpoints.GetAsync(outcome.Name, CancellationToken.None).ConfigureAwait(false);
                if (checkpoint is not null)
                {
                    RemoteMetadataIntent intent = RemoteMetadataIntent.Decode(checkpoint);
                    if (intent.CallId != call.Id || !intent.NativeWriteApplied) { continue; }
                    RemoteMetadataIntent confirmed = intent with { OutcomeConfirmed = true };
                    await confirmed.PersistAsync(transaction.Checkpoints, DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
                }
                // Another entry in this call can replace the canonical receipt.
                // The committed outcome still confirms its own marker and records
                // any native binding uncertainty separately from feed observations.
                if (outcome.Passthrough && !outcome.RequiresReconciliation)
                {
                    await transaction.Checkpoints.RemoveAsync(outcome.ProvisionalFileTimeObservationName,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The apply outcome already returned successfully from its commit. Failure to
            // record that confirmation leaves the feed conservative, without failing the apply.
            System.Diagnostics.Activity? activity = CloudDiagnostics.StartActivity(
                "cfsharp.remote-metadata.outcome-confirmation", "remote-metadata.outcome-confirmation");
            CloudDiagnostics.RecordException(activity, exception);
            CloudDiagnostics.StopActivity(activity, "failed");
        }
    }

    private string ToFullPath(string relativePath) =>
        CloudItemPathResolver.Resolve(SyncRootPath, relativePath, allowRoot: false).FullPath;

    private async ValueTask UpdateRemoteItemRevisionAsync(
        Guid itemId,
        string remoteId,
        string relativePath,
        CloudItemKind kind,
        string revision,
        bool isTombstone,
        CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await (_stateStore ?? throw new InvalidOperationException(
                "The cloud file system has no open state store.")).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        CloudItemState? existing = await transaction.Items
            .GetByItemIdAsync(itemId, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            await transaction.Items.UpsertAsync(
                new CloudItemState(
                    existing.ItemId,
                    remoteId,
                    relativePath,
                    kind,
                    revision,
                    existing.LocalFileId,
                    isTombstone,
                    DateTimeOffset.UtcNow),
                cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static CloudRemoteConflict CreateConflict(
        CloudRemoteChange change,
        CloudItemState? localState,
        CloudRemoteConflictReason reason) =>
        new(change, localState, reason, DateTimeOffset.UtcNow);

    private static CloudRemoteChange CreateForceApplyChange(CloudRemoteChange change) =>
        new(
            change.ChangeId,
            change.Kind,
            change.RemoteId,
            change.RemoteRevision,
            change.ItemKind,
            change.RelativePath,
            change.ItemId,
            previousRemoteRevision: null,
            change.PreviousRelativePath,
            change.Length,
            change.Metadata,
            change.CursorAfter);

    private static CloudRemoteChange CreateConflictCopyChange(
        CloudRemoteChange change,
        string relativePath) =>
        new(
            change.ChangeId + ":keep-both",
            change.Kind,
            "cfsharp-conflict-" + Guid.NewGuid().ToString("N"),
            change.RemoteRevision,
            change.ItemKind,
            relativePath,
            Guid.NewGuid(),
            previousRemoteRevision: null,
            previousRelativePath: null,
            change.Length,
            change.Metadata,
            change.CursorAfter);

    private async ValueTask<CloudRemoteBatchState> PersistRemoteBatchOutcomeAsync(
        CloudRemoteChangeBatch batch,
        CloudRemoteBatchState previous,
        int appliedEntryCount,
        CloudRemoteChange change,
        RemoteEntryOutcome outcome,
        Guid? conflictId,
        ReadOnlyMemory<byte> cursor,
        CloudRemoteBatchStatus status,
        CancellationToken cancellationToken)
    {
        if (status is CloudRemoteBatchStatus.Applied &&
            (appliedEntryCount != batch.Changes.Count ||
             (batch.Changes.Count > 0 &&
              !string.Equals(change.ChangeId, batch.Changes[^1].ChangeId, StringComparison.Ordinal))))
        {
            throw new InvalidOperationException(
                $"Remote batch '{batch.BatchId}' cannot publish an incomplete applied state.");
        }

        bool completedMove = change.Kind == CloudRemoteChangeKind.Move && outcome.Status == CloudRemoteApplyEntryStatus.Applied;
        using IDisposable? publication = outcome.MetadataIntent is null && !completedMove ? null :
            await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false);
        await using ICloudStateTransaction transaction = await (_stateStore ?? throw new InvalidOperationException(
                "The cloud file system has no open state store.")).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        string? metadataProjectionName = change.Kind == CloudRemoteChangeKind.MetadataUpdate
            ? RemoteMetadataProjection.Name(batch, appliedEntryCount - 1) : null;
        using IDisposable? metadata = metadataProjectionName is not null && outcome.Status == CloudRemoteApplyEntryStatus.Applied
            ? await HoldRemoteMetadataOutcomeAsync(transaction, change, metadataProjectionName, outcome,
                cancellationToken).ConfigureAwait(false)
            : null;
        using RemoteNamespaceParentLease? deleteParents = change.Kind == CloudRemoteChangeKind.Delete && outcome.Conflict is null
            ? await HoldRemoteDeleteOutcomeParentsAsync(transaction, batch, appliedEntryCount - 1, cancellationToken).ConfigureAwait(false)
            : null;
        RemoteCreationIntent? creationIntent = change.Kind is CloudRemoteChangeKind.FileUpsert or CloudRemoteChangeKind.DirectoryUpsert
            ? await ReadRemoteCreationIntentCoreAsync(transaction, change, cancellationToken).ConfigureAwait(false) : null;
        RequireRemoteCreationBatchOwner(creationIntent, batch, appliedEntryCount - 1);
        using RemoteCreationOutcomeLease? creation = outcome.Conflict is null && creationIntent is not null
            ? await HoldRemoteCreationOutcomeAsync(transaction, change, creationIntent, cancellationToken).ConfigureAwait(false) : null;
        using RemoteMoveOutcomeLease? move = completedMove
            ? await HoldRemoteMoveOutcomeAsync(transaction, change, change.ItemKind == CloudItemKind.File
                ? RemoteMoveIntent.Name(batch.BatchId, appliedEntryCount - 1) : RemoteMoveIntent.DirectoryName(batch.BatchId, appliedEntryCount - 1),
                resolvingConflict: false, cancellationToken).ConfigureAwait(false) : null;
        if (deleteParents is not null)
        {
            await ValidateRemoteDeleteOutcomeAsync(transaction, batch, appliedEntryCount - 1, deleteParents.Parents, cancellationToken)
                .ConfigureAwait(false);
        }
        if (outcome.Conflict is not null)
        {
            Guid id = conflictId ?? Guid.NewGuid();
            await transaction.Conflicts.UpsertAsync(
                new CloudConflictState(
                    id,
                    outcome.Conflict.LocalState?.ItemId,
                    ToDurableConflictKind(outcome.Conflict.Reason),
                    EncodeConflict(outcome.Conflict),
                    outcome.Conflict.DetectedAt),
                cancellationToken).ConfigureAwait(false);
            if (outcome.DirectoryMoveIntent is { } directoryMoveIntent)
            {
                await transaction.Checkpoints.UpsertAsync(new(RemoteMoveIntent.DirectoryConflictName(id),
                    directoryMoveIntent.Encode(), outcome.Conflict.DetectedAt), cancellationToken).ConfigureAwait(false);
            }
            if (outcome.FileMoveIntent is { } fileMoveIntent)
            {
                await transaction.Checkpoints.UpsertAsync(new(RemoteMoveIntent.FileConflictName(id),
                    fileMoveIntent.Encode(), outcome.Conflict.DetectedAt), cancellationToken).ConfigureAwait(false);
            }
            if (change.ItemId.HasValue && change.Kind is CloudRemoteChangeKind.FileUpsert or CloudRemoteChangeKind.DirectoryUpsert)
            {
                // A processed conflict is not a successful birth. Keep this bounded lookup
                // receipt even after explicit resolution so legacy-corruption detection cannot
                // misclassify a legitimately acknowledged conflict during historical replay.
                await transaction.Checkpoints.UpsertAsync(new(RemoteCreationIntent.IdentityConflictName(batch.BatchId, appliedEntryCount - 1),
                    batch.Fingerprint.Span, outcome.Conflict.DetectedAt), cancellationToken).ConfigureAwait(false);
            }
        }

        CloudRemoteBatchState next = new(
            batch.BatchId,
            cursor.Span,
            appliedEntryCount,
            batch.Changes.Count,
            status,
            previous.Payload.Span,
            DateTimeOffset.UtcNow,
            batch.Fingerprint,
            change.ChangeId);
        if (creation?.IsResolved == true)
        {
            await transaction.Checkpoints.UpsertAsync(new(RemoteCreationIntent.IdentityConflictName(batch.BatchId, appliedEntryCount - 1),
                batch.Fingerprint.Span, DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        }
        await transaction.RemoteBatches.UpsertAsync(next, cancellationToken).ConfigureAwait(false);
        await CompleteRemoteMetadataIntentAsync(transaction, outcome, cancellationToken).ConfigureAwait(false);
        if (metadataProjectionName is not null)
        {
            await transaction.Checkpoints.RemoveAsync(metadataProjectionName, cancellationToken).ConfigureAwait(false);
        }
        if (creationIntent is not null)
        {
            await transaction.Checkpoints.RemoveAsync(RemoteCreationIntent.Name(change), cancellationToken).ConfigureAwait(false);
        }
        await transaction.Checkpoints.RemoveAsync(RemoteMoveIntent.Name(batch.BatchId, appliedEntryCount - 1), cancellationToken)
            .ConfigureAwait(false);
        if (change is { Kind: CloudRemoteChangeKind.Move, ItemKind: CloudItemKind.Directory })
        {
            await transaction.Checkpoints.RemoveAsync(RemoteMoveIntent.DirectoryName(batch.BatchId, appliedEntryCount - 1),
                cancellationToken).ConfigureAwait(false);
        }
        await transaction.Checkpoints.RemoveAsync(RemoteDeleteIntent.Name(batch.BatchId, appliedEntryCount - 1), cancellationToken)
            .ConfigureAwait(false);
        creation?.Validate();
        move?.Validate();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return next;
    }

    private async ValueTask<CloudRemoteBatchState> PersistRemoteBatchFailureAsync(
        CloudRemoteChangeBatch batch,
        CloudRemoteBatchState previous,
        Exception exception,
        CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await (_stateStore ?? throw new InvalidOperationException(
                "The cloud file system has no open state store.")).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        CloudRemoteBatchState next = new(
            batch.BatchId,
            previous.Cursor.Span,
            previous.AppliedEntryCount,
            batch.Changes.Count,
            CloudRemoteBatchStatus.Failed,
            Encoding.UTF8.GetBytes($"failure|{exception.GetType().FullName}"),
            DateTimeOffset.UtcNow,
            batch.Fingerprint,
            previous.LastAppliedChangeId);
        await transaction.RemoteBatches.UpsertAsync(next, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return next;
    }

    private static CloudRemoteApplyResult CreateRemoteApplyResult(
        CloudRemoteBatchState progress,
        IReadOnlyList<CloudRemoteApplyEntryResult> entries,
        bool requiresRetry,
        IReadOnlyList<Guid> conflictIds) =>
        new(
            entries,
            progress.Status,
            progress.Cursor.Span,
            requiresRetry,
            progress.AppliedEntryCount,
            conflictIds);

    private async ValueTask<(CloudRemoteConflict Conflict, CloudConflictState DurableState)>
        ReadRemoteConflictAsync(Guid conflictId, CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await (_stateStore ?? throw new InvalidOperationException(
                "The cloud file system has no open state store.")).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        CloudConflictState? durableState = await transaction.Conflicts
            .GetAsync(conflictId, cancellationToken)
            .ConfigureAwait(false);
        if (durableState is null)
        {
            throw new KeyNotFoundException($"Remote conflict '{conflictId}' was not found.");
        }

        CloudRemoteConflict conflict = await DecodeRemoteConflictAsync(
            durableState, transaction, cancellationToken).ConfigureAwait(false);
        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        return (conflict, durableState);
    }

    private static async ValueTask<CloudRemoteConflict> DecodeRemoteConflictAsync(
        CloudConflictState durableState,
        ICloudStateTransaction transaction,
        CancellationToken cancellationToken)
    {
        CloudRemoteChange change;
        CloudRemoteConflictReason reason;
        try
        {
            RemoteConflictEnvelope envelope = JsonSerializer.Deserialize(
                    durableState.Payload.Span,
                    RemoteChangesJsonContext.Default.RemoteConflictEnvelope)
                ?? throw new InvalidDataException("The durable remote conflict envelope is empty.");
            if (envelope.Version != RemoteConflictEnvelopeVersion)
            {
                throw new InvalidDataException(
                    $"The durable remote conflict envelope version '{envelope.Version}' is unsupported.");
            }

            if (envelope.CursorAfter is null)
            {
                throw new InvalidDataException("The durable remote conflict cursor is missing.");
            }

            reason = (CloudRemoteConflictReason)envelope.Reason;
            if (!Enum.IsDefined(reason))
            {
                throw new InvalidDataException("The durable remote conflict reason is invalid.");
            }

            change = new CloudRemoteChange(
                envelope.ChangeId ?? throw new InvalidDataException("The conflict change id is missing."),
                (CloudRemoteChangeKind)envelope.Kind,
                envelope.RemoteId ?? throw new InvalidDataException("The conflict remote id is missing."),
                envelope.RemoteRevision ?? throw new InvalidDataException(
                    "The conflict remote revision is missing."),
                (CloudItemKind)envelope.ItemKind,
                envelope.RelativePath ?? throw new InvalidDataException(
                    "The conflict relative path is missing."),
                envelope.ItemId,
                envelope.PreviousRemoteRevision,
                envelope.PreviousRelativePath,
                envelope.Length,
                DecodeMetadata(envelope.Metadata),
                envelope.CursorAfter);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The durable remote conflict envelope is invalid JSON.", exception);
        }
        catch (NotSupportedException exception)
        {
            throw new InvalidDataException("The durable remote conflict envelope is unsupported.", exception);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("The durable remote conflict envelope is invalid.", exception);
        }

        CloudItemState? localState = durableState.ItemId is Guid itemId
            ? await transaction.Items.GetByItemIdAsync(itemId, cancellationToken).ConfigureAwait(false)
            : null;
        CloudRemoteConflict conflict = new(change, localState, reason, durableState.CreatedAt);
        return conflict;
    }

    private static CloudPlaceholderMetadata? DecodeMetadata(RemoteMetadataEnvelope? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        CloudItemKind kind = (CloudItemKind)metadata.Kind;
        CloudPlaceholderMetadata.Builder builder = kind is CloudItemKind.Directory
            ? CloudPlaceholderMetadata.CreateDirectoryBuilder()
            : CloudPlaceholderMetadata.CreateFileBuilder();
        builder.WithAttributes((FileAttributes)metadata.Attributes);
        if (metadata.CreationTimeUtcTicks is long creationTime)
        {
            builder.WithCreationTime(ToUtcDateTimeOffset(creationTime));
        }

        if (metadata.LastAccessTimeUtcTicks is long lastAccessTime)
        {
            builder.WithLastAccessTime(ToUtcDateTimeOffset(lastAccessTime));
        }

        if (metadata.LastWriteTimeUtcTicks is long lastWriteTime)
        {
            builder.WithLastWriteTime(ToUtcDateTimeOffset(lastWriteTime));
        }

        if (metadata.ChangeTimeUtcTicks is long changeTime)
        {
            builder.WithChangeTime(ToUtcDateTimeOffset(changeTime));
        }

        return builder.Build();
    }

    private static DateTimeOffset ToUtcDateTimeOffset(long ticks) =>
        new(new DateTime(ticks, DateTimeKind.Utc));

    private static byte[] EncodeConflict(CloudRemoteConflict conflict)
    {
        CloudRemoteChange change = conflict.Change;
        CloudPlaceholderMetadata? metadata = change.Metadata;
        RemoteMetadataEnvelope? metadataEnvelope = metadata is null
            ? null
            : new(
                (int)metadata.Kind,
                (int)metadata.Attributes,
                metadata.CreationTime?.UtcTicks,
                metadata.LastAccessTime?.UtcTicks,
                metadata.LastWriteTime?.UtcTicks,
                metadata.ChangeTime?.UtcTicks);
        RemoteConflictEnvelope envelope = new(
            RemoteConflictEnvelopeVersion,
            change.ChangeId,
            (int)change.Kind,
            change.RemoteId,
            change.RemoteRevision,
            change.PreviousRemoteRevision,
            change.ItemId,
            (int)change.ItemKind,
            change.RelativePath,
            change.PreviousRelativePath,
            change.Length,
            metadataEnvelope,
            change.CursorAfter.ToArray(),
            (int)conflict.Reason);
        return JsonSerializer.SerializeToUtf8Bytes(
            envelope,
            RemoteChangesJsonContext.Default.RemoteConflictEnvelope);
    }

    private static CloudStateConflictKind ToDurableConflictKind(CloudRemoteConflictReason reason) =>
        reason switch
        {
            CloudRemoteConflictReason.Content => CloudStateConflictKind.Content,
            CloudRemoteConflictReason.Move or CloudRemoteConflictReason.DirectoryMoveRecoveryUnavailable or
                CloudRemoteConflictReason.RemoteDirectoryMoveReconciliationRequired or
                CloudRemoteConflictReason.RemoteFileMoveReconciliationRequired => CloudStateConflictKind.Move,
            CloudRemoteConflictReason.Delete or CloudRemoteConflictReason.LocalDeleteReconciliationRequired => CloudStateConflictKind.Delete,
            _ => CloudStateConflictKind.Metadata,
        };

    private sealed record RemoteConflictEnvelope(
        int Version,
        string? ChangeId,
        int Kind,
        string? RemoteId,
        string? RemoteRevision,
        string? PreviousRemoteRevision,
        Guid? ItemId,
        int ItemKind,
        string? RelativePath,
        string? PreviousRelativePath,
        long? Length,
        RemoteMetadataEnvelope? Metadata,
        byte[]? CursorAfter,
        int Reason);

    private sealed record RemoteMetadataEnvelope(
        int Kind,
        int Attributes,
        long? CreationTimeUtcTicks,
        long? LastAccessTimeUtcTicks,
        long? LastWriteTimeUtcTicks,
        long? ChangeTimeUtcTicks);

    [JsonSerializable(typeof(RemoteConflictEnvelope))]
    [JsonSerializable(typeof(RemoteMetadataEnvelope))]
    private partial class RemoteChangesJsonContext : JsonSerializerContext
    {
    }

    private sealed record RemoteEntryContext(
        CloudItemState? LocalState,
        CloudItemState? ByRemoteId,
        CloudItemState? ByItemId,
        CloudItemState? ByPath,
        CloudItemState? ByPreviousPath,
        IReadOnlyList<CloudOperationJournalEntry> LocalOperations);

    private sealed record RemoteCreationResolution(CloudRemoteChange Original, CloudRemoteConflictDecision Decision, Guid? ConflictId = null);

    private sealed record RemoteEntryOutcome(
        CloudRemoteApplyEntryStatus Status,
        CloudRemoteConflict? Conflict)
    {
        internal bool DeferConflictResolution { get; init; }
        internal RemoteDirectoryMoveIntent? DirectoryMoveIntent { get; init; }
        internal RemoteMoveIntent? FileMoveIntent { get; init; }
        internal RemoteMetadataIntent? MetadataIntent { get; init; }
        internal RemoteMetadataProjection? RecoveredMetadataProjection { get; init; }
        internal static RemoteEntryOutcome AppliedResult { get; } = new(
            CloudRemoteApplyEntryStatus.Applied,
            null);

        internal static RemoteEntryOutcome ConflictResult(CloudRemoteConflict conflict) => new(
            CloudRemoteApplyEntryStatus.Conflict,
            conflict);

        internal static RemoteEntryOutcome AlreadyAppliedResult { get; } = new(
            CloudRemoteApplyEntryStatus.AlreadyApplied,
            null);
    }
}
