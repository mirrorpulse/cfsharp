using System.ComponentModel;

using CfSharp.Native;

using Microsoft.Win32.SafeHandles;

namespace CfSharp;

public sealed partial class CloudFileSystem
{
    private const int AccessDeniedHResult = unchecked((int)0x80070005);
    private const int CloudFileAccessDeniedHResult = unchecked((int)0x8007018B);

    /// <summary>Confirms that a legacy remote creation did not create its native object and makes its original preparation replayable.</summary>
    /// <param name="change">The unchanged original file or directory upsert, including its original identity and cursor.</param>
    /// <param name="cancellationToken">Cancels admission or the transaction before it commits.</param>
    /// <returns><see langword="true"/> when the matching preparation is available for ordinary replay, including
    /// on a repeated confirmation. <see langword="false"/> when no preparation remains for this change.</returns>
    /// <exception cref="ArgumentNullException">The change is null.</exception>
    /// <exception cref="ArgumentException">The change is not an upsert or differs from the original request.</exception>
    /// <exception cref="InvalidDataException">The retained creation evidence is invalid or incompatible with this owner.</exception>
    /// <exception cref="InvalidOperationException">The owner is not started or a native attempt or receipt is already recorded.</exception>
    /// <exception cref="ObjectDisposedException">The owner is stopping or disposed.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was observed before commit.</exception>
    /// <remarks>
    /// Call only after independently verifying that the original native creation did not occur.
    /// An empty target cannot establish this because a created object may have been moved. For a
    /// conflict resolution, verify the outcome at the effective target and pass the original
    /// conflict change. This Windows-only operation requires a started owner with a state store.
    /// It serializes with remote application and resolution, changes only the matching preparation,
    /// and performs no native work or provider callbacks. Replay the unchanged batch or conflict
    /// resolution to perform the usual ancestry, collision and local protection checks. The
    /// batch cursor and full-rescan fence advance through ordinary replay and acknowledgment.
    /// </remarks>
    public async ValueTask<bool> ConfirmLegacyRemoteCreationNotAppliedAsync(CloudRemoteChange change,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Kind is not (CloudRemoteChangeKind.FileUpsert or CloudRemoteChangeKind.DirectoryUpsert))
        {
            throw new ArgumentException("Only an original remote upsert can confirm a legacy creation.", nameof(change));
        }

