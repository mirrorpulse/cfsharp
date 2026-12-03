namespace CfSharp;

public sealed partial class CloudLocalChangeFeed
{
    private readonly Guid _scanScope = Guid.NewGuid();
    private long _lossGeneration;
    private long _persistedLossGeneration;
    private long _rescanAcknowledgementGeneration;
    private CloudLocalChangeRescan? _observedRescan;

    /// <summary>Captures the boundary immediately before the application starts a full rescan.</summary>
    /// <returns>A boundary to pass back when acknowledging the completed reconciliation.</returns>
    /// <remarks>
    /// This operation reads in-memory state. It does not scan the filesystem, wait for watcher
    /// notifications or require the optional paging capability. Use the returned boundary with
    /// <see cref="AcknowledgeFullRescanAsync(CloudLocalChangeRescan, CancellationToken)"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The feed is not started or its worker failed.</exception>
    /// <exception cref="ObjectDisposedException">The feed has been disposed.</exception>
    public CloudLocalChangeRescan BeginFullRescan()
    {
        EnsureStarted();
        ThrowIfFailed();
        return CaptureRescanBoundary();
    }

    private CloudLocalChangeRescan CaptureRescanBoundary()
    {
        long lossGeneration = Volatile.Read(ref _lossGeneration);
        long acknowledgementGeneration = Volatile.Read(ref _rescanAcknowledgementGeneration);
        var metadata = _metadataEchoAuthority?.CaptureReconciliationRetention();
        return new CloudLocalChangeRescan(_scanScope, lossGeneration, acknowledgementGeneration,
            metadata?.ReconciliationGeneration, metadata?.RetainReceipt);
    }

    private void RememberObservedRescan(long acknowledgementGeneration)
    {
        // Legacy clients start a reconciliation on the first full-rescan result. A later
        // probe must not advance the boundary for the reconciliation already in progress.
        if (_metadataEchoAuthority is not null && Volatile.Read(ref _observedRescan) is null)
        {
            lock (_gate)
            {
                if (_observedRescan is null && acknowledgementGeneration == _rescanAcknowledgementGeneration)
                { Volatile.Write(ref _observedRescan, CaptureRescanBoundary()); }
            }
        }
    }

    /// <summary>Captures a finite boundary for non-waiting, bounded reads of pending local changes.</summary>
    /// <param name="cancellationToken">Token that cancels the read without changing durable state.</param>
    /// <returns>A handle-free scan owned by this running feed, including its reconciliation status.</returns>
    /// <remarks>
    /// Journal and recovery markers are read in one short transaction. Later enqueues lie outside
    /// the captured boundary. Call ReadPageAsync with zero initially; restarting requires a new
    /// scan. This Windows feed can have concurrent consumers; callers own their dispatch and ACK
    /// coordination. Capturing a scan does not wait for native notifications still being processed.
    /// Loss pending before or received during capture requires reconciliation even if its marker
    /// finishes persisting before the scan is returned.
    /// </remarks>
    /// <exception cref="NotSupportedException">The custom journal does not implement optional paging.</exception>
    /// <exception cref="InvalidOperationException">The feed is not started or its worker failed.</exception>
    /// <exception cref="ObjectDisposedException">The feed has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The read was canceled.</exception>
    public async ValueTask<CloudLocalChangeScan> BeginScanAsync(CancellationToken cancellationToken = default)
    {
        EnsureStarted();
        ThrowIfFailed();
        // Match the snapshot against loss known durable before acquisition. A pending marker
        // can finish after rollback, clearing the transient flag without belonging to this scan.
        long generation = Volatile.Read(ref _persistedLossGeneration);
        long acknowledgementGeneration = Volatile.Read(ref _rescanAcknowledgementGeneration);
        await using ICloudStateTransaction transaction = await _stateStore.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        ICloudOperationJournalPaging paging = RequirePaging(transaction);
        long through = await paging.GetHighWaterSequenceAsync(cancellationToken).ConfigureAwait(false);
        bool rescan = await RequiresScanReconciliationAsync(transaction, cancellationToken).ConfigureAwait(false);
        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfFailed();
        rescan |= HasUnpersistedLoss || generation != Volatile.Read(ref _lossGeneration) ||
            acknowledgementGeneration != Volatile.Read(ref _rescanAcknowledgementGeneration);
        if (rescan) { RememberObservedRescan(acknowledgementGeneration); }
        return new CloudLocalChangeScan(_scanScope, through, rescan, generation, acknowledgementGeneration);
    }

