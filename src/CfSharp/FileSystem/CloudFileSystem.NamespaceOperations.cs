using System.ComponentModel;

using CfSharp.Native;

using Microsoft.Win32.SafeHandles;

namespace CfSharp;

public sealed partial class CloudFileSystem
{
    internal async ValueTask<CloudItemMoveResult> MoveAsync(
        CloudItem item,
        CloudDirectory destination,
        string name,
        CloudMoveOptions options,
        CancellationToken cancellationToken) =>
        (await MoveCoreAsync(item, destination, name, options, remoteProtection: null, remoteDirectoryMove: null,
            cancellationToken).ConfigureAwait(false))!;

    private async ValueTask<CloudItemMoveResult?> MoveCoreAsync(
        CloudItem item,
        CloudDirectory destination,
        string name,
        CloudMoveOptions options,
        (CloudItemState Source, Guid? EchoSuppressionId)? remoteProtection,
        RemoteDirectoryMove? remoteDirectoryMove,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(options);
        string validatedName = CloudPlaceholderSpec.ValidateName(name);
        if (!destination.IsOwnedBy(this))
        {
            throw new ArgumentException(
                "The destination directory must belong to the same cloud file system.",
                nameof(destination));
        }

        if (item.RelativePath.Length == 0)
        {
            throw new InvalidOperationException("The sync root cannot be moved or renamed.");
        }

        if (item.Kind is CloudItemKind.Directory && options.ReplaceExisting)
        {
            throw new ArgumentException(
                "Directory moves cannot replace an existing destination.",
                nameof(options));
        }

        string destinationRelativePath = destination.RelativePath.Length == 0
            ? validatedName
            : Path.Combine(destination.RelativePath, validatedName);
        CloudItem movedItem = CreateItemReference(destinationRelativePath, item.Kind);
        CloudDirectoryMoveProof? directoryProof = options.DirectoryMoveProof;
        if (directoryProof is not null && (item.Kind != CloudItemKind.Directory ||
            !CloudDirectoryStateProjection.SamePath(item.RelativePath, directoryProof.SourceRelativePath) ||
            !CloudDirectoryStateProjection.SamePath(movedItem.RelativePath, directoryProof.DestinationRelativePath) ||
            validatedName != Path.GetFileName(directoryProof.DestinationRelativePath)))
        {
            throw new ArgumentException("The directory proof must identify this source and exact intended destination.", nameof(options));
        }
        if (item.Kind is CloudItemKind.Directory &&
            IsStrictDescendant(movedItem.FullPath, item.FullPath))
        {
            throw new InvalidOperationException(
                "A directory cannot be moved into itself or one of its descendants.");
        }

        CloudItemOperationScope sourceScope = item.Kind is CloudItemKind.Directory
            ? CloudItemOperationScope.Subtree(item.FullPath)
            : CloudItemOperationScope.Exact(item.FullPath);
        CloudItemOperationScope destinationScope = item.Kind is CloudItemKind.Directory
            ? CloudItemOperationScope.Subtree(movedItem.FullPath)
            : CloudItemOperationScope.Exact(movedItem.FullPath);
        using CloudFileSystemOperationLease operation = await AcquireOperationAsync(
            [sourceScope, destinationScope],
            cancellationToken).ConfigureAwait(false);
        if (operation.Covers([sourceScope, destinationScope]))
        {
            operation.EstablishContext();
        }

        // Keep the authenticated parent open without delete sharing through native rename
        // and projection. The operation lease also guards each ancestor of this path.
        using SafeFileHandle? targetParentGuard = remoteDirectoryMove is null ? null : OpenRemoteDirectoryMoveTargetParent(
            destination.FullPath, allowMissing: remoteDirectoryMove.OriginalTargetParent is not null);
        RemoteDirectoryMoveParent? targetParent = null;
        try
        {
            if (targetParentGuard is not null)
            {
                // An ordinary file can be opened by the namespace guard. It conclusively
                // differs from a retained directory parent and must use the unmoved-source check.
                bool replacedByFile = remoteDirectoryMove?.OriginalTargetParent is not null &&
                    (WindowsFileMetadata.ReadBasic(targetParentGuard.DangerousGetHandle()).Attributes &
                     (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
                if (!replacedByFile)
                {
                    targetParent = ObserveRemoteDirectoryMoveParent(targetParentGuard, destination);
                }
            }
        }
        catch (Exception exception) when (directoryProof is null &&
            exception is NotSupportedException or Win32Exception { NativeErrorCode: 1 or 50 or 87 })
        {
            throw new RemoteDirectoryMoveConflictException(CloudRemoteConflictReason.DirectoryMoveRecoveryUnavailable);
        }
        if (remoteDirectoryMove?.OriginalTargetParent is { } originalTargetParent && originalTargetParent != targetParent)
        {
            await VerifyUnmovedRemoteDirectoryForParentConflictAsync(item, directoryProof!, operation.StateStore, cancellationToken)
                .ConfigureAwait(false);
            throw new RemoteDirectoryMoveConflictException(CloudRemoteConflictReason.PathCollision, directoryProof, originalTargetParent);
        }

        LocalCloudItemInspection sourceState = CloudItemInspector.Inspect(item.FullPath, item.Kind);
        LocalCloudItemInspection destinationDirectoryState = CloudItemInspector.Inspect(
            destination.FullPath,
            CloudItemKind.Directory);
        if (!destinationDirectoryState.Exists)
        {
            throw new DirectoryNotFoundException(
                $"The destination directory does not exist: '{destination.FullPath}'.");
        }

        if (item is CloudDirectory)
        {
            // Resolve under the admitted lease, without entering a public reference API that
            // would reject Stopping. Its path scopes already cover the case-insensitive alias.
            movedItem = ResolveDirectoryMoveTarget(destination, validatedName);
            if (directoryProof is not null && movedItem.RelativePath != directoryProof.DestinationRelativePath)
            {
                throw new ArgumentException("The directory proof must identify this source and exact intended destination.", nameof(options));
            }
        }

        if (item is CloudDirectory directory && (directoryProof is not null || !sourceState.Exists))
        {
            if (directoryProof is null && remoteDirectoryMove is not null)
            {
                throw new FileNotFoundException("The remote directory source disappeared before its move was prepared.", item.FullPath);
            }
            directoryProof ??= await CloudDirectoryMoveEvidence.ReadIntentAsync(operation.StateStore,
                item.RelativePath, movedItem.RelativePath, cancellationToken).ConfigureAwait(false);
            if (directoryProof is null)
            {
                throw new FileNotFoundException("Directory recovery requires original durable pre-move evidence.", item.FullPath);
            }

            CloudDirectoryMoveReconciliationResult recovery = await ReconcileDirectoryMoveCoreAsync(directory,
                (CloudDirectory)movedItem, directoryProof, operation, cancellationToken).ConfigureAwait(false);
            if (IsCompletedDirectoryRecovery(recovery))
            {
                return await CreateRecoveredMoveResultAsync(item, movedItem, operation.StateStore, recovery).ConfigureAwait(false);
            }

            if (recovery.Outcome != CloudDirectoryMoveReconciliationOutcome.NotMoved || recovery.RequiresFullRescan)
            {
                ThrowDirectoryRecoveryFailure(item, movedItem, recovery, nativeMoveIssued: false, cancellationToken);
            }

            if (remoteDirectoryMove is { OriginalTargetParent: null })
            {
                if (destination.RelativePath.Length != 0)
                {
                    throw new RemoteDirectoryMoveConflictException(CloudRemoteConflictReason.DirectoryMoveRecoveryUnavailable, directoryProof);
                }
                CloudLocalFileBinding root = new(directoryProof.ExpectedBinding.VolumeSerialNumber,
                    directoryProof.ExpectedBinding.SyncRootFileId, directoryProof.ExpectedBinding.SyncRootFileId);
                if (targetParent!.Binding != root)
                {
                    throw new IOException("The legacy remote directory move destination is outside its original sync root.");
                }
            }

            sourceState = CloudItemInspector.Inspect(item.FullPath, item.Kind);
            if (!sourceState.Exists)
            {
                throw new FileNotFoundException("The directory changed during move validation; retry its original proof.", item.FullPath);
            }
        }

        MoveStatePlan statePlan = await ReadMoveStatePlanAsync(
            operation.StateStore,
            item,
            movedItem,
            cancellationToken).ConfigureAwait(false);
        if (statePlan.HasUnrelatedDestinationState)
        {
            if (remoteDirectoryMove is not null && directoryProof is not null && statePlan.HasUnrelatedLiveTargetOwner)
            {
                // The feed may already have projected a local rename onto the destination.
                // Settle that collision only while the prepared directory is still at its source.
                using SafeFileHandle retainedSource = WindowsFileMetadata.Open(item.FullPath, preventDelete: true);
                ValidateRemoteDirectoryMoveSource(retainedSource, directoryProof);
                throw new RemoteDirectoryMoveConflictException(CloudRemoteConflictReason.PathCollision, directoryProof, targetParent);
            }

            throw new InvalidOperationException(
                "Durable state already identifies an unrelated item at the destination path.");
        }

        if (!sourceState.Exists)
        {
            LocalCloudItemInspection destinationState = CloudItemInspector.Inspect(
                movedItem.FullPath,
                item.Kind);
            if (statePlan.SourceEntries.Count == 0 ||
                !destinationState.Exists ||
                !destinationState.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder))
            {
                throw new FileNotFoundException("The cloud item does not exist.", item.FullPath);
            }

            // A previous native move may have succeeded immediately before its durable-state
            // transaction failed. The source durable entries and destination namespace together
            // identify that retry state; complete only the missing durable rename and never issue
            // a second native move.
            try
            {
                await PersistMovedStateAsync(
                    operation.StateStore,
                    statePlan.SourceEntries,
                    item.RelativePath,
                    movedItem.RelativePath,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                throw new CloudItemCoordinationException(
                    "CloudItem.Move",
                    item.FullPath,
                    movedItem.FullPath,
                    operationUsn: null,
                    exception);
            }

            CloudItemSnapshot retriedSnapshot = await InspectCoreAsync(
                movedItem,
                operation.StateStore,
                CancellationToken.None).ConfigureAwait(false);
            return new CloudItemMoveResult(
                item.FullPath,
                movedItem.FullPath,
                movedItem,
                retriedSnapshot,
                statePlan.SourceEntries.Count);
        }

        string nativeSourcePath = item.FullPath;
        if (item is CloudDirectory samePathDirectory &&
            string.Equals(item.FullPath, movedItem.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            // A case-insensitive source reference alone cannot distinguish a no-op from a
            // case-only rename. Use the observed spelling, including for the native rename.
            nativeSourcePath = ReadDirectoryMovePath(samePathDirectory);
        }

        if (string.Equals(nativeSourcePath, movedItem.FullPath, StringComparison.Ordinal))
        {
            CloudItemSnapshot unchangedSnapshot = await InspectCoreAsync(
                movedItem,
                operation.StateStore,
                cancellationToken).ConfigureAwait(false);
            return new CloudItemMoveResult(
                item.FullPath,
                movedItem.FullPath,
                movedItem,
                unchangedSnapshot,
                durableStateEntriesUpdated: 0);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (item is CloudDirectory managedDirectory && directoryProof is null &&
            (remoteDirectoryMove is not null || HasManagedDirectoryRoot(sourceState, statePlan.SourceEntries, item.RelativePath)))
        {
            try
            {
                directoryProof = await PrepareDirectoryMoveCoreAsync(managedDirectory, (CloudDirectory)movedItem,
                    operation, cancellationToken, remoteDirectoryMove, targetParent).ConfigureAwait(false);
            }
            catch (CloudDirectoryEvidenceUnavailableException)
            {
                if (remoteDirectoryMove is not null)
                {
                    throw new RemoteDirectoryMoveConflictException(CloudRemoteConflictReason.DirectoryMoveRecoveryUnavailable);
                }
                // Additive recovery evidence cannot remove ordinary native move availability
                // on storage without complete IDs or beyond the bounded preparation capacity.
            }
        }

        // Directory preparation can overlap journal publication. Order the final check and
        // native move against that publication, including for stores with parallel transactions.
        using (IDisposable? publication = remoteProtection.HasValue
            ? await _metadataEchoAuthority.AcquirePublicationAsync(cancellationToken).ConfigureAwait(false) : null)
        {
            if (remoteProtection is { } protection)
            {
                await using ICloudStateTransaction transaction = await operation.StateStore.BeginTransactionAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (await HasPendingMoveObservationAsync(transaction, protection.Source, movedItem.RelativePath,
                        cancellationToken).ConfigureAwait(false) ||
                    (remoteDirectoryMove is not null && (await ReadValidatedRemoteLocalOperationsAsync(transaction,
                        protection.Source.ItemId, 1, cancellationToken).ConfigureAwait(false)).Count != 0))
                {
                    if (remoteDirectoryMove is not null)
                    {
                        using SafeFileHandle retainedSource = WindowsFileMetadata.Open(nativeSourcePath, preventDelete: true);
                        ValidateRemoteDirectoryMoveSource(retainedSource, directoryProof!);
                        throw new RemoteDirectoryMoveConflictException(CloudRemoteConflictReason.Metadata, directoryProof, targetParent);
                    }
                    if (protection.EchoSuppressionId is Guid suppressionId)
                    {
                        await transaction.EchoSuppressions.RemoveAsync(suppressionId, cancellationToken).ConfigureAwait(false);
                        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    return null;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (remoteDirectoryMove?.RegisterEchoBeforeRename is { } registerEcho)
            {
                await registerEcho(cancellationToken).ConfigureAwait(false);
            }
            if (remoteDirectoryMove?.ResolutionConflictId is Guid conflictId)
            {
                await BeginRemoteDirectoryMoveResolutionAsync(operation.StateStore, conflictId, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                if (item.Kind is CloudItemKind.File)
                {
                    File.Move(item.FullPath, movedItem.FullPath, options.ReplaceExisting);
                }
                else if (remoteDirectoryMove is not null)
                {
                    if (ObserveRemoteDirectoryMoveParent(targetParentGuard!, destination) != targetParent)
                    {
                        throw new IOException("The remote directory move destination parent changed before rename.");
                    }
                    RenameRemoteDirectory(nativeSourcePath, movedItem.FullPath, directoryProof!, targetParent!,
                        remoteProtection.HasValue, cancellationToken);
                }
                else
                {
                    Directory.Move(nativeSourcePath, movedItem.FullPath);
                }
            }
            catch (Win32Exception exception)
            {
                throw CloudFilesException.FromHResult("CloudItem.Move", item.FullPath,
                    unchecked((int)(0x80070000u | (uint)exception.NativeErrorCode)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw CloudFilesException.FromException("CloudItem.Move", item.FullPath, exception);
            }
        }

        if (item is CloudDirectory movedDirectory && directoryProof is not null)
        {
            // Native success must finish its durable phase under the already admitted lease.
            // Public reference creation or reacquisition would reject Stopping while disposal
            // is waiting for this operation to release the still-live store and path scopes.
            CloudDirectoryMoveReconciliationResult recovery = await ReconcileDirectoryMoveCoreAsync(movedDirectory,
                (CloudDirectory)movedItem, directoryProof, operation, CancellationToken.None).ConfigureAwait(false);
            if (!IsCompletedDirectoryRecovery(recovery))
            {
                ThrowDirectoryRecoveryFailure(item, movedItem, recovery, nativeMoveIssued: true, CancellationToken.None);
            }

            return await CreateRecoveredMoveResultAsync(item, movedItem, operation.StateStore, recovery).ConfigureAwait(false);
        }

        try
        {
            await PersistMovedStateAsync(
                operation.StateStore,
                statePlan.SourceEntries,
                item.RelativePath,
                movedItem.RelativePath,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw new CloudItemCoordinationException(
                "CloudItem.Move",
                item.FullPath,
                movedItem.FullPath,
                operationUsn: null,
                exception);
        }

        CloudItemSnapshot snapshot = await InspectCoreAsync(
            movedItem,
            operation.StateStore,
            CancellationToken.None).ConfigureAwait(false);
        return new CloudItemMoveResult(
            item.FullPath,
            movedItem.FullPath,
            movedItem,
            snapshot,
            statePlan.SourceEntries.Count);
    }

    private RemoteDirectoryMoveParent ObserveRemoteDirectoryMoveParent(SafeFileHandle guard, CloudDirectory destination)
    {
        RemoteNamespaceObject parent = ObserveRemoteNamespaceObject(guard, directory: true, requireInSync: false);
        if (!CloudDirectoryStateProjection.SamePath(parent.RelativePath, destination.RelativePath))
        {
            throw new IOException("The remote directory move destination parent is outside the requested path.");
        }
        return new(parent.Binding, parent.CreationTime);
    }

    private static SafeFileHandle? OpenRemoteDirectoryMoveTargetParent(string path, bool allowMissing)
    {
        try { return WindowsFileMetadata.OpenDirectoryGuard(path); }
        catch (Win32Exception exception) when (allowMissing && exception.NativeErrorCode is 2 or 3) { return null; }
    }

    private async ValueTask VerifyUnmovedRemoteDirectoryForParentConflictAsync(CloudItem source, CloudDirectoryMoveProof proof,
        ICloudStateStore stateStore, CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await stateStore.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        CloudItemState? owner = await transaction.Items.GetByItemIdAsync(proof.RootItemId, cancellationToken).ConfigureAwait(false);
        if (owner is not { IsTombstone: false, Kind: CloudItemKind.Directory } ||
            !CloudDirectoryStateProjection.SamePath(owner.RelativePath, proof.SourceRelativePath) ||
            await transaction.Checkpoints.GetAsync(CloudDirectoryMoveEvidence.ReceiptName(proof.ProofId), cancellationToken).ConfigureAwait(false) is not null ||
            await CloudDirectoryMoveEvidence.AuthenticateAsync(transaction, proof, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new IOException("The remote directory move has no proof of an unmoved source with its original durable owner.");
        }

        using SafeFileHandle retainedSource = WindowsFileMetadata.Open(source.FullPath, preventDelete: true);
        ValidateRemoteDirectoryMoveSource(retainedSource, proof);
    }

    private void RenameRemoteDirectory(string source, string destination, CloudDirectoryMoveProof proof, RemoteDirectoryMoveParent targetParent,
        bool requireInSync, CancellationToken cancellationToken)
    {
        // Bind the final checks and rename to the same directory object. Opening the source
        // again by name after validation could move a replacement into the remote target.
        using SafeFileHandle rename = WindowsFileMetadata.OpenForRename(source);
        DirectoryNativeObservation actual = ValidateRemoteDirectoryMoveSource(rename, proof);
        if (requireInSync && !actual.InSync)
        {
            throw new RemoteDirectoryMoveConflictException(CloudRemoteConflictReason.Move, proof, targetParent);
        }
        cancellationToken.ThrowIfCancellationRequested();
        WindowsFileMetadata.Rename(rename.DangerousGetHandle(), destination);
    }

    private DirectoryNativeObservation ValidateRemoteDirectoryMoveSource(SafeFileHandle source, CloudDirectoryMoveProof proof)
    {
        DirectoryNativeObservation actual = CloudDirectoryMoveEvidence.Capture(source.DangerousGetHandle(), SyncRootPath);
        if (!CloudDirectoryNativeValidation.MatchesProof(actual, proof) ||
            Path.GetRelativePath(SyncRootPath, actual.ActualPath) != proof.SourceRelativePath)
        {
            throw new IOException("The remote move directory no longer matches the original native source.");
        }
        return actual;
    }

    private sealed record RemoteDirectoryMove(CloudItemSnapshot? Source, RemoteChangeRequest? Request, bool ForceApply = false)
    {
        internal RemoteDirectoryMoveParent? OriginalTargetParent { get; init; }
        internal string? PreparationName { get; init; }
        internal Guid? ResolutionConflictId { get; init; }
        internal Func<CancellationToken, ValueTask>? RegisterEchoBeforeRename { get; init; }
    }

    private sealed class RemoteDirectoryMoveConflictException(CloudRemoteConflictReason reason, CloudDirectoryMoveProof? proof = null,
        RemoteDirectoryMoveParent? targetParent = null) : Exception
    {
        internal CloudRemoteConflictReason Reason { get; } = reason;
        internal CloudDirectoryMoveProof? Proof { get; } = proof;
        internal RemoteDirectoryMoveParent? TargetParent { get; } = targetParent;
    }

    private static bool HasManagedDirectoryRoot(LocalCloudItemInspection native,
        IReadOnlyList<CloudItemState> entries, string relativePath)
    {
        if (!native.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder))
        {
            return false;
        }

        try
        {
            CloudPlaceholderIdentity identity = CloudPlaceholderIdentity.Decode(native.PlaceholderIdentity);
            return entries.Any(entry => entry.ItemId == identity.ItemId && entry.RemoteId == identity.RemoteId &&
                entry.Kind == CloudItemKind.Directory && !entry.IsTombstone &&
                CloudDirectoryStateProjection.SamePath(entry.RelativePath, relativePath));
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsCompletedDirectoryRecovery(CloudDirectoryMoveReconciliationResult recovery) =>
        recovery.Outcome is CloudDirectoryMoveReconciliationOutcome.Projected or CloudDirectoryMoveReconciliationOutcome.AlreadyProjected &&
        recovery.DurableProjectionCommitted;

    private static async ValueTask<CloudItemMoveResult> CreateRecoveredMoveResultAsync(CloudItem source,
        CloudItem target, ICloudStateStore store, CloudDirectoryMoveReconciliationResult recovery) =>
        new(source.FullPath, target.FullPath, target, await InspectCoreAsync(target, store, CancellationToken.None).ConfigureAwait(false),
            recovery.DurableStateEntriesUpdated, recovery);

    private static void ThrowDirectoryRecoveryFailure(CloudItem source, CloudItem target,
        CloudDirectoryMoveReconciliationResult recovery, bool nativeMoveIssued, CancellationToken cancellationToken)
    {
        Exception error = recovery.Error ?? new InvalidOperationException(
            $"The directory proof cannot coordinate this move ({recovery.Outcome}); reconcile the namespace before retrying.");
        if (nativeMoveIssued || recovery.NativeMoveObserved)
        {
            throw new CloudItemCoordinationException("CloudItem.Move", source.FullPath, target.FullPath, null, error, recovery);
        }

        if (recovery.Outcome == CloudDirectoryMoveReconciliationOutcome.Canceled)
        {
            throw new OperationCanceledException("Directory move validation was canceled.", error, cancellationToken);
        }

        throw new InvalidOperationException("The directory move proof could not be verified.", error);
    }

    internal async ValueTask<CloudItemDeleteResult> DeleteAsync(
        CloudItem item,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.RelativePath.Length == 0)
        {
            throw new InvalidOperationException("The sync root cannot be deleted.");
        }

        CloudItemOperationScope scope = item.Kind is CloudItemKind.Directory
            ? CloudItemOperationScope.Subtree(item.FullPath)
            : CloudItemOperationScope.Exact(item.FullPath);
        using CloudFileSystemOperationLease operation = await AcquireOperationAsync(
            [scope],
            cancellationToken).ConfigureAwait(false);
        LocalCloudItemInspection current = CloudItemInspector.Inspect(item.FullPath, item.Kind);
        if (!current.Exists)
        {
            throw new FileNotFoundException("The cloud item does not exist.", item.FullPath);
        }

        cancellationToken.ThrowIfCancellationRequested();
        DeleteLocalItem(item.FullPath, item.Kind, "CloudItem.Delete");
        bool durableStateUpdated;
        try
        {
            durableStateUpdated = await PersistTombstonesAsync(
                operation.StateStore,
                item.RelativePath,
                includeDescendants: item.Kind is CloudItemKind.Directory,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw new CloudItemCoordinationException(
                "CloudItem.Delete",
                item.FullPath,
                operationUsn: null,
                exception);
        }

        CloudItemSnapshot snapshot = await InspectCoreAsync(
            item,
            operation.StateStore,
            CancellationToken.None).ConfigureAwait(false);
        return new CloudItemDeleteResult(
            item.FullPath,
            item.Kind,
            durableStateUpdated,
            snapshot);
    }

    private static async ValueTask<MoveStatePlan> ReadMoveStatePlanAsync(
        ICloudStateStore stateStore,
        CloudItem source,
        CloudItem destination,
        CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await stateStore
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<CloudItemState> sourceEntries = source.Kind is CloudItemKind.Directory
            ? await transaction.Items.ListSubtreeAsync(source.RelativePath, cancellationToken)
                .ConfigureAwait(false)
            : await ReadExactStateAsync(
                transaction.Items,
                source.RelativePath,
                cancellationToken).ConfigureAwait(false);
        IReadOnlyList<CloudItemState> destinationEntries = destination.Kind is CloudItemKind.Directory
            ? await transaction.Items.ListSubtreeAsync(destination.RelativePath, cancellationToken)
                .ConfigureAwait(false)
            : await ReadExactStateAsync(
                transaction.Items,
                destination.RelativePath,
                cancellationToken).ConfigureAwait(false);
        sourceEntries = CloudDirectoryStateProjection.CurrentGenerations(sourceEntries);
        destinationEntries = CloudDirectoryStateProjection.CurrentGenerations(destinationEntries);
        HashSet<Guid> sourceIds = sourceEntries.Select(static entry => entry.ItemId).ToHashSet();
        bool hasUnrelatedDestinationState = destinationEntries.Any(entry =>
            !sourceIds.Contains(entry.ItemId));
        bool hasUnrelatedLiveTargetOwner = hasUnrelatedDestinationState && destinationEntries.Any(entry =>
            !entry.IsTombstone && CloudDirectoryStateProjection.SamePath(entry.RelativePath, destination.RelativePath) &&
            !sourceIds.Contains(entry.ItemId));
        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        return new MoveStatePlan(
            Array.AsReadOnly(sourceEntries.ToArray()),
            hasUnrelatedDestinationState,
            hasUnrelatedLiveTargetOwner);
    }

    private static async ValueTask<IReadOnlyList<CloudItemState>> ReadExactStateAsync(
        ICloudItemStateRepository items,
        string relativePath,
        CancellationToken cancellationToken)
    {
        CloudItemState? item = await items
            .GetByRelativePathAsync(relativePath, cancellationToken)
            .ConfigureAwait(false);
        return item is null ? [] : [item];
    }

    private static async ValueTask PersistMovedStateAsync(
        ICloudStateStore stateStore,
        IReadOnlyList<CloudItemState> sourceEntries,
        string sourceRelativePath,
        string destinationRelativePath,
        CancellationToken cancellationToken)
    {
        if (sourceEntries.Count == 0)
        {
            return;
        }

        await using ICloudStateTransaction transaction = await stateStore
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        await CloudDirectoryStateProjection.ProjectAsync(transaction, sourceEntries,
            sourceRelativePath, destinationRelativePath, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
        await CloudDirectoryProvenance.RelocateRetainedPathsAsync(transaction, sourceEntries,
            sourceRelativePath, destinationRelativePath, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<bool> PersistTombstoneAsync(
        ICloudStateStore stateStore,
        string relativePath,
        CancellationToken cancellationToken)
        => await PersistTombstonesAsync(
            stateStore,
            relativePath,
            includeDescendants: false,
            cancellationToken).ConfigureAwait(false);

    private static async ValueTask<bool> PersistTombstonesAsync(
        ICloudStateStore stateStore,
        string relativePath,
        bool includeDescendants,
        CancellationToken cancellationToken)
    {
        await using ICloudStateTransaction transaction = await stateStore
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<CloudItemState> existing = includeDescendants
            ? await transaction.Items.ListSubtreeAsync(relativePath, cancellationToken)
                .ConfigureAwait(false)
            : await ReadExactStateAsync(transaction.Items, relativePath, cancellationToken)
                .ConfigureAwait(false);
        if (existing.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        DateTimeOffset updatedAt = DateTimeOffset.UtcNow;
        foreach (CloudItemState item in existing.Where(item => !item.IsTombstone))
        {
            await transaction.Items.UpsertAsync(
                new CloudItemState(
                    item.ItemId,
                    item.RemoteId,
                    item.RelativePath,
                    item.Kind,
                    item.RemoteRevision,
                    item.LocalFileId,
                    isTombstone: true,
                    updatedAt),
                cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static void DeleteLocalItem(string path, CloudItemKind kind, string operation)
    {
        try
        {
            if (kind is CloudItemKind.File)
            {
                File.Delete(path);
            }
            else
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw CloudFilesException.FromException(operation, path, exception);
        }
    }

    private static bool IsStrictDescendant(string candidate, string ancestor)
    {
        if (string.Equals(candidate, ancestor, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string prefix = Path.TrimEndingDirectorySeparator(ancestor) + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record MoveStatePlan(
        IReadOnlyList<CloudItemState> SourceEntries,
        bool HasUnrelatedDestinationState,
        bool HasUnrelatedLiveTargetOwner);
}