        EnsureStarted();
        await _remoteApplyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using CloudFileSystemOperationLease operation = await AcquireStateOperationAsync(cancellationToken).ConfigureAwait(false);
            using IDisposable publication = await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false);
            await using ICloudStateTransaction transaction = await operation.StateStore.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            RemoteCreationIntent? intent = await ReadRemoteCreationIntentCoreAsync(transaction, change, cancellationToken).ConfigureAwait(false);
            if (intent is null) { return false; }
            if (intent.CreatedObject is not null || intent.NativeCreateStarted == true)
            {
                throw new InvalidOperationException("The creation already has a recorded native attempt or receipt.");
            }

            if (intent.NativeCreateStarted is null)
            {
                RemoteCreationIntent prepared = intent with { NativeCreateStarted = false };
                await transaction.Checkpoints.UpsertAsync(new(RemoteCreationIntent.Name(change), prepared.Encode(), DateTimeOffset.UtcNow),
                    cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            _remoteApplyGate.Release();
        }
    }

    private async ValueTask<(RemoteCreationIntent? Pending, bool Reconciled, bool IdentityProtected)> ReadRemoteCreationReplayAsync(
        CloudRemoteChange change, RemoteChangeRequest? request, CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await _stateStore!
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        RemoteCreationIntent? pending = await ReadRemoteCreationIntentCoreAsync(transaction, change, cancellationToken).ConfigureAwait(false);
        if (pending is null)
        {
            bool reconciled = await transaction.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledName(change), cancellationToken)
                .ConfigureAwait(false) is not null;
            return (null, reconciled, false);
        }
        RequireRemoteCreationBatchOwner(pending, request?.Batch, request?.EntryIndex ?? -1);
        bool identityProtected = pending is { NativeCreateStarted: false, CreatedObject: null } &&
            pending.ResolutionConflictId.GetValueOrDefault() == Guid.Empty &&
            await RequiresRemoteCreationReconciliationAsync(transaction, pending.Identity.ItemId, pending.Identity.RemoteId, cancellationToken)
                .ConfigureAwait(false);
        return (pending, false, identityProtected);
    }

    private async ValueTask<RemoteCreationIntent?> ReadRemoteCreationIntentCoreAsync(
        ICloudStateTransaction transaction, CloudRemoteChange change, CancellationToken cancellationToken, bool ignoreMismatchedChange = false)
    {
        CloudStateCheckpoint? checkpoint = await transaction.Checkpoints
            .GetAsync(RemoteCreationIntent.Name(change), cancellationToken).ConfigureAwait(false);
        if (checkpoint is null) { return null; }
        RemoteCreationIntent intent = RemoteCreationIntent.Decode(checkpoint.Value);
        if (!intent.Fingerprint.AsSpan().SequenceEqual(RemoteCreationIntent.GetFingerprint(change)))
        {
            if (ignoreMismatchedChange) { return null; }
            throw new ArgumentException("The remote change differs from its pending creation intent.", nameof(change));
        }
        bool copy = intent.Resolution == CloudRemoteConflictDecision.KeepBoth;
        if ((!copy && ((change.ItemId.HasValue && change.ItemId != intent.Identity.ItemId) ||
                intent.RelativePath != change.RelativePath || intent.Identity.RemoteId != change.RemoteId)) ||
            (copy && (intent.Identity.RemoteId == change.RemoteId || intent.Identity.ItemId == change.ItemId)) ||
            intent.Kind != change.ItemKind || intent.Identity.RemoteRevision != change.RemoteRevision ||
            intent.LocalOperationsFingerprint is not { Length: 32 } || (intent.CreatedObject is not null && !intent.Attributes.HasValue) ||
            intent.Parents is null || !string.Equals(intent.RootPath, SyncRootPath, StringComparison.OrdinalIgnoreCase) ||
            intent.StoreScope != await CloudDirectoryMoveEvidence.GetScopeAsync(transaction, false, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("The retained creation identity or provenance is incompatible; retain its evidence and explicitly reconcile the original change.");
        }
        return intent;
    }

    private static void RequireRemoteCreationBatchOwner(RemoteCreationIntent? intent, CloudRemoteChangeBatch? batch, int entryIndex)
    {
        if (intent?.BatchOwner is { } owner && (batch is null || !owner.Matches(batch, entryIndex)))
        {
            throw new IOException("The pending creation belongs to its original batch and entry ordinal.");
        }
    }

    private async ValueTask<RemoteEntryOutcome> CreateRemotePlaceholderCoordinatedAsync(
        CloudRemoteChange change, Guid itemId, CloudRemoteApplyOptions options,
        RemoteCreationIntent? pending, CloudRemoteChange original,
        CloudRemoteConflictDecision? resolution, Guid? resolutionConflictId, RemoteChangeRequest? request, CancellationToken cancellationToken)
    {
        string fullPath = ToFullPath(change.RelativePath);
        using CloudFileSystemOperationLease operation = await AcquireOperationAsync(
            [CloudItemOperationScope.Exact(fullPath)], cancellationToken).ConfigureAwait(false);
        bool canSettleParentCollision = pending is { CreatedObject: null, NativeCreateStarted: false };
        using RemoteNamespaceParentLease? parents = canSettleParentCollision
            ? HoldRemoteNamespaceParentsCore(fullPath, fullPath, allowMissingDirectory: true)
            : HoldRemoteNamespaceParents(fullPath, fullPath);
        if (pending is null && (File.Exists(fullPath) || Directory.Exists(fullPath)))
        {
            // A known pre-existing occupant is a conflict, not an uncertain result of this
            // new birth. Once preparation exists, only its native receipt can establish ownership.
            return RemoteEntryOutcome.ConflictResult(CreateConflict(change, null, CloudRemoteConflictReason.PathCollision));
        }
        bool preparationMayBeDurable = pending is not null;
        try
        {
            if (parents is null || (canSettleParentCollision && !MatchesRemoteCreationParents(pending!, parents.Parents)))
            {
                if (parents is not null)
                {
                    using SafeFileHandle? occupant = TryOpenRemoteNamespaceObject(fullPath);
                    if (occupant is not null)
                    {
                        await using ICloudStateTransaction verification = await operation.StateStore.BeginTransactionAsync(cancellationToken)
                            .ConfigureAwait(false);
                        await VerifyUnrelatedRemoteCreationOccupantAsync(verification, pending!, fullPath, occupant).ConfigureAwait(false);
                    }
                }
                // No native attempt took place under the retained parent. Close this request
                // before allowing a later decision to prepare a creation under new ancestry.
                return RemoteEntryOutcome.ConflictResult(CreateConflict(original, localState: null, CloudRemoteConflictReason.PathCollision)) with
                {
                    DeferConflictResolution = true,
                };
            }
            RemoteCreationIntent intent;
            string name = RemoteCreationIntent.Name(original);
            if (pending is null)
            {
                await using ICloudStateTransaction preparation = await _stateStore!
                    .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await RequireAvailableRemoteCreationIdentityAsync(preparation, itemId, change.RemoteId,
                    currentPreparationName: null, cancellationToken).ConfigureAwait(false);
                if (await RequiresRemoteCreationReconciliationAsync(preparation, itemId, change.RemoteId, cancellationToken).ConfigureAwait(false))
                {
                    return RemoteEntryOutcome.ConflictResult(CreateConflict(change, null, CloudRemoteConflictReason.RemoteCreationReconciliationRequired)) with
                    {
                        DeferConflictResolution = true,
                    };
                }
                if (options.PreserveUnsynchronizedLocalContent &&
                    await GetProtectedRemoteCreationConflictAsync(preparation, change, itemId, cancellationToken).ConfigureAwait(false) is { } protectionConflict)
                {
                    return RemoteEntryOutcome.ConflictResult(protectionConflict);
                }
                intent = new(change.RelativePath, change.ItemKind,
                    new CloudPlaceholderIdentity(itemId, change.RemoteId, change.RemoteRevision),
                    RemoteCreationIntent.GetFingerprint(original), Committed: false,
                    await CloudDirectoryMoveEvidence.GetScopeAsync(preparation, true, cancellationToken).ConfigureAwait(false),
                    SyncRootPath, parents.Parents, PreserveContent: options.PreserveUnsynchronizedLocalContent, Resolution: resolution,
                    LocalOperationsFingerprint: RemoteNamespaceEvidence.FingerprintOperations(
                        await ReadValidatedRemoteLocalOperationsAsync(preparation, itemId, int.MaxValue, cancellationToken).ConfigureAwait(false)),
                    NativeCreateStarted: false,
                    ResolutionConflictId: resolution is null ? null : resolutionConflictId ?? Guid.Empty,
                    BatchOwner: request is null ? null : new(request.EntryIndex, request.Batch.Fingerprint.ToArray()));
                await preparation.Checkpoints.UpsertAsync(new(name, intent.Encode(), DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
                preparationMayBeDurable = true;
                await preparation.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                intent = pending;
            }
            RequireRemoteCreationParents(intent, parents.Parents);
            (SafeFileHandle? accepted, CloudRemoteConflict? conflict) = await AcceptRemoteCreationAsync(change, intent, name, fullPath,
                cancellationToken).ConfigureAwait(false);
            if (conflict is not null)
            {
                // Publish the conflict with preparation cleanup before an explicit resolution
                // can start a new creation.
                return RemoteEntryOutcome.ConflictResult(conflict) with
                {
                    DeferConflictResolution = true,
                };
            }
            using SafeFileHandle nativeObject = accepted ?? throw new InvalidOperationException("Remote creation acceptance has no native object.");
            // Acceptance is committed separately from projection. A failed projection cannot erase
            // the file-ID proof, and a path-equal replacement can never inherit that proof on retry.
            await using ICloudStateTransaction transaction = await _stateStore!
                .BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
            intent = (await ReadRemoteCreationIntentCoreAsync(transaction, original, CancellationToken.None).ConfigureAwait(false))!;
            RequireRemoteCreationBatchOwner(intent, request?.Batch, request?.EntryIndex ?? -1);
            if (await HasRemoteCreationCollisionAsync(transaction, change, intent, CancellationToken.None).ConfigureAwait(false))
            {
                throw new IOException("The original creation projection is blocked by incompatible live ownership; retain its preparation.");
            }
            ValidateRemoteCreationObject(change, intent, nativeObject);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await transaction.Items.UpsertAsync(new(intent.Identity.ItemId, change.RemoteId,
                change.RelativePath, change.ItemKind, change.RemoteRevision, localFileId: null,
                isTombstone: false, now), CancellationToken.None).ConfigureAwait(false);
            if (change.ItemKind == CloudItemKind.File)
            {
                await CloudFileProvenance.RetainAsync(transaction, intent.Identity, intent.CreatedObject!.Binding,
                    now, CancellationToken.None).ConfigureAwait(false);
            }
            await CloudDirectoryProvenance.RetainProjectionAsync(transaction, SyncRootPath,
                change.RelativePath, change.ItemKind, CancellationToken.None).ConfigureAwait(false);
            if (options.SuppressLocalEcho && !intent.Committed)
            {
                await transaction.EchoSuppressions.UpsertAsync(new(Guid.NewGuid(), intent.Identity.ItemId,
                    CloudStateOperationKind.Create, change.RelativePath, RemoteCreationIntent.EchoPayload(intent.Identity),
                    now + options.EchoSuppressionLifetime, remainingObservations: options.EchoSuppressionObservationCount), CancellationToken.None).ConfigureAwait(false);
            }
            await transaction.Checkpoints.UpsertAsync(new(name, (intent with { Committed = true }).Encode(), now), CancellationToken.None).ConfigureAwait(false);
            ValidateRemoteCreationObject(change, intent, nativeObject);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return RemoteEntryOutcome.AppliedResult;
        }
        catch (Exception) when (preparationMayBeDurable)
        {
            // Preparation can survive a failed commit or a later error without any native notification.
            Volatile.Read(ref _localChangeFeed)?.SignalAvailable();
            throw;
        }
    }

    private async ValueTask<(SafeFileHandle? NativeObject, CloudRemoteConflict? Conflict)> AcceptRemoteCreationAsync(CloudRemoteChange change,
        RemoteCreationIntent intent, string name, string fullPath, CancellationToken cancellationToken)
    {
        // Order the final protection check and native creation against feed publications,
        // including when the store allows transactions to overlap.
        using IDisposable? publication = intent.PreserveContent && intent.CreatedObject is null
            ? await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false) : null;
        long? createUsn = null;
        if (intent.CreatedObject is null)
        {
            // Local collision handling can retire the preparation. Establish that no
            // native call was attempted before any path observation can settle it.
            if (intent.NativeCreateStarted is null)
            {
                throw new IOException("The older preparation cannot establish the original native creation outcome. " +
                    $"If the original creation did not occur, call {nameof(ConfirmLegacyRemoteCreationNotAppliedAsync)} before replay. " +
                    $"Call {nameof(ReconcileRemoteCreationAsync)} to close an uncertain batch entry without creating another object.");
            }
            if (intent.NativeCreateStarted == true)
            {
                string recovery = intent.ResolutionConflictId is Guid conflictId && conflictId != Guid.Empty
                    ? $"Call {nameof(DismissRemoteConflictAsync)} for conflict '{conflictId}' to close the interrupted resolution."
                    : $"Call {nameof(ReconcileRemoteCreationAsync)} to close the original batch entry.";
                throw new IOException("The original native creation may have completed without a receipt. " + recovery);
            }
            (long? usn, CloudRemoteConflict? conflict) = await CreateNativeRemotePlaceholderAsync(change, intent, name, fullPath,
                cancellationToken).ConfigureAwait(false);
            if (conflict is not null) { return (null, conflict); }
            createUsn = usn;
            intent = intent with { NativeCreateStarted = true };
        }
        else if (!CloudItemInspector.Inspect(fullPath, change.ItemKind).Exists)
        {
            throw new IOException("The originally created native object is absent; replay cannot create another generation.");
        }

        SafeFileHandle handle = WindowsFileMetadata.OpenNamespaceGuard(fullPath);
        try
        {
            // CF_PLACEHOLDER_CREATE_INFO returns the final create USN. Compare it after
            // acquiring the namespace guard, before accepting object evidence, so a new
            // same-identity occupant installed between create and open is not adopted.
            if (createUsn.HasValue && (createUsn <= 0 ||
                WindowsFileUsn.Read(fullPath, change.ItemKind == CloudItemKind.Directory) != createUsn))
            {
                throw new IOException("The native object changed before original creation acceptance; retain its preparation.");
            }
            CancellationToken acceptanceToken = createUsn.HasValue ? CancellationToken.None : cancellationToken;
            await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(acceptanceToken).ConfigureAwait(false);
            if (await HasRemoteCreationCollisionAsync(transaction, change, intent, acceptanceToken).ConfigureAwait(false))
            {
                throw new IOException("The original creation is blocked by incompatible live ownership or pending local work; retain its preparation.");
            }
            if (intent.CreatedObject is null)
            {
                intent = intent with
                {
                    CreatedObject = ObserveRemoteNamespaceObject(handle,
                    change.ItemKind == CloudItemKind.Directory, intent.PreserveContent, intent.PreserveContent),
                    Attributes = WindowsFileMetadata.ReadBasic(handle.DangerousGetHandle()).Attributes,
                };
                ValidateRemoteCreationObject(change, intent, handle);
                await transaction.Checkpoints.UpsertAsync(new(name, intent.Encode(), DateTimeOffset.UtcNow),
                    CancellationToken.None).ConfigureAwait(false);
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                ValidateRemoteCreationObject(change, intent, handle);
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            return (handle, null);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private async ValueTask<(long? Usn, CloudRemoteConflict? Conflict)> CreateNativeRemotePlaceholderAsync(
        CloudRemoteChange change, RemoteCreationIntent intent, string name, string fullPath, CancellationToken cancellationToken)
    {
        string parent = Path.GetDirectoryName(fullPath)!;
        string leaf = Path.GetFileName(fullPath);
        CloudPlaceholderSpec spec = change.ItemKind is CloudItemKind.Directory
            ? CloudDirectoryPlaceholderSpec.CreateBuilder(leaf, intent.Identity).WithMetadata(change.Metadata!).WithInSyncState(true).Build()
            : CloudFilePlaceholderSpec.CreateBuilder(leaf, intent.Identity, change.Length!.Value).WithMetadata(change.Metadata!).WithInSyncState(true).Build();
        try
        {
            CloudRemoteConflict? conflict = await AuthorizeFirstNativeCreationAsync(change, intent, name, fullPath, cancellationToken)
                .ConfigureAwait(false);
            if (conflict is not null) { return (null, conflict); }
            using SafeFileHandle? occupant = TryOpenRemoteNamespaceObject(fullPath);
            if (occupant is not null)
            {
                throw new IOException("The target became occupied before native creation.");
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception)
        {
            // This process can prove it has not called Windows. Recover an attempt marker
            // that might have committed before the store reported failure.
            await RestoreRemoteCreationPreparationAsync(intent, name, exception).ConfigureAwait(false);
            throw;
        }

        CloudPlaceholderNativeBatchResult result = CloudPlaceholderPlatform.CreatePlaceholders(parent, [spec], true);
        CloudPlaceholderNativeEntryResult entry = result.Entries[0];
        int error = result.HResult < 0 ? result.HResult : result.EntriesProcessed == 1
            ? entry.HResult : unchecked((int)0x80004005);
        if (error < 0)
        {
            CloudFilesException exception = CloudFilesException.FromHResult("CloudFileSystem.CreateRemotePlaceholder", fullPath, error);
            // A failed entry has a reported outcome. Access denied before processing any
            // entries is the documented base-directory permission check, with no birth.
            bool entryRejected = result.EntriesProcessed == 1 && entry.HResult < 0;
            bool parentAccessDenied = result.EntriesProcessed == 0 && entry.HResult == 0 &&
                result.HResult is AccessDeniedHResult or CloudFileAccessDeniedHResult;
            if (entry.CreateUsn == 0 && (entryRejected || parentAccessDenied))
            {
                await RestoreRemoteCreationPreparationAsync(intent, name, exception).ConfigureAwait(false);
            }
            throw exception;
        }
        return (entry.CreateUsn, null);
    }

    private async ValueTask RestoreRemoteCreationPreparationAsync(RemoteCreationIntent intent, string name, Exception exception)
    {
        try
        {
            await using ICloudStateTransaction cleanup = await _stateStore!.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
            byte[] attempt = (intent with { NativeCreateStarted = true }).Encode();
            CloudStateCheckpoint? retained = await cleanup.Checkpoints.GetAsync(name, CancellationToken.None).ConfigureAwait(false);
            if (retained is not null && retained.Value.Span.SequenceEqual(attempt))
            {
                await cleanup.Checkpoints.UpsertAsync(new(name, intent.Encode(), DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
                await cleanup.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception cleanupError)
        {
            exception.Data["RemoteCreationAttemptCleanup"] = cleanupError;
        }
    }

    private async ValueTask<CloudRemoteConflict?> AuthorizeFirstNativeCreationAsync(CloudRemoteChange change,
        RemoteCreationIntent intent, string name, string fullPath, CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await RequireAvailableRemoteCreationIdentityAsync(transaction, intent.Identity.ItemId, intent.Identity.RemoteId,
            name, cancellationToken).ConfigureAwait(false);
        if (await RequiresRemoteCreationReconciliationAsync(transaction, intent.Identity.ItemId, intent.Identity.RemoteId, cancellationToken)
            .ConfigureAwait(false))
        {
            if (intent.ResolutionConflictId.GetValueOrDefault() != Guid.Empty)
            {
                return CreateConflict(change, null, CloudRemoteConflictReason.RemoteCreationReconciliationRequired);
            }
            throw RemoteCreationIdentityReconciliationRequired(intent);
        }
        CloudRemoteConflict? conflict = intent.PreserveContent
            ? await GetProtectedRemoteCreationConflictAsync(transaction, change, intent.Identity.ItemId, cancellationToken).ConfigureAwait(false)
            : null;
        using SafeFileHandle? occupant = TryOpenRemoteNamespaceObject(fullPath);
        if (occupant is not null)
        {
            await VerifyUnrelatedRemoteCreationOccupantAsync(transaction, intent, fullPath, occupant).ConfigureAwait(false);

            if (intent.PreserveContent && await CloudLocalChangeFeed.RestoreLegacyTargetObservationsAsync(transaction,
                    RemoteCreationIntent.ObservationsPrefix, change.RelativePath, cancellationToken).ConfigureAwait(false))
            {
                CloudItemState? owner = await transaction.Items.GetByItemIdAsync(intent.Identity.ItemId, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return CreateConflict(change, owner, CloudRemoteConflictReason.Metadata);
            }

            // The attempt was never started, so an unrelated occupant is sufficient to
            // settle the collision even when the feed was offline and has no observation.
            return conflict?.Reason == CloudRemoteConflictReason.Metadata ? conflict :
                CreateConflict(change, localState: null, CloudRemoteConflictReason.PathCollision);
        }
        if (await HasRemoteCreationCollisionAsync(transaction, change, intent, cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("The original creation is blocked by incompatible live ownership or pending local work; retain its preparation.");
        }
        if (conflict is null)
        {
            // An ordinary occupant after a crash can represent a previous native creation
            // that lost its receipt. Persist the attempt boundary before calling Windows.
            await transaction.Checkpoints.UpsertAsync(new(name, (intent with { NativeCreateStarted = true }).Encode(), DateTimeOffset.UtcNow),
                cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        return conflict;
    }

    private static async ValueTask VerifyUnrelatedRemoteCreationOccupantAsync(ICloudStateTransaction transaction,
        RemoteCreationIntent intent, string fullPath, SafeFileHandle occupant)
    {
        if (!TryReadRemoteCreationOccupant(occupant, fullPath, out CloudPlaceholderIdentity? identity, out _))
        {
            throw new IOException("The native occupant could not be verified; retain the creation preparation.");
        }
        if (identity is null || !SharesRemoteCreationIdentity(identity, intent.Identity)) { return; }

        // Keep the verified overlap effective if the occupant moves before reconciliation.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await RetainRemoteCreationIdentityProtectionAsync(transaction, intent.Identity, now, CancellationToken.None).ConfigureAwait(false);
        await RetainRemoteCreationIdentityProtectionAsync(transaction, identity, now, CancellationToken.None).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        throw RemoteCreationIdentityReconciliationRequired(intent);
    }

    private static async ValueTask RequireAvailableRemoteCreationIdentityAsync(ICloudStateTransaction transaction,
        Guid itemId, string remoteId, string? currentPreparationName, CancellationToken cancellationToken)
    {
        IReadOnlyList<CloudStateCheckpoint> preparations = await transaction.Checkpoints.ListAsync(RemoteCreationIntent.Prefix,
            cancellationToken).ConfigureAwait(false);
        foreach (CloudStateCheckpoint preparation in preparations)
        {
            if (preparation.Name == currentPreparationName) { continue; }
            RemoteCreationIntent pending = RemoteCreationIntent.Decode(preparation.Value);
            // Stores from older releases can contain overlapping preparations that never started.
            // A new preparation needs exclusive ownership. An existing one can proceed if its
            // competitors are all proven unstarted, with the attempt marker committed under this check.
            if ((currentPreparationName is null || pending.NativeCreateStarted != false) &&
                (pending.Identity.ItemId == itemId || pending.Identity.RemoteId == remoteId))
            {
                throw new IOException("Another pending remote creation owns this item or remote ID. Replay or reconcile that creation before retrying.");
            }
        }
    }

    private static IOException RemoteCreationIdentityReconciliationRequired(RemoteCreationIntent intent)
    {
        string recovery = intent.ResolutionConflictId is Guid conflictId && conflictId != Guid.Empty
            ? $"Call {nameof(DismissRemoteConflictAsync)} for conflict '{conflictId}' to close the interrupted resolution."
            : $"Call {nameof(ReconcileRemoteCreationAsync)} to close the original batch entry.";
        return new IOException("The prepared creation identity is protected pending reconciliation. " + recovery);
    }

    private static bool TryReadRemoteCreationOccupant(SafeFileHandle occupant, string fullPath, out CloudPlaceholderIdentity? identity,
        out bool blockedByUnsupportedOccupant)
    {
        identity = null;
        blockedByUnsupportedOccupant = false;
        nint handle = occupant.DangerousGetHandle();
        NativeFileMetadata metadata = WindowsFileMetadata.Read(handle);
        if (metadata.DeletePending ||
            !CloudDirectoryStateProjection.SamePath(fullPath, WindowsFileMetadata.ReadFinalPath(handle)))
        {
            return false;
        }

        if (metadata.ReparseTag == 0 && metadata.PlaceholderState == CfPlaceholderState.None) { return true; }

        bool placeholder = metadata.PlaceholderState != CfPlaceholderState.Invalid &&
            metadata.PlaceholderState.HasFlag(CfPlaceholderState.Placeholder);
        if (placeholder && CloudPlaceholderIdentity.TryDecode(metadata.PlaceholderIdentity, out identity)) { return true; }

        // The no-follow handle identifies an obstruction at the leaf even when we
        // cannot authenticate its cloud identity or follow its reparse target.
        blockedByUnsupportedOccupant = placeholder || metadata.ReparseTag != 0;
        return false;
    }

    // Either official lookup key can alias the intended birth, regardless of revision.
    private static bool SharesRemoteCreationIdentity(CloudPlaceholderIdentity actual, CloudPlaceholderIdentity expected) =>
        actual.ItemId == expected.ItemId || actual.RemoteId == expected.RemoteId;

    private CloudPathHandleLease? TryHoldRemoteCreationRecoveryParents(string path, out bool blockedByReparsePoint)
    {
        blockedByReparsePoint = false;
        try
        {
            // Walk from existing ancestors without resolving link targets or probing through
            // them. A guarded reparse point is evidence that this path cannot authenticate a creation.
            return CloudPathHandleLease.OpenDirectoryChain(SyncRootPath, Path.GetDirectoryName(path)!,
                protectRename: true, allowSyncRootReparsePoint: false);
        }
        catch (CloudPathReparsePointException)
        {
            blockedByReparsePoint = true;
            return null;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode is 2 or 3 or 267)
        {
            return null;
        }
    }

    private CloudPlaceholderIdentity? FindRelatedRemoteCreationOccupant(RemoteCreationIntent intent, out bool blockedByUnsupportedOccupant)
    {
        string path = CloudItemPathResolver.ResolveLexically(SyncRootPath, intent.RelativePath, allowRoot: false).FullPath;
        using CloudPathHandleLease? parents = TryHoldRemoteCreationRecoveryParents(path, out blockedByUnsupportedOccupant);
        if (parents is null) { return null; }
        using SafeFileHandle? occupant = TryOpenRemoteNamespaceObject(path);
        return occupant is not null &&
            TryReadRemoteCreationOccupant(occupant, path, out CloudPlaceholderIdentity? identity, out blockedByUnsupportedOccupant) &&
            identity is not null && SharesRemoteCreationIdentity(identity, intent.Identity) ? identity : null;
    }

    private async ValueTask<bool> CanReplayReceiptedRemoteCreationAsync(ICloudStateTransaction transaction, CloudRemoteChange change,
        RemoteCreationIntent intent, CancellationToken cancellationToken)
    {
        change = intent.EffectiveChange(change);
        if (await HasRemoteCreationCollisionAsync(transaction, change, intent, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        string path = CloudItemPathResolver.ResolveLexically(SyncRootPath, intent.RelativePath, allowRoot: false).FullPath;
        using CloudPathHandleLease? ancestors = TryHoldRemoteCreationRecoveryParents(path, out _);
        if (ancestors is null) { return false; }
        using RemoteNamespaceParentLease? parents = HoldRemoteNamespaceParentsCore(path, path, allowMissingDirectory: true);
        if (parents is null || !MatchesRemoteCreationParents(intent, parents.Parents))
        {
            return false;
        }
        using SafeFileHandle? occupant = TryOpenRemoteNamespaceObject(path, guardNamespace: true);
        if (occupant is null) { return false; }
        // Only a verified mismatch permits closure. Native query errors leave the preparation active.
        RemoteNamespaceObject? current = TryObserveRemoteNamespaceObject(occupant, change.ItemKind == CloudItemKind.Directory,
            intent.PreserveContent, intent.PreserveContent, out _);
        return current is not null && MatchesRemoteCreationObject(change, intent, occupant, current);
    }

    private static async ValueTask<CloudRemoteConflict?> GetProtectedRemoteCreationConflictAsync(ICloudStateTransaction transaction,
        CloudRemoteChange change, Guid itemId, CancellationToken cancellationToken)
    {
        CloudItemState? owner = await transaction.Items.GetByItemIdAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (await HasPendingLocalObservationAsync(transaction, itemId, change.RelativePath, cancellationToken).ConfigureAwait(false))
        {
            return CreateConflict(change, owner, CloudRemoteConflictReason.Metadata);
        }
        // Without a tombstone, an empty path can mean the original placeholder was moved
        // while the local change feed was stopped.
        return owner is { IsTombstone: false } ? CreateConflict(change, owner, CloudRemoteConflictReason.Move) : null;
    }

    private static async ValueTask<bool> HasRemoteCreationCollisionAsync(ICloudStateTransaction transaction,
        CloudRemoteChange change, RemoteCreationIntent intent, CancellationToken cancellationToken)
    {
        CloudItemState? byPath = await transaction.Items.GetByRelativePathAsync(change.RelativePath, cancellationToken).ConfigureAwait(false);
        CloudItemState? byId = await transaction.Items.GetByItemIdAsync(intent.Identity.ItemId, cancellationToken).ConfigureAwait(false);
        CloudItemState? byRemote = await transaction.Items.GetByRemoteIdAsync(change.RemoteId, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<CloudOperationJournalEntry> operations = await ReadValidatedRemoteLocalOperationsAsync(
            transaction, intent.Identity.ItemId, int.MaxValue, cancellationToken).ConfigureAwait(false);
        return (byPath is { IsTombstone: false } && byPath.ItemId != intent.Identity.ItemId) ||
            (byRemote is not null && byRemote.ItemId != intent.Identity.ItemId) ||
            (byId is not null && (byId.RemoteId != change.RemoteId || byId.Kind != change.ItemKind ||
                !CloudDirectoryStateProjection.SamePath(byId.RelativePath, change.RelativePath))) ||
            (intent.Committed && (byId is null || byId.IsTombstone || byId.RemoteRevision != change.RemoteRevision)) ||
            (!intent.Committed && byId is not null && change.PreviousRemoteRevision is not null &&
                byId.RemoteRevision != change.PreviousRemoteRevision) ||
            (intent.PreserveContent && operations.Count != 0) || intent.LocalOperationsFingerprint is null ||
            !intent.LocalOperationsFingerprint.AsSpan().SequenceEqual(RemoteNamespaceEvidence.FingerprintOperations(operations));
    }

    private static void RequireRemoteCreationParents(RemoteCreationIntent intent, RemoteNamespaceObject[] parents)
    {
        if (!MatchesRemoteCreationParents(intent, parents))
        {
            throw new IOException("The original creation parent/root provenance changed; retain its preparation.");
        }
    }

    private static bool MatchesRemoteCreationParents(RemoteCreationIntent intent, RemoteNamespaceObject[] parents) =>
        intent.Parents is { } retained && parents.Length == retained.Count && !parents.Where((parent, index) =>
            !CloudDirectoryStateProjection.SamePath(parent.RelativePath, retained[index].RelativePath) ||
            parent.Binding != retained[index].Binding || parent.CreationTime != retained[index].CreationTime ||
            !parent.Identity.AsSpan().SequenceEqual(retained[index].Identity)).Any();

    private void ValidateRemoteCreationObject(CloudRemoteChange change, RemoteCreationIntent intent, SafeFileHandle handle)
    {
        // This handle was opened at the effective requested path and excludes namespace
        // replacement. Authenticate its object binding rather than reconstructing a durable
        // path from native spelling, which may include different casing or expanded aliases.
        RemoteNamespaceObject actual = ObserveRemoteNamespaceObject(handle, change.ItemKind == CloudItemKind.Directory,
            intent.PreserveContent, intent.PreserveContent);
        if (!MatchesRemoteCreationObject(change, intent, handle, actual))
        {
            throw new IOException("The originally created native identity, binding or metadata changed; retain its preparation.");
        }
    }

    private static bool MatchesRemoteCreationObject(CloudRemoteChange change, RemoteCreationIntent intent, SafeFileHandle handle,
        RemoteNamespaceObject actual) =>
        intent.CreatedObject is { } receipt && SameRemoteNamespaceObject(receipt, actual) &&
        intent.Attributes == WindowsFileMetadata.ReadBasic(handle.DangerousGetHandle()).Attributes &&
        actual.Identity.AsSpan().SequenceEqual(intent.Identity.Encode()) &&
        (change.ItemKind != CloudItemKind.File || actual.Length == change.Length);

    private async ValueTask<RemoteCreationOutcomeLease> HoldRemoteCreationOutcomeAsync(
        ICloudStateTransaction transaction, CloudRemoteChange change, RemoteCreationIntent intent, CancellationToken cancellationToken)
    {
        change = intent.EffectiveChange(change);
        CloudItemState? state = await transaction.Items.GetByItemIdAsync(intent.Identity.ItemId, cancellationToken).ConfigureAwait(false);
        if (!intent.Committed || state is null || state.IsTombstone || state.RemoteId != change.RemoteId ||
            state.RemoteRevision != change.RemoteRevision || state.Kind != change.ItemKind ||
            !CloudDirectoryStateProjection.SamePath(state.RelativePath, change.RelativePath) ||
            await HasRemoteCreationCollisionAsync(transaction, change, intent, cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("The original creation projection changed before outcome publication; retain its preparation.");
        }
        string path = ToFullPath(change.RelativePath);
        RemoteNamespaceParentLease parents = HoldRemoteNamespaceParents(path, path);
        SafeFileHandle? handle = null;
        try
        {
            RequireRemoteCreationParents(intent, parents.Parents);
            handle = WindowsFileMetadata.OpenNamespaceGuard(path);
            ValidateRemoteCreationObject(change, intent, handle);
            return new(this, change, intent, parents, handle);
        }
        catch
        {
            handle?.Dispose();
            parents.Dispose();
            throw;
        }
    }

    private sealed class RemoteCreationOutcomeLease(CloudFileSystem owner, CloudRemoteChange change,
        RemoteCreationIntent intent, RemoteNamespaceParentLease parents, SafeFileHandle handle) : IDisposable
    {
        internal bool IsResolved => intent.Resolution.HasValue;
        internal void Validate() => owner.ValidateRemoteCreationObject(change, intent, handle);
        public void Dispose()
        {
            handle.Dispose();
            parents.Dispose();
        }
    }
}