    /// <summary>Reads one typed page inside a previously captured scan, without waiting or acknowledging.</summary>
    /// <param name="scan">The scan created by this feed during its current lifetime.</param>
    /// <param name="afterSequence">Exclusive lower bound, initially zero, then the preceding page's cursor.</param>
    /// <param name="limit">Maximum delivered changes, from one through 4096, independent of BatchSize.</param>
    /// <param name="cancellationToken">Token that cancels the query without advancing durable progress.</param>
    /// <returns>An owned page. Empty terminal pages return the scan boundary with HasMore false.</returns>
    /// <remarks>
    /// Reads preserve original journal identifiers, nullable item associations, sequences, paths,
    /// and observation times. An ACK between pages may remove rows; new writes never extend this
    /// scan. Stop on RequiresFullRescan even if HasMore is true. No remote-provider code is invoked.
    /// A committed metadata row awaiting post-commit validation can produce an empty page with
    /// HasMore true. Its cursor does not advance until validation completes; retry the page later.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The scan is null.</exception>
    /// <exception cref="ArgumentException">The scan belongs to a different feed or runtime.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The cursor is outside the scan or the limit is invalid.</exception>
    /// <exception cref="NotSupportedException">The journal lacks the optional paging capability.</exception>
    /// <exception cref="CloudLocalChangeJournalException">An official local change cannot be decoded; its row remains pending.</exception>
    /// <exception cref="InvalidOperationException">The feed is not started or its worker failed.</exception>
    /// <exception cref="ObjectDisposedException">The feed has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The read was canceled.</exception>
    public async ValueTask<CloudLocalChangePage> ReadPageAsync(CloudLocalChangeScan scan, long afterSequence,
        int limit, CancellationToken cancellationToken = default)
    {
        EnsureStarted();
        ThrowIfFailed();
        ArgumentNullException.ThrowIfNull(scan);
        if (scan.StoreScope != _scanScope)
        {
            throw new ArgumentException("The scan belongs to another feed lifetime. Begin a new scan on this feed.", nameof(scan));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(afterSequence, scan.ThroughSequence);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 4096);
        await using ICloudStateTransaction transaction = await _stateStore.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        CloudOperationJournalPage journalPage = await RequirePaging(transaction)
            .ReadPageAsync(afterSequence, scan.ThroughSequence, limit, cancellationToken).ConfigureAwait(false);
        bool rescan = scan.RequiresFullRescan || HasUnpersistedLoss ||
            ScanIsInvalidated(scan) ||
            await RequiresScanReconciliationAsync(transaction, cancellationToken).ConfigureAwait(false);
        int validatedCount = rescan ? 0 : await ValidatedObservationPrefixLengthAsync(transaction, journalPage.Operations, cancellationToken).ConfigureAwait(false);
        bool pendingValidation = validatedCount < journalPage.Operations.Count;
        CloudLocalChange[] changes = rescan ? [] : journalPage.Operations.Take(validatedCount).Select(DecodeScannedChange).ToArray();
        long lastScanned = pendingValidation
            ? validatedCount == 0 ? afterSequence : journalPage.Operations[validatedCount - 1].Sequence
            : journalPage.LastScannedSequence;
        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfFailed();
        rescan |= HasUnpersistedLoss || ScanIsInvalidated(scan);
        if (rescan)
        {
            changes = [];
            RememberObservedRescan(scan.AcknowledgementGeneration);
        }

        return new CloudLocalChangePage(changes, rescan ? afterSequence : lastScanned,
            rescan ? journalPage.Operations.Count != 0 : pendingValidation || journalPage.HasMore, rescan);
    }

