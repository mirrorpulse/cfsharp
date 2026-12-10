using System.ComponentModel;

using CfSharp.Native;

using Microsoft.Win32.SafeHandles;

namespace CfSharp;

public sealed partial class CloudFileSystem
{
    private async ValueTask<RemoteMoveIntent?> ReadRemoteMoveIntentAsync(RemoteChangeRequest request,
        CancellationToken cancellationToken, string? checkpointName = null)
    {
        await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        return await ReadRemoteMoveIntentCoreAsync(transaction, request, cancellationToken, checkpointName).ConfigureAwait(false);
    }

    private async ValueTask<RemoteMoveIntent?> ReadRemoteMoveIntentCoreAsync(ICloudStateTransaction transaction,
        RemoteChangeRequest request, CancellationToken cancellationToken, string? checkpointName = null)
    {
        CloudStateCheckpoint? checkpoint = await transaction.Checkpoints.GetAsync(
            checkpointName ?? RemoteMoveIntent.Name(request.Batch.BatchId, request.EntryIndex), cancellationToken).ConfigureAwait(false);
        if (checkpoint is null)
        {
            return null;
        }

        RemoteMoveIntent intent = RemoteMoveIntent.Decode(checkpoint.Value);
        if (!intent.Matches(request.Batch, request.EntryIndex, request.Options))
        {
            throw new InvalidDataException("The remote move preparation does not match this batch or policy.");
        }
        await ValidateRemoteMoveIntentAsync(transaction, request.Batch.Changes[request.EntryIndex], intent, cancellationToken)
            .ConfigureAwait(false);
        return intent;
    }