    private CloudLocalChange DecodeScannedChange(CloudOperationJournalEntry operation)
    {
        try
        {
            CloudLocalChange change = ToChange(operation);
            bool historicalPath = change.Kind == CloudLocalChangeKind.MetadataUpdate ||
                (change.ItemId is null && change.Kind is CloudLocalChangeKind.ContentUpdate or CloudLocalChangeKind.Create or CloudLocalChangeKind.Move);
            if (historicalPath)
            {
                // Historical observations can outlive the object at their path.
                // Reconciliation can leave a junction at that location.
                CloudItemPathResolver.ResolveLexically(_syncRootPath, change.RelativePath, allowRoot: false);
            }
            else
            {
                CloudItemPathResolver.Resolve(_syncRootPath, change.RelativePath, allowRoot: false);
            }
            if (change.PreviousRelativePath is not null)
            {
                if (historicalPath)
                {
                    CloudItemPathResolver.ResolveLexically(_syncRootPath, change.PreviousRelativePath, allowRoot: false);
                }
                else
                {
                    CloudItemPathResolver.Resolve(_syncRootPath, change.PreviousRelativePath, allowRoot: false);
                }
            }

            if ((change.Kind == CloudLocalChangeKind.Move) != (change.PreviousRelativePath is not null))
            {
                throw new InvalidOperationException("The local-change move paths are inconsistent.");
            }

            return change;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            throw new CloudLocalChangeJournalException(operation, exception);
        }
    }

    private static ICloudOperationJournalPaging RequirePaging(ICloudStateTransaction transaction) =>
        transaction.Operations as ICloudOperationJournalPaging ??
        throw new NotSupportedException("This state store does not implement ICloudOperationJournalPaging. Legacy batch reads remain available.");

    private bool HasUnpersistedLoss =>
        Volatile.Read(ref _lossGeneration) != Volatile.Read(ref _persistedLossGeneration);

    private bool ScanIsInvalidated(CloudLocalChangeScan scan) =>
        scan.LossGeneration != Volatile.Read(ref _lossGeneration) ||
        scan.AcknowledgementGeneration != Volatile.Read(ref _rescanAcknowledgementGeneration);

    private long SignalLoss()
    {
        // Record loss before waiting for the store gate. A page may otherwise dispatch a backlog
        // while the worker is still blocked from persisting the corresponding marker. Generations
        // also invalidate older scans after explicit rescan acknowledgement clears the marker.
        Volatile.Write(ref _rescanNoticeDelivered, 0);
        return Interlocked.Increment(ref _lossGeneration);
    }

    private async ValueTask<bool> RequiresScanReconciliationAsync(ICloudStateTransaction transaction,
        CancellationToken cancellationToken) =>
        (await ReadCheckpointAsync(transaction, cancellationToken).ConfigureAwait(false)).RequiresFullRescan ||
        await RequiresNamespaceReconciliationAsync(transaction, cancellationToken).ConfigureAwait(false) ||
        await RequiresMetadataReconciliationAsync(transaction, cancellationToken).ConfigureAwait(false);

    private static async ValueTask<bool> RequiresNamespaceReconciliationAsync(ICloudStateTransaction transaction,
        CancellationToken cancellationToken) =>
        (await transaction.Checkpoints.ListAsync(RemoteCreationIntent.ObservationsPrefix, cancellationToken)
            .ConfigureAwait(false)).Count != 0 ||
        (await transaction.Checkpoints.ListAsync(NamespaceObservationsPrefix, cancellationToken)
            .ConfigureAwait(false)).Count != 0 ||
        await HasPendingRemoteNamespaceRecoveryAsync(transaction, cancellationToken).ConfigureAwait(false);

    private static async ValueTask<bool> HasPendingRemoteNamespaceRecoveryAsync(ICloudStateTransaction transaction,
        CancellationToken cancellationToken) =>
        (await transaction.Checkpoints.ListAsync(RemoteCreationIntent.Prefix, cancellationToken)
            .ConfigureAwait(false)).Count != 0 ||
        (await transaction.Checkpoints.ListAsync(RemoteMoveIntent.Prefix, cancellationToken)
            .ConfigureAwait(false)).Count != 0 ||
        (await transaction.Checkpoints.ListAsync(RemoteMoveIntent.DirectoryPrefix, cancellationToken)
            .ConfigureAwait(false)).Count != 0 ||
        (await transaction.Checkpoints.ListAsync(RemoteDeleteIntent.Prefix, cancellationToken)
            .ConfigureAwait(false)).Count != 0;
}