    private async ValueTask ValidateRemoteMoveIntentAsync(ICloudStateTransaction transaction, CloudRemoteChange change,
        RemoteMoveIntent intent, CancellationToken cancellationToken)
    {
        CloudPlaceholderIdentity identity = CloudPlaceholderIdentity.Decode(intent.Object.Identity);
        if (intent.Original.RemoteId != change.RemoteId || identity.RemoteId != change.RemoteId ||
            (change.ItemId.HasValue && change.ItemId != intent.Original.ItemId) ||
            !CloudDirectoryStateProjection.SamePath(intent.Original.RelativePath, change.PreviousRelativePath!) ||
            !CloudDirectoryStateProjection.SamePath(intent.Object.RelativePath, change.PreviousRelativePath!) ||
            !CloudDirectoryStateProjection.SamePath(intent.TargetRelativePath, change.RelativePath) ||
            Path.GetFileName(intent.TargetRelativePath) != Path.GetFileName(change.RelativePath) ||
            !string.Equals(intent.RootPath, SyncRootPath, StringComparison.OrdinalIgnoreCase) ||
            intent.StoreScope != await CloudDirectoryMoveEvidence.GetScopeAsync(transaction, false, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("The remote move preparation does not match this change, store, or root.");
        }
    }

    private async ValueTask<RemoteEntryOutcome> ResolvePreparedRemoteFileMoveAsync(Guid conflictId, CloudRemoteConflict conflict,
        CloudRemoteChange change, CloudRemoteApplyOptions options, CancellationToken cancellationToken)
    {
        RemoteMoveIntent original;
        CloudItemState? sourceState;
        await using (ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            CloudStateCheckpoint? checkpoint = await transaction.Checkpoints.GetAsync(RemoteMoveIntent.FileConflictName(conflictId),
                cancellationToken).ConfigureAwait(false);
            if (checkpoint is null)
            {
                return RemoteEntryOutcome.ConflictResult(conflict);
            }
            original = RemoteMoveIntent.Decode(checkpoint.Value);
            if (!original.PreserveContent || original.ProjectedAtTicks.HasValue)
            {
                throw new InvalidDataException("The file move conflict does not identify original, unprojected source evidence.");
            }
            await ValidateRemoteMoveIntentAsync(transaction, change, original, cancellationToken).ConfigureAwait(false);
            sourceState = await transaction.Items.GetByItemIdAsync(original.Original.ItemId, cancellationToken).ConfigureAwait(false);
        }

        string name = RemoteMoveIntent.FileResolutionName(conflictId);
        RemoteChangeRequest request = new(new CloudRemoteChangeBatch(name, ReadOnlyMemory<byte>.Empty, [change],
            ReadOnlyMemory<byte>.Empty), 0, options);
        RemoteMoveIntent? resolution = await ReadRemoteMoveIntentAsync(request, cancellationToken, name).ConfigureAwait(false);
        if (resolution is null)
        {
            if (sourceState is null || !SameRemoteItemOwner(sourceState, original.Original))
            {
                throw RemoteMoveUnresolved(original, "conflict owner validation");
            }
            resolution = await PrepareRemoteFileMoveAsync(change, sourceState, options, request,
                cancellationToken, name, original).ConfigureAwait(false);
            if (resolution is null)
            {
                return RemoteEntryOutcome.ConflictResult(conflict);
            }
        }
        if (!SameRemoteNamespaceBinding(original.Object, resolution.Object) ||
            original.Object.RelativePath != resolution.Object.RelativePath || !SameRemoteItemOwner(resolution.Original, original.Original))
        {
            throw new InvalidDataException("The authorized move does not match the original file conflict.");
        }
        return await CompleteRemoteFileMoveAsync(change, resolution, cancellationToken, name).ConfigureAwait(false);
    }

    private async ValueTask<RemoteMoveIntent?> CaptureRemoteFileMoveConflictAsync(CloudRemoteChange change, CloudItemState original,
        RemoteChangeRequest request, IReadOnlyList<CloudOperationJournalEntry> localOperations, CancellationToken cancellationToken)
    {
        if (original.IsTombstone || original.Kind != CloudItemKind.File || original.RemoteId != change.RemoteId ||
            (change.ItemId.HasValue && change.ItemId != original.ItemId))
        {
            return null;
        }

        RemoteNamespaceObject? observed;
        RemoteNamespaceObject[] parents;
        string targetRelativePath;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string source = ToFullPath(change.PreviousRelativePath!);
            string target = ToFullPath(change.RelativePath);
            using CloudPathHandleLease chains = CloudPathHandleLease.OpenParentChains(SyncRootPath, [source, target]);
            using RemoteNamespaceParentLease parentLease = HoldRemoteNamespaceParents(source, target);
            using SafeFileHandle guard = WindowsFileMetadata.Open(source, preventDelete: true);
            observed = TryObserveRemoteNamespaceObject(guard, directory: false, requireInSync: false, preserveContent: false, out _);
            if (observed is null || !CloudDirectoryStateProjection.SamePath(observed.RelativePath, original.RelativePath) ||
                !CloudPlaceholderIdentity.TryDecode(observed.Identity, out CloudPlaceholderIdentity? identity) ||
                identity.ItemId != original.ItemId || identity.RemoteId != original.RemoteId ||
                (original.LocalFileId is long recorded && CloudItemInspector.Inspect(guard, source, CloudItemKind.File).LocalFileId != recorded))
            {
                return null;
            }

            parents = parentLease.Parents;
            targetRelativePath = ReadRemoteFileMoveTargetPath(target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
            Win32Exception or CloudFilesException or NotSupportedException)
        {
            // A blocked move still records its conflict when the native source cannot be authenticated.
            return null;
        }

        // This is conflict evidence. Only a later explicit resolution may prepare or rename the file.
        await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!SameRemoteItemOwner(await transaction.Items.GetByItemIdAsync(original.ItemId, cancellationToken).ConfigureAwait(false), original))
        {
            return null;
        }
        Guid scope = await CloudDirectoryMoveEvidence.GetScopeAsync(transaction, false, cancellationToken).ConfigureAwait(false);
        if (scope == Guid.Empty)
        {
            scope = await CloudDirectoryMoveEvidence.GetScopeAsync(transaction, true, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        return CreateRemoteFileMoveIntent(scope, request, original, observed, parents, targetRelativePath,
            requireInSync: false, localOperations);
    }

    private async ValueTask<RemoteMoveIntent?> PrepareRemoteFileMoveAsync(CloudRemoteChange change,
        CloudItemState original, CloudRemoteApplyOptions effectiveOptions, RemoteChangeRequest request,
        CancellationToken cancellationToken, string? checkpointName = null, RemoteMoveIntent? conflictEvidence = null,
        CloudItemSnapshot? authorizedSource = null)
    {
        string source = ToFullPath(change.PreviousRelativePath!);
        string target = ToFullPath(change.RelativePath);
        using CloudPathHandleLease chains = CloudPathHandleLease.OpenParentChains(SyncRootPath, [source, target]);
        using RemoteNamespaceParentLease parentLease = HoldRemoteNamespaceParents(source, target);
        using SafeFileHandle guard = WindowsFileMetadata.Open(source, preventDelete: true);
        // An early conflict can retain a binding while the file is dirty. A later mismatch
        // leaves that conflict open before any authorized preparation is written.
        bool bindingOnly = conflictEvidence is { RequireInSync: false };
        RemoteNamespaceObject? observed = TryObserveRemoteNamespaceObject(guard, directory: false,
            effectiveOptions.PreserveUnsynchronizedLocalContent, preserveContent: effectiveOptions.PreserveUnsynchronizedLocalContent, out string? mismatch);
        if (observed is null)
        {
            if (bindingOnly) { return null; }
            throw new IOException(mismatch);
        }
        if (authorizedSource is not null && (observed.Binding != authorizedSource.LocalBinding ||
            !observed.Identity.AsSpan().SequenceEqual(authorizedSource.PlaceholderIdentity.Span)))
        {
            return null;
        }
        if (conflictEvidence is not null)
        {
            if (!SameRemoteNamespaceBinding(conflictEvidence.Object, observed) ||
                observed.RelativePath != conflictEvidence.Object.RelativePath)
            {
                if (bindingOnly) { return null; }
                throw RemoteMoveUnresolved(conflictEvidence, "conflict source validation");
            }
            ValidateRemoteMoveParents(conflictEvidence, source, target);
        }
        CloudPlaceholderIdentity identity = CloudPlaceholderIdentity.Decode(observed.Identity);
        if (original.IsTombstone || original.Kind != CloudItemKind.File || original.RemoteId != change.RemoteId ||
            (change.ItemId.HasValue && change.ItemId != original.ItemId) || identity.ItemId != original.ItemId ||
            identity.RemoteId != original.RemoteId || !CloudDirectoryStateProjection.SamePath(observed.RelativePath, original.RelativePath))
        {
            throw new IOException("The remote move source does not match its original durable identity.");
        }

        IReadOnlyList<RemoteNamespaceObject> parents = parentLease.Parents;
        string targetRelativePath = ReadRemoteFileMoveTargetPath(target);
        await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!SameRemoteItemState(await transaction.Items.GetByItemIdAsync(original.ItemId, cancellationToken).ConfigureAwait(false), original))
        {
            throw new IOException("The remote move source state changed during preparation.");
        }

        foreach (CloudStateCheckpoint checkpoint in await transaction.Checkpoints.ListAsync(RemoteMoveIntent.Prefix, cancellationToken).ConfigureAwait(false))
        {
            RemoteMoveIntent pending = RemoteMoveIntent.Decode(checkpoint.Value);
            if (pending.Original.ItemId == original.ItemId)
            {
                throw new IOException("Replay the original pending remote move before preparing another move for this item.");
            }
        }

        IReadOnlyList<CloudOperationJournalEntry> localOperations = await ReadValidatedRemoteLocalOperationsAsync(
            transaction, original.ItemId, int.MaxValue, cancellationToken).ConfigureAwait(false);
        if (effectiveOptions.PreserveUnsynchronizedLocalContent && localOperations.Count != 0)
        {
            throw new IOException("Local operations changed during remote move preparation.");
        }
        if (effectiveOptions.PreserveUnsynchronizedLocalContent &&
            await HasPendingMoveObservationAsync(transaction, original, change.RelativePath, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        Guid scope = await CloudDirectoryMoveEvidence.GetScopeAsync(transaction, true, cancellationToken).ConfigureAwait(false);
        RemoteMoveIntent intent = CreateRemoteFileMoveIntent(scope, request, original, observed, parents, targetRelativePath,
            effectiveOptions.PreserveUnsynchronizedLocalContent, localOperations);
        await transaction.Checkpoints.UpsertAsync(new(checkpointName ?? RemoteMoveIntent.Name(intent.BatchId, intent.EntryIndex),
            intent.Encode(), DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        ValidateRemoteMoveParents(intent, source, target);
        RequireSameRemoteNamespaceObject(observed, ObserveRemoteNamespaceObject(guard, false, intent.RequireInSync, intent.RequireInSync));
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return intent;
    }

    private string ReadRemoteFileMoveTargetPath(string target)
    {
        using SafeFileHandle parent = WindowsFileMetadata.Open(Path.GetDirectoryName(target)!, preventDelete: true);
        string actualTarget = Path.Combine(WindowsFileMetadata.ReadFinalPath(parent.DangerousGetHandle()), Path.GetFileName(target));
        return Path.GetRelativePath(SyncRootPath, actualTarget);
    }

    private RemoteMoveIntent CreateRemoteFileMoveIntent(Guid scope, RemoteChangeRequest request, CloudItemState original,
        RemoteNamespaceObject observed, IReadOnlyList<RemoteNamespaceObject> parents, string targetRelativePath,
        bool requireInSync, IReadOnlyList<CloudOperationJournalEntry> localOperations)
    {
        CloudRemoteApplyOptions policy = request.Options;
        return new(scope, SyncRootPath, request.Batch.BatchId, request.EntryIndex,
            request.Batch.Fingerprint.ToArray(), targetRelativePath, policy.PreserveUnsynchronizedLocalContent, policy.SuppressLocalEcho,
            policy.EchoSuppressionLifetime.Ticks, policy.EchoSuppressionObservationCount, original, observed, parents, null,
            requireInSync, RemoteNamespaceEvidence.FingerprintOperations(localOperations), null);
    }

    private async ValueTask<RemoteEntryOutcome> CompleteRemoteFileMoveAsync(CloudRemoteChange change,
        RemoteMoveIntent intent, CancellationToken cancellationToken, string? checkpointName = null)
    {
        string source = ToFullPath(intent.Object.RelativePath);
        string target = ToFullPath(intent.TargetRelativePath);
        using CloudPathHandleLease chains = CloudPathHandleLease.OpenParentChains(SyncRootPath, [source, target]);
        using RemoteNamespaceParentLease parentLease = HoldRemoteNamespaceParents(source, target);
        ValidateRemoteMoveParents(intent, source, target);
        bool requireInSync = intent.RequireInSync && intent.ProjectedAtTicks is null;
        // NTFS can inherit the creation time of a recently deleted target name. Explicit
        // conflict resolution still checks the original source time and the exact target
        // file binding, placeholder identity, and content metadata.
        bool compareTargetCreationTime = checkpointName is null;
        using SafeFileHandle? sourceHandle = TryOpenRemoteNamespaceObject(source);
        RemoteNamespaceObject? atSource = sourceHandle is null ? null :
            ObserveRemoteNamespaceObject(sourceHandle, false, requireInSync: false, preserveContent: false);
        // An exact-path move leaves the file at its source spelling. A committed projection
        // still requires target and USN validation without issuing that rename again.
        bool projectedAtSamePath = intent.ProjectedAtTicks.HasValue && intent.Object.RelativePath == intent.TargetRelativePath;
        bool notMoved = !projectedAtSamePath && atSource is not null && SameRemoteNamespaceBinding(intent.Object, atSource) &&
            atSource.RelativePath == intent.Object.RelativePath;
        // A proven unmoved source allows local observations to settle the move before
        // examining an unrelated target.
        using SafeFileHandle? targetHandle = notMoved ? null : TryOpenRemoteNamespaceObject(target);
        RemoteNamespaceObject? atTarget = targetHandle is null ? null :
            ObserveRemoteNamespaceObject(targetHandle, false, requireInSync: false, preserveContent: false);
        bool moved = atTarget is not null && SameRemoteNamespaceObject(intent.Object, atTarget, compareTargetCreationTime) &&
            atTarget.RelativePath == intent.TargetRelativePath;
        bool samePath = CloudDirectoryStateProjection.SamePath(intent.Object.RelativePath, intent.TargetRelativePath);
        if ((!moved && !notMoved) || (!samePath && moved && atSource is not null) ||
            (intent.ProjectedAtTicks.HasValue && !moved))
        {
            throw RemoteMoveUnresolved(intent, "native observation");
        }

        if (moved)
        {
            RequireSameRemoteNamespaceObject(intent.Object,
                ObserveRemoteNamespaceObject(targetHandle!, false, requireInSync, intent.RequireInSync), compareTargetCreationTime);
        }

        if (intent.ProjectedUsn is long usn && WindowsFileUsn.Read(target, expectedDirectory: false) != usn)
        {
            throw RemoteMoveUnresolved(intent, "post-projection native USN validation");
        }

        // Order the final protection check and rename against feed commits, including on
        // custom stores that allow overlapping transactions.
        using IDisposable? publication = !moved && intent.RequireInSync
            ? await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false) : null;
        // The synchronous rename invokes no application callback.
        // A failed/ambiguous commit leaves the preparation, or its committed projected stage,
        // for the next call to reread; never assume rollback from the thrown exception alone.
        await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string name = checkpointName ?? RemoteMoveIntent.Name(intent.BatchId, intent.EntryIndex);
        CloudStateCheckpoint? retained = await transaction.Checkpoints.GetAsync(name, cancellationToken).ConfigureAwait(false);
        if (retained is null || !retained.Value.Span.SequenceEqual(intent.Encode()))
        {
            throw RemoteMoveUnresolved(intent, "preparation authentication");
        }

        CloudItemState? current = await transaction.Items.GetByItemIdAsync(intent.Original.ItemId, cancellationToken).ConfigureAwait(false);
        CloudItemState expected = intent.Original;
        bool matchesProjection = intent.ProjectedAtTicks.HasValue
            ? MatchesProjectedRemoteFileMove(current, intent, change.RelativePath)
            : SameRemoteItemState(current, expected);
        if (!matchesProjection)
        {
            throw RemoteMoveUnresolved(intent, "durable projection validation");
        }

        bool checkLocalObservations = !moved && intent.RequireInSync;
        bool observed = checkLocalObservations && await HasPendingMoveObservationAsync(transaction, expected,
            change.RelativePath, cancellationToken).ConfigureAwait(false);
        bool restoredArrival = checkLocalObservations && !observed && Path.Exists(target) &&
            await CloudLocalChangeFeed.RestoreLegacyTargetObservationsAsync(transaction, CloudLocalChangeFeed.NamespaceObservationsPrefix,
                change.RelativePath, cancellationToken).ConfigureAwait(false);
        if (observed || restoredArrival)
        {
            using SafeFileHandle guard = WindowsFileMetadata.Open(source, preventDelete: true);
            RemoteNamespaceObject retainedSource = ObserveRemoteNamespaceObject(guard, false, requireInSync: false, preserveContent: false);
            if (!SameRemoteNamespaceBinding(intent.Object, retainedSource) || retainedSource.RelativePath != intent.Object.RelativePath)
            {
                throw RemoteMoveUnresolved(intent, "unmoved source validation");
            }
            if (restoredArrival)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            // Publish the conflict and transfer its original binding together. An explicit
            // resolution can then prepare a rename of the original file in its current state.
            return RemoteEntryOutcome.ConflictResult(CreateConflict(change, expected, CloudRemoteConflictReason.Metadata)) with
            {
                DeferConflictResolution = true,
                FileMoveIntent = intent,
            };
        }

        CloudItemState? occupant = await transaction.Items.GetByRelativePathAsync(change.RelativePath, cancellationToken).ConfigureAwait(false);
        if (occupant is not null && occupant.ItemId != expected.ItemId)
        {
            throw RemoteMoveUnresolved(intent, "durable projection validation");
        }
        if (!moved && !samePath)
        {
            using SafeFileHandle? occupiedTarget = TryOpenRemoteNamespaceObject(target);
            if (occupiedTarget is not null)
            {
                throw RemoteMoveUnresolved(intent, "target occupancy validation");
            }
        }

        // A forced move admitted the pending journal at projection. Its later
        // acknowledgements must not prevent settling the already completed rename.
        bool validateLocalOperations = !intent.ProjectedAtTicks.HasValue || intent.RequireInSync;
        if (validateLocalOperations && !RemoteNamespaceEvidence.FingerprintOperations(await ReadValidatedRemoteLocalOperationsAsync(transaction,
                expected.ItemId, int.MaxValue, cancellationToken).ConfigureAwait(false)).AsSpan().SequenceEqual(intent.LocalOperationsFingerprint))
        {
            throw RemoteMoveUnresolved(intent, "local operations validation");
        }

        if (!moved)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using SafeFileHandle rename = WindowsFileMetadata.OpenForRename(source);
            RequireSameRemoteNamespaceObject(intent.Object, ObserveRemoteNamespaceObject(rename, false, intent.RequireInSync, intent.RequireInSync));
            if (Path.GetRelativePath(SyncRootPath, WindowsFileMetadata.ReadFinalPath(rename.DangerousGetHandle())) != intent.Object.RelativePath)
            {
                throw RemoteMoveUnresolved(intent, "source path validation");
            }

            try
            {
                WindowsFileMetadata.Rename(rename.DangerousGetHandle(), target);
            }
            catch (Win32Exception exception)
            {
                throw CloudFilesException.FromHResult("CloudFileSystem.ApplyRemoteMove", source,
                    unchecked((int)(0x80070000u | (uint)exception.NativeErrorCode)));
            }
        }

        // Once native work starts, finish its durable projection with the admitted operation's
        // lifetime, even if cancellation or disposal was requested. Outcome publication may be
        // canceled separately; its unchanged original preparation remains available for replay.
        // Close every handle that overlapped rename before recording its final USN. NTFS can
        // append the accumulated CLOSE reason when the last such file object is released.
        sourceHandle?.Dispose();
        targetHandle?.Dispose();
        using SafeFileHandle final = WindowsFileMetadata.Open(target, preventDelete: true);
        // TrackAll can clear in-sync solely because this rename changed the name. Do not mark
        // it in sync or guess that a later dirty object is ours. Retain the observed post-rename
        // USN with projection; replay rejects any subsequent native change, even an equal-size
        // content write whose timestamps were restored. Earlier gaps still require in-sync proof.
        RemoteNamespaceObject completed = ObserveRemoteNamespaceObject(final, false, requireInSync: false, preserveContent: intent.RequireInSync);
        RequireSameRemoteNamespaceObject(intent.Object, completed, compareTargetCreationTime);
        long completedUsn = WindowsFileUsn.Read(target, expectedDirectory: false);
        if (intent.ProjectedUsn.HasValue && intent.ProjectedUsn != completedUsn)
        {
            throw RemoteMoveUnresolved(intent, "final native USN validation");
        }
        if (completed.RelativePath != intent.TargetRelativePath)
        {
            throw RemoteMoveUnresolved(intent, "exact target spelling");
        }

        ValidateRemoteMoveParents(intent, source, target);

        if (intent.ProjectedAtTicks is null)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await transaction.Items.UpsertAsync(new(expected.ItemId, change.RemoteId, change.RelativePath,
                CloudItemKind.File, change.RemoteRevision, expected.LocalFileId, false, now), CancellationToken.None).ConfigureAwait(false);
            await CloudDirectoryProvenance.RelocateRetainedPathsAsync(transaction, [expected], expected.RelativePath,
                change.RelativePath, CancellationToken.None).ConfigureAwait(false);
            if (intent.SuppressEcho)
            {
                await transaction.EchoSuppressions.UpsertAsync(new(Guid.NewGuid(), expected.ItemId,
                    CloudStateOperationKind.Move, change.RelativePath, [], now + TimeSpan.FromTicks(intent.EchoLifetimeTicks),
                    change.PreviousRelativePath, intent.EchoObservations), CancellationToken.None).ConfigureAwait(false);
            }

            await transaction.Checkpoints.UpsertAsync(new(name, (intent with { ProjectedAtTicks = now.UtcTicks, ProjectedUsn = completedUsn }).Encode(), now),
                CancellationToken.None).ConfigureAwait(false);
            RequireSameRemoteNamespaceObject(intent.Object,
                ObserveRemoteNamespaceObject(final, false, requireInSync: false, preserveContent: intent.RequireInSync), compareTargetCreationTime);
            if (WindowsFileUsn.Read(target, expectedDirectory: false) != completedUsn)
            {
                throw RemoteMoveUnresolved(intent, "post-rename native USN validation");
            }
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return RemoteEntryOutcome.AppliedResult;
    }

    private async ValueTask<bool> HasProjectedRemoteDirectoryMoveAsync(CloudDirectoryMoveProof proof, CloudItemState owner,
        CancellationToken cancellationToken)
    {
        if (!CloudDirectoryStateProjection.SamePath(owner.RelativePath, proof.DestinationRelativePath)) { return false; }
        await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        return await HasDirectoryMoveReceiptAsync(transaction, proof, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<bool> HasDirectoryMoveReceiptAsync(ICloudStateTransaction transaction, CloudDirectoryMoveProof proof,
        CancellationToken cancellationToken) =>
        await transaction.Checkpoints.GetAsync(CloudDirectoryMoveEvidence.ReceiptName(proof.ProofId), cancellationToken).ConfigureAwait(false)
            is { } receipt && receipt.Value.Span.SequenceEqual(proof.Encode());

    private async ValueTask SettleRemoteDirectoryMoveRevisionAsync(CloudRemoteChange change, CloudItemState admittedOwner,
        string preparationName, CloudDirectoryMoveReconciliationResult projection, CancellationToken cancellationToken)
    {
        using IDisposable publication = await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false);
        await using ICloudStateTransaction transaction = await _stateStore!.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        RemoteDirectoryMoveIntent intent = await ReadRemoteDirectoryMoveIntentCoreAsync(transaction.Checkpoints,
            preparationName, change, preserveContent: null, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("The projected directory move has no retained preparation.");
        CloudDirectoryMoveProof proof = intent.Proof;
        string revisionName = RemoteDirectoryMoveRevision.Name(proof.ProofId);
        CloudStateCheckpoint? revision = await transaction.Checkpoints.GetAsync(revisionName, cancellationToken).ConfigureAwait(false);
        if (RemoteDirectoryMoveRevision.IsSettled(revision)) { return; }

        CloudItemState? owner = await transaction.Items.GetByItemIdAsync(proof.RootItemId, cancellationToken).ConfigureAwait(false);
        if (!await HasDirectoryMoveReceiptAsync(transaction, proof, cancellationToken).ConfigureAwait(false) ||
            owner is not { IsTombstone: false, Kind: CloudItemKind.Directory } || owner.RemoteId != change.RemoteId ||
            !CloudDirectoryStateProjection.SamePath(owner.RelativePath, proof.DestinationRelativePath))
        {
            throw new IOException("The original directory move projection changed before revision publication.");
        }

        // Revisions are opaque. A previously projected legacy move lacks evidence that it
        // still owns the current revision. For new preparations, compare against the revision
        // captured before the move, and seal the decision atomically with any revision write.
        bool ownsRevision = revision is not null
            ? owner.RemoteRevision == RemoteDirectoryMoveRevision.ReadBefore(revision)
            : projection.Outcome == CloudDirectoryMoveReconciliationOutcome.Projected &&
                CloudDirectoryStateProjection.SamePath(admittedOwner.RelativePath, proof.SourceRelativePath) &&
                owner.RemoteRevision == admittedOwner.RemoteRevision;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (ownsRevision && owner.RemoteRevision != change.RemoteRevision)
        {
            await transaction.Items.UpsertAsync(new(owner.ItemId, owner.RemoteId, owner.RelativePath, owner.Kind,
                change.RemoteRevision, owner.LocalFileId, false, now), cancellationToken).ConfigureAwait(false);
        }
        await transaction.Checkpoints.UpsertAsync(RemoteDirectoryMoveRevision.Complete(revisionName, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<RemoteMoveOutcomeLease?> HoldRemoteMoveOutcomeAsync(ICloudStateTransaction transaction,
        CloudRemoteChange change, string name, bool resolvingConflict, CancellationToken cancellationToken)
    {
        if (change.ItemKind == CloudItemKind.File)
        {
            CloudStateCheckpoint checkpoint = await transaction.Checkpoints.GetAsync(name, cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("The projected file move has no retained preparation.");
            RemoteMoveIntent intent = RemoteMoveIntent.Decode(checkpoint.Value);
            await ValidateRemoteMoveIntentAsync(transaction, change, intent, cancellationToken).ConfigureAwait(false);
            CloudItemState? state = await transaction.Items.GetByItemIdAsync(intent.Original.ItemId, cancellationToken).ConfigureAwait(false);
            if (!intent.ProjectedAtTicks.HasValue || !MatchesProjectedRemoteFileMove(state, intent, change.RelativePath))
            {
                throw RemoteMoveUnresolved(intent, "terminal durable projection");
            }

            string target = ToFullPath(intent.TargetRelativePath);
            return HoldRemoteMoveOutcome(target, (handle, parents) =>
            {
                RemoteNamespaceObject observed = ObserveRemoteNamespaceObject(handle, false, requireInSync: false, intent.RequireInSync);
                if (observed.RelativePath != intent.TargetRelativePath ||
                    !SameRemoteNamespaceObject(intent.Object, observed, compareCreationTime: !resolvingConflict) ||
                    (intent.ProjectedUsn.HasValue && WindowsFileUsn.Read(target, expectedDirectory: false) != intent.ProjectedUsn) ||
                    parents.Any(actual => !intent.Parents.Any(expected => actual.RelativePath == expected.RelativePath &&
                        SameRemoteNamespaceBinding(expected, actual))))
                {
                    throw RemoteMoveUnresolved(intent, "terminal native target validation");
                }
            });
        }

        RemoteDirectoryMoveIntent? directory = await ReadRemoteDirectoryMoveIntentCoreAsync(transaction.Checkpoints,
            name, change, preserveContent: null, cancellationToken).ConfigureAwait(false);
        // An exact-path directory no-op reports success without preparing a native rename.
        if (directory is null) { return null; }
        CloudDirectoryMoveProof proof = directory.Proof;
        string revisionName = RemoteDirectoryMoveRevision.Name(proof.ProofId);
        CloudStateCheckpoint? revision = await transaction.Checkpoints.GetAsync(revisionName, cancellationToken).ConfigureAwait(false);
        CloudItemState? owner = await transaction.Items.GetByItemIdAsync(proof.RootItemId, cancellationToken).ConfigureAwait(false);
        if (!RemoteDirectoryMoveRevision.IsSettled(revision) ||
            !await HasDirectoryMoveReceiptAsync(transaction, proof, cancellationToken).ConfigureAwait(false) ||
            owner is not { IsTombstone: false, Kind: CloudItemKind.Directory } || owner.RemoteId != change.RemoteId ||
            !CloudDirectoryStateProjection.SamePath(owner.RelativePath, change.RelativePath))
        {
            throw new IOException("The original directory move projection changed before outcome publication.");
        }

        await transaction.Checkpoints.RemoveAsync(revisionName, cancellationToken).ConfigureAwait(false);
        return HoldRemoteMoveOutcome(ToFullPath(proof.DestinationRelativePath), (handle, parents) =>
        {
            RemoteNamespaceObject observed = ObserveRemoteNamespaceObject(handle, true, requireInSync: false);
            RemoteNamespaceObject parent = parents[^1];
            if (observed.RelativePath != proof.DestinationRelativePath || observed.Binding != proof.ExpectedBinding ||
                !observed.Identity.AsSpan().SequenceEqual(proof.ExpectedPlaceholderIdentity.Span) ||
                (directory.TargetParent is { } expected && expected != new RemoteDirectoryMoveParent(parent.Binding, parent.CreationTime)))
            {
                throw new IOException("The original directory move target changed before outcome publication.");
            }
        });
    }

    private RemoteMoveOutcomeLease HoldRemoteMoveOutcome(string target, Action<SafeFileHandle, RemoteNamespaceObject[]> validate)
    {
        RemoteNamespaceParentLease parents = HoldRemoteNamespaceParents(target, target);
        SafeFileHandle? handle = null;
        try
        {
            handle = WindowsFileMetadata.OpenNamespaceGuard(target);
            validate(handle, parents.Parents);
            return new(parents, handle, validate);
        }
        catch
        {
            handle?.Dispose();
            parents.Dispose();
            throw;
        }
    }

    private sealed class RemoteMoveOutcomeLease(RemoteNamespaceParentLease parents, SafeFileHandle handle,
        Action<SafeFileHandle, RemoteNamespaceObject[]> validate) : IDisposable
    {
        internal void Validate() => validate(handle, parents.Parents);

        public void Dispose()
        {
            handle.Dispose();
            parents.Dispose();
        }
    }

    private static async ValueTask<bool> HasPendingMoveObservationAsync(ICloudStateTransaction transaction,
        CloudItemState source, string targetRelativePath, CancellationToken cancellationToken) =>
        await HasPendingLocalObservationAsync(transaction, source.ItemId, source.RelativePath, cancellationToken).ConfigureAwait(false) ||
        await transaction.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(targetRelativePath),
            cancellationToken).ConfigureAwait(false) is not null;

    private string[] GetRemoteMoveParentPaths(string source, string target)
    {
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase) { SyncRootPath };
        foreach (string path in new[] { source, target })
        {
            string? parent = Path.GetDirectoryName(path);
            while (parent is not null && !string.Equals(parent, SyncRootPath, StringComparison.OrdinalIgnoreCase))
            {
                paths.Add(parent);
                parent = Path.GetDirectoryName(parent);
            }
        }

        return paths.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private RemoteNamespaceParentLease HoldRemoteNamespaceParents(string source, string target) =>
        HoldRemoteNamespaceParentsCore(source, target, allowMissingDirectory: false)!;

    private RemoteNamespaceParentLease? HoldRemoteNamespaceParentsCore(string source, string target, bool allowMissingDirectory)
    {
        List<SafeFileHandle> handles = [];
        RemoteNamespaceParentLease? lease = null;
        try
        {
            foreach (string path in GetRemoteMoveParentPaths(source, target))
            {
                SafeFileHandle handle = WindowsFileMetadata.OpenDirectoryGuard(path);
                handles.Add(handle);
                if (allowMissingDirectory &&
                    (WindowsFileMetadata.ReadBasic(handle.DangerousGetHandle()).Attributes &
                     (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                {
                    return null;
                }
            }

            lease = new(handles, handles.Select(handle => ObserveRemoteNamespaceObject(handle, directory: true, requireInSync: false)).ToArray());
            return lease;
        }
        catch (Win32Exception exception) when (allowMissingDirectory && exception.NativeErrorCode is 2 or 3 or 267)
        {
            return null;
        }
        finally
        {
            if (lease is null)
            {
                foreach (SafeFileHandle handle in handles)
                {
                    handle.Dispose();
                }
            }
        }
    }

    private void ValidateRemoteMoveParents(RemoteMoveIntent intent, string source, string target)
    {
        using RemoteNamespaceParentLease lease = HoldRemoteNamespaceParents(source, target);
        RemoteNamespaceObject[] parents = lease.Parents;
        if (parents.Length != intent.Parents.Count || parents.Where((parent, index) =>
            parent.RelativePath != intent.Parents[index].RelativePath || parent.Binding != intent.Parents[index].Binding ||
            parent.CreationTime != intent.Parents[index].CreationTime ||
            !parent.Identity.AsSpan().SequenceEqual(intent.Parents[index].Identity)).Any())
        {
            throw RemoteMoveUnresolved(intent, "parent provenance validation");
        }
    }

    private RemoteNamespaceObject ObserveRemoteNamespaceObject(SafeFileHandle handle, bool directory, bool requireInSync, bool preserveContent = true)
        => TryObserveRemoteNamespaceObject(handle, directory, requireInSync, preserveContent, out string? mismatch)
            ?? throw new IOException(mismatch);

    private RemoteNamespaceObject? TryObserveRemoteNamespaceObject(SafeFileHandle handle, bool directory, bool requireInSync,
        bool preserveContent, out string? mismatch)
    {
        NativeFileMetadata metadata = WindowsFileMetadata.Read(handle.DangerousGetHandle());
        bool placeholder = metadata.PlaceholderState != CfPlaceholderState.Invalid &&
            metadata.PlaceholderState.HasFlag(CfPlaceholderState.Placeholder);
        if (metadata.Directory != directory || metadata.DeletePending || (!directory && (!placeholder || metadata.Links != 1)) ||
            (metadata.ReparseTag != 0 && !placeholder) || (requireInSync && !metadata.InSync) ||
            (!directory && preserveContent && metadata.ModifiedDataSize != 0))
        {
            mismatch = "Remote namespace recovery requires the unchanged original object and safe ancestry.";
            return null;
        }

        string path = WindowsFileMetadata.ReadFinalPath(handle.DangerousGetHandle());
        if (!string.Equals(path, SyncRootPath, StringComparison.OrdinalIgnoreCase) && !IsStrictDescendant(path, SyncRootPath))
        {
            mismatch = "The observed remote move object is outside its original root.";
            return null;
        }

        mismatch = null;
        WindowsFileMetadata.FileBasicInfo basic = WindowsFileMetadata.ReadBasic(handle.DangerousGetHandle());
        return new(string.Equals(path, SyncRootPath, StringComparison.OrdinalIgnoreCase) ? string.Empty : Path.GetRelativePath(SyncRootPath, path),
            CloudLocalFileBindingPlatform.Read(handle.DangerousGetHandle(), SyncRootPath), metadata.PlaceholderIdentity,
            basic.CreationTime, basic.LastWriteTime, metadata.Length);
    }

    private static SafeFileHandle? TryOpenRemoteNamespaceObject(string path, bool guardNamespace = false)
    {
        try
        {
            return guardNamespace ? WindowsFileMetadata.OpenNamespaceGuard(path) : WindowsFileMetadata.Open(path);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode is 2 or 3)
        {
            return null;
        }
    }

    private static bool SameRemoteNamespaceBinding(RemoteNamespaceObject expected, RemoteNamespaceObject current,
        bool compareCreationTime = true) =>
        expected.Binding == current.Binding && expected.Identity.AsSpan().SequenceEqual(current.Identity) &&
        (!compareCreationTime || expected.CreationTime == current.CreationTime);

    private static bool SameRemoteNamespaceObject(RemoteNamespaceObject expected, RemoteNamespaceObject current,
        bool compareCreationTime = true) =>
        SameRemoteNamespaceBinding(expected, current, compareCreationTime) &&
        expected.LastWriteTime == current.LastWriteTime && expected.Length == current.Length;

    private static void RequireSameRemoteNamespaceObject(RemoteNamespaceObject expected, RemoteNamespaceObject current,
        bool compareCreationTime = true)
    {
        if (!SameRemoteNamespaceObject(expected, current, compareCreationTime))
        {
            throw new IOException("The native object no longer matches the retained remote move preparation.");
        }
    }

    private static bool SameRemoteItemOwner(CloudItemState? current, CloudItemState expected) =>
        current is not null && current.ItemId == expected.ItemId && current.RemoteId == expected.RemoteId &&
        current.RelativePath == expected.RelativePath && current.Kind == expected.Kind &&
        current.RemoteRevision == expected.RemoteRevision && current.LocalFileId == expected.LocalFileId &&
        current.IsTombstone == expected.IsTombstone;

    private static bool SameRemoteItemState(CloudItemState? current, CloudItemState expected) =>
        current is not null && current.UpdatedAt == expected.UpdatedAt && SameRemoteItemOwner(current, expected);

    // The projection and its receipt committed together. A later ACK can advance the
    // revision and update time while the item still owns the verified native target.
    private static bool MatchesProjectedRemoteFileMove(CloudItemState? current, RemoteMoveIntent intent, string projectedPath) =>
        current is { Kind: CloudItemKind.File, IsTombstone: false } && current.ItemId == intent.Original.ItemId &&
        current.RemoteId == intent.Original.RemoteId && current.RelativePath == projectedPath &&
        current.LocalFileId == intent.Original.LocalFileId;

    private static IOException RemoteMoveUnresolved(RemoteMoveIntent intent, string stage) =>
        new($"Remote batch '{intent.BatchId}' entry {intent.EntryIndex} remains pending at {stage}; " +
            "retain the original batch and reconcile the namespace before retrying.");

    private sealed class RemoteNamespaceParentLease(List<SafeFileHandle> handles, RemoteNamespaceObject[] parents) : IDisposable
    {
        internal RemoteNamespaceObject[] Parents => parents;
        public void Dispose()
        {
            foreach (SafeFileHandle handle in handles)
            {
                handle.Dispose();
            }
        }
    }
}
