using System.Security.Cryptography;

namespace CfSharp.IntegrationTests;

public sealed partial class CloudContentConfirmationTests
{
    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(true, "truncate")]
    [InlineData(false, "truncate")]
    [InlineData(true, "extend")]
    [InlineData(false, "extend")]
    [InlineData(true, "same-length")]
    [InlineData(false, "same-length")]
    public async Task ReopenedSourceWritesRetainEveryNativeContentObservation(bool convert, string shape)
    {
        byte[] accepted = Enumerable.Repeat((byte)0x42, 65_537).ToArray();
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), hydrationContent: accepted);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));
        CancellationToken token = deadline.Token;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "fixture-source", "source-v1");
        CloudFile file = fixture.File;
        if (convert)
        {
            await File.WriteAllBytesAsync(file.FullPath, accepted, token);
            CloudItemSnapshot ordinary = await file.InspectAsync(token);
            CloudContentConfirmationResult result = await file.ConfirmUploadedContentAsync(new(ordinary.LocalBinding!, identity,
                accepted.Length, SHA256.HashData(accepted), CloudContentPreparation.ConvertRegularFile), token);
            Assert.Equal(CloudContentConfirmationOutcome.Confirmed, result.Outcome);
        }
        else
        {
            (await fixture.System.Root.CreatePlaceholdersAsync([
                CloudFilePlaceholderSpec.CreateBuilder(file.RelativePath, identity, accepted.Length).WithInSyncState(true).Build()],
                cancellationToken: token)).ThrowIfAnyFailed();
            Assert.Equal(accepted, await File.ReadAllBytesAsync(file.FullPath, token));
        }
        CloudItemSnapshot ready = await file.InspectAsync(token);
        Assert.Equal(CloudSynchronizationState.InSync, ready.SynchronizationState);
        CloudLocalFileBinding original = Assert.IsType<CloudLocalFileBinding>(ready.LocalBinding);
        await fixture.RestartAsync();
        SourceWriteWatcher watcher = new(fixture.Root);
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, watcher);
        await feed.StartAsync(token);
        file = fixture.File;
        Assert.Equal(original, (await file.InspectAsync(token)).LocalBinding);
        Assert.Empty(await AccessRowsAsync(factory!));
        byte[] changed;
        if (shape == "truncate")
        {
            changed = Enumerable.Repeat((byte)0x34, 74_013).ToArray();
            await File.WriteAllBytesAsync(file.FullPath, [31], token);
            await File.WriteAllBytesAsync(file.FullPath, changed, token);
        }
        else
        {
            changed = shape == "same-length" ? accepted.ToArray() : [.. accepted, 0x34];
            if (shape == "same-length") { changed[0] = 0x34; }
            await using var writer = new FileStream(file.FullPath, FileMode.Open, FileAccess.Write, FileShare.Read);
            writer.Position = shape == "same-length" ? 0 : accepted.Length;
            writer.WriteByte(0x34);
            await writer.FlushAsync(token);
        }
        await watcher.WriteObserved.Task.WaitAsync(token);
        if (shape != "same-length") { await watcher.SizeObserved.Task.WaitAsync(token); }
        await feed.DisposeAsync();
        CloudItemSnapshot after = await file.InspectAsync(token);
        Assert.Equal(changed, await File.ReadAllBytesAsync(file.FullPath, token));
        Assert.Equal(original, after.LocalBinding);
        Assert.Equal(identity.ItemId, after.ItemId);

        CloudOperationJournalEntry[] rows = (await AccessRowsAsync(factory!))
            .Where(row => row.Kind == CloudStateOperationKind.ContentUpdate).ToArray();
        Assert.Equal(watcher.ContentCount, rows.Length);
        Assert.All(rows, row => Assert.Equal(identity.ItemId, row.ItemId));
        Assert.Equal(rows.Length, rows.Select(row => row.OperationId).Distinct().Count());

        await fixture.RestartAsync();
        await using CloudLocalChangeFeed resumed = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await resumed.StartAsync(token);
        CloudLocalChangePage page = await resumed.ReadPageAsync(await resumed.BeginScanAsync(token), 0, 100, token);
        Assert.False(page.RequiresFullRescan);
        Assert.All(page.Changes, change => Assert.Equal(CloudLocalChangeAssociation.Bound, change.Association));
        Assert.Equal(rows.Select(row => (row.OperationId, row.Sequence, row.CreatedAt, row.ItemId)),
            page.Changes.Where(change => change.Kind == CloudLocalChangeKind.ContentUpdate)
                .Select(change => (change.OperationId, change.Sequence, change.ObservedAt, change.ItemId)));
        await resumed.AcknowledgeAsync(rows.Select(row => row.OperationId), token);
        await resumed.AcknowledgeAsync(rows.Select(row => row.OperationId), token);
        Assert.DoesNotContain(await AccessRowsAsync(factory!), row => row.Kind == CloudStateOperationKind.ContentUpdate);
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommittedConfirmationReturnsBeforeDelayedWatcherRearm(bool cancel)
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        using CancellationTokenSource requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        CloudFile file = fixture.File;
        byte[] bytes = "accepted"u8.ToArray();
        await File.WriteAllBytesAsync(file.FullPath, bytes, deadline.Token);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await file.InspectAsync(deadline.Token)).LocalBinding);
        CloudContentConfirmationRequest request = Proof(binding, bytes, CloudContentPreparation.ConvertRegularFile);
        TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SourceWriteWatcher watcher = new(fixture.Root, () =>
        {
            paused.TrySetResult();
            return resume.Task;
        });
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, watcher);
        await feed.StartAsync(deadline.Token);
        Task<CloudContentConfirmationResult> confirmation = file.ConfirmUploadedContentAsync(request, requestCancellation.Token).AsTask();
        try
        {
            await paused.Task.WaitAsync(deadline.Token);
            if (cancel) { requestCancellation.Cancel(); }
            CloudContentConfirmationResult result = await confirmation.WaitAsync(TimeSpan.FromSeconds(4), deadline.Token);
            Assert.Equal(CloudContentConfirmationOutcome.Confirmed, result.Outcome);
            Assert.True(result.NativeConfirmationVerified);
            Assert.True(result.DurableProjectionCommitted);
            Assert.False(watcher.Rearmed.Task.IsCompleted);
        }
        finally { resume.TrySetResult(); }

        await watcher.Rearmed.Task.WaitAsync(deadline.Token);
        await File.WriteAllBytesAsync(file.FullPath, new byte[74_013], deadline.Token);
        await watcher.SizeObserved.Task.WaitAsync(deadline.Token);
        await feed.DisposeAsync();
        Assert.Contains(await AccessRowsAsync(factory!), row =>
            row.Kind == CloudStateOperationKind.ContentUpdate && row.ItemId == request.AcceptedIdentity.ItemId);
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "commit")]
    [InlineData(false, "commit")]
    [InlineData(true, "dispose")]
    [InlineData(false, "dispose")]
    public async Task FirstTruncateAfterConversionWithActiveFeedRetainsTheFileBinding(bool confirmUpload, string? projectionFailure)
    {
        FaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        byte[] accepted = Enumerable.Repeat((byte)0x42, 65_537).ToArray();
        await File.WriteAllBytesAsync(file.FullPath, accepted, token);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await file.InspectAsync(token)).LocalBinding);
        CloudContentConfirmationRequest request = Proof(binding, accepted, CloudContentPreparation.ConvertRegularFile);
        CloudPlaceholderConversionOptions options = CloudPlaceholderConversionOptions.CreateBuilder().WithInSyncState().Build();
        SourceWriteWatcher watcher = new(fixture.Root);
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, watcher);
        // A failed commit leaves no item to own the conversion's attribute event.
        // Start before the retry in that case, and before the original commit otherwise.
        if (projectionFailure != "commit") { await feed.StartAsync(token); }
        if (projectionFailure is not null)
        {
            factory!.LimitFaultsToCurrentRequest();
            ProjectionFault fault = new();
            if (projectionFailure == "commit") { factory.NextCommitFault = fault; }
            else { factory.NextDisposeFault = fault; }
            if (confirmUpload)
            {
                CloudContentConfirmationResult pending = await file.ConfirmUploadedContentAsync(request, token);
                Assert.Equal(CloudContentConfirmationOutcome.NativeAppliedProjectionPending, pending.Outcome);
                Assert.Same(fault, pending.ProjectionError);
                Assert.Equal(projectionFailure == "dispose", pending.DurableProjectionCommitted);
            }
            else
            {
                CloudItemCoordinationException pending = await Assert.ThrowsAsync<CloudItemCoordinationException>(
                    () => file.ConvertToPlaceholderAsync(request.AcceptedIdentity, options, token).AsTask());
                Assert.Same(fault, pending.InnerException);
            }
            if (projectionFailure == "commit") { await feed.StartAsync(token); }
        }
        if (confirmUpload)
        {
            CloudContentConfirmationResult result = await file.ConfirmUploadedContentAsync(request, token);
            Assert.Equal(projectionFailure is null ? CloudContentConfirmationOutcome.Confirmed :
                CloudContentConfirmationOutcome.AlreadyConfirmed, result.Outcome);
            Assert.True(result.DurableProjectionCommitted);
        }
        else
        {
            CloudPlaceholderMutationResult result = await file.ConvertToPlaceholderAsync(request.AcceptedIdentity, options, token);
            if (projectionFailure is not null) { Assert.Null(result.OperationUsn); }
        }

        // Leave the original Size subscription idle until the first user write.
        byte[] changed = Enumerable.Repeat((byte)0x34, 74_013).ToArray();
        await File.WriteAllBytesAsync(file.FullPath, changed, token);
        await watcher.SizeObserved.Task.WaitAsync(token);
        await watcher.WriteObserved.Task.WaitAsync(token);
        await feed.DisposeAsync();
        Assert.Equal(binding, (await file.InspectAsync(token)).LocalBinding);
        Assert.Equal(changed, await File.ReadAllBytesAsync(file.FullPath, token));
        await using (ICloudStateTransaction transaction = await factory!.Store.BeginTransactionAsync(token))
        {
            CloudOperationJournalEntry[] rows = (await transaction.Operations.ListAsync(1000, token))
                .Where(row => row.Kind == CloudStateOperationKind.ContentUpdate).ToArray();
            Assert.Equal(watcher.ContentCount, rows.Length);
            Assert.All(rows, row => Assert.Equal(request.AcceptedIdentity.ItemId, row.ItemId));
        }

        await using CloudLocalChangeFeed resumed = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await resumed.StartAsync(token);
        Assert.False((await resumed.BeginScanAsync(token)).RequiresFullRescan);
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedTruncateCannotClaimAnExternalRenameOrItsReplacement(bool replace)
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        string path = file.FullPath;
        byte[] original = "original"u8.ToArray();
        await File.WriteAllBytesAsync(path, original, token);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await file.InspectAsync(token)).LocalBinding);
        CloudContentConfirmationRequest proof = Proof(binding, original, CloudContentPreparation.ConvertRegularFile);
        Assert.Equal(CloudContentConfirmationOutcome.Confirmed, (await file.ConfirmUploadedContentAsync(proof, token)).Outcome);
        await File.WriteAllBytesAsync(path, [31], token);
        LocalChangeSourceEvent delayed = await CaptureContentGrowthAsync(fixture.Root, file.RelativePath, path, 32, token);
        Assert.False(delayed.SizeChange!.Value.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder));
        Assert.Equal(binding, (await file.InspectAsync(token)).LocalBinding);

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        const string moved = "moved.bin";
        string destination = Path.Combine(fixture.Root, moved);
        File.Move(path, destination);
        await source.EmitAsync(new(LocalChangeSourceAction.RenamedOldName, file.RelativePath));
        await source.EmitAsync(new(LocalChangeSourceAction.RenamedNewName, moved));
        if (replace)
        {
            await File.WriteAllBytesAsync(path, [31, 32], token);
            await source.EmitAsync(new(LocalChangeSourceAction.Created, file.RelativePath));
        }
        await WaitForAccessRowsAsync(factory!, rows => rows.Count == (replace ? 2 : 1));
        CloudLocalChangeRescan stale = feed.BeginFullRescan();
        await source.EmitAsync(delayed);
        await WaitForAccessRowsAsync(factory!, rows => rows.Any(row => row.Kind == CloudStateOperationKind.ContentUpdate));
        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(stale, token).AsTask());
        CloudOperationJournalEntry unresolved = Assert.Single(await AccessRowsAsync(factory!),
            row => row.Kind == CloudStateOperationKind.ContentUpdate);
        Assert.Null(unresolved.ItemId);
        DateTimeOffset retry = DateTimeOffset.UtcNow.AddMinutes(-1);
        await using (ICloudStateTransaction transaction = await factory!.Store!.BeginTransactionAsync(token))
        {
            await transaction.Operations.UpdateAsync(new(unresolved.OperationId, unresolved.Kind, null,
                unresolved.Payload.Span, unresolved.CreatedAt, 3, retry, unresolved.Sequence), token);
            await transaction.CommitAsync(token);
        }

        CloudLocalChangeRescan boundary = feed.BeginFullRescan();
        await source.EmitAsync(await CaptureContentGrowthAsync(fixture.Root, moved, destination, 33, token));
        await WaitForAccessRowsAsync(factory, rows => rows.Any(row => row.Sequence > unresolved.Sequence));
        await feed.AcknowledgeFullRescanAsync(boundary, token);
        await feed.DisposeAsync();
        await fixture.RestartAsync();
        await using CloudLocalChangeFeed resumed = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await resumed.StartAsync(token);
        CloudLocalChangePage page = await resumed.ReadPageAsync(await resumed.BeginScanAsync(token), 0, 10, token);
        Assert.False(page.RequiresFullRescan);
        CloudLocalChange retained = Assert.Single(page.Changes, change => change.OperationId == unresolved.OperationId);
        Assert.Equal(CloudLocalChangeAssociation.Unresolved, retained.Association);
        Assert.Equal((unresolved.Sequence, unresolved.CreatedAt, file.RelativePath),
            (retained.Sequence, retained.ObservedAt, retained.RelativePath));
        CloudOperationJournalEntry row = Assert.Single(await AccessRowsAsync(factory), entry => entry.OperationId == unresolved.OperationId);
        Assert.Equal(unresolved.Payload.ToArray(), row.Payload.ToArray());
        Assert.Equal((3, retry), (row.AttemptCount, row.RetryAfter));
        CloudLocalChange newer = Assert.Single(page.Changes, change => change.Sequence > unresolved.Sequence);
        Assert.Equal((moved, proof.AcceptedIdentity.ItemId), (newer.RelativePath, newer.ItemId));
        await resumed.AcknowledgeAsync([retained.OperationId], token);
        Assert.Contains(await AccessRowsAsync(factory), entry => entry.OperationId == newer.OperationId);
        Assert.Equal(new byte[] { 31, 32, 33 }, await File.ReadAllBytesAsync(destination, token));
        if (replace) { Assert.Equal(new byte[] { 31, 32 }, await File.ReadAllBytesAsync(path, token)); }
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedSizeCannotCrossARebindingOfTheSameNativeFile(bool restoreOriginalRemoteId)
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        byte[] original = "original"u8.ToArray();
        await File.WriteAllBytesAsync(file.FullPath, original, token);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await file.InspectAsync(token)).LocalBinding);
        CloudContentConfirmationRequest first = Proof(binding, original, CloudContentPreparation.ConvertRegularFile);
        Assert.Equal(CloudContentConfirmationOutcome.Confirmed, (await file.ConfirmUploadedContentAsync(first, token)).Outcome);
        if (restoreOriginalRemoteId)
        {
            // Keep the item, revision and file ID fixed. Only the remote owner changes
            // while Windows produces the observations that will be delivered later.
            CloudPlaceholderIdentity interim = new(first.AcceptedIdentity.ItemId, "interim-owner", first.AcceptedIdentity.RemoteRevision);
            CloudPlaceholderMutationResult updated = await file.UpdatePlaceholderAsync(
                CloudPlaceholderPatch.CreateBuilder().WithIdentity(interim).Build(), token);
            Assert.True(updated.DurableStateUpdated);
            Assert.Equal(binding, updated.Snapshot.LocalBinding);
            Assert.Equal(interim.RemoteId, updated.Snapshot.RemoteId);
        }
        await File.WriteAllBytesAsync(file.FullPath, [31], token);
        LocalChangeSourceEvent delayed = await CaptureContentGrowthAsync(fixture.Root, file.RelativePath, file.FullPath, 32, token);
        Assert.False(delayed.SizeChange!.Value.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder));
        LocalChangeSourceEvent delayedAttribute = await ToggleHiddenAsync();
        File.SetAttributes(file.FullPath, File.GetAttributes(file.FullPath) & ~FileAttributes.Hidden);

        byte[] accepted = [31, 32];
        CloudPlaceholderIdentity second = restoreOriginalRemoteId
            ? first.AcceptedIdentity : new(Guid.NewGuid(), "second-source", "r1");
        CloudContentConfirmationResult result = await file.ConfirmUploadedContentAsync(new(binding, second, accepted.Length,
            SHA256.HashData(accepted), CloudContentPreparation.ConvertRegularFile), token);
        Assert.Equal(CloudContentConfirmationOutcome.Confirmed, result.Outcome);
        await fixture.RestartAsync();
        file = fixture.File;
        await File.WriteAllBytesAsync(file.FullPath, [31], token);
        LocalChangeSourceEvent current = await CaptureContentGrowthAsync(fixture.Root, file.RelativePath, file.FullPath, 32, token);
        LocalChangeSourceEvent currentAttribute = await ToggleHiddenAsync();
        Assert.Equal(delayed.SizeChange.Value.Identity, current.SizeChange!.Value.Identity);
        Assert.Equal(binding, (await file.InspectAsync(token)).LocalBinding);
        Assert.Equal(accepted, await File.ReadAllBytesAsync(file.FullPath, token));

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        await source.EmitAsync(delayed);
        await source.EmitAsync(delayedAttribute);
        // Model a clock rollback between the original notice and the second projection.
        await source.EmitAsync(delayed with { SizeChange = delayed.SizeChange.Value with { ChangeTime = DateTime.UtcNow.AddHours(1).ToFileTimeUtc() } });
        await source.EmitAsync(current);
        await source.EmitAsync(currentAttribute);
        await WaitForAccessRowsAsync(factory!, rows => rows.Count == 5);
        CloudOperationJournalEntry[] rows = (await AccessRowsAsync(factory!)).OrderBy(row => row.Sequence).ToArray();
        Assert.All(rows.Take(3), row => Assert.Null(row.ItemId));
        Assert.All(rows.Skip(3), row => Assert.Equal(second.ItemId, row.ItemId));
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        Assert.Equal(rows.Select(row => row.OperationId), page.Changes.Select(change => change.OperationId));
        Assert.All(page.Changes.Take(3), change => Assert.Equal(CloudLocalChangeAssociation.Unresolved, change.Association));
        Assert.All(page.Changes.Skip(3), change => Assert.Equal(CloudLocalChangeAssociation.Bound, change.Association));

        Task<LocalChangeSourceEvent> ToggleHiddenAsync() =>
            CaptureNativeModificationAsync(fixture.Root, file.RelativePath, () =>
            {
                File.SetAttributes(file.FullPath, File.GetAttributes(file.FullPath) ^ FileAttributes.Hidden);
                return Task.CompletedTask;
            }, token, LocalChangeSourceAction.AttributesModified);
    }

    [Trait("Category", "AccessJournal")]
    [Fact]
    public async Task DelayedOrdinaryAttributeCannotClaimAReboundPlaceholder()
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        byte[] bytes = [31];
        await File.WriteAllBytesAsync(file.FullPath, bytes, token);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await file.InspectAsync(token)).LocalBinding);
        CloudContentConfirmationRequest first = Proof(binding, bytes, CloudContentPreparation.ConvertRegularFile);
        Assert.Equal(CloudContentConfirmationOutcome.Confirmed, (await file.ConfirmUploadedContentAsync(first, token)).Outcome);
        await File.WriteAllBytesAsync(file.FullPath, bytes, token);
        LocalChangeSourceEvent delayed = await CaptureNativeModificationAsync(fixture.Root, file.RelativePath, () =>
        {
            File.SetAttributes(file.FullPath, File.GetAttributes(file.FullPath) | FileAttributes.Hidden);
            return Task.CompletedTask;
        }, token, LocalChangeSourceAction.AttributesModified);
        Assert.False(delayed.AttributeChange!.Value.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder));
        CloudPlaceholderIdentity second = new(Guid.NewGuid(), "other-source", "r1");
        CloudContentConfirmationResult result = await file.ConfirmUploadedContentAsync(new(binding, second, bytes.Length,
            SHA256.HashData(bytes), CloudContentPreparation.ConvertRegularFile), token);
        Assert.Equal(CloudContentConfirmationOutcome.Confirmed, result.Outcome);
        await fixture.RestartAsync();
        CloudItemSnapshot snapshot = await fixture.File.InspectAsync(token);
        Assert.Equal(binding, snapshot.LocalBinding);
        Assert.Equal(second.ItemId, snapshot.ItemId);
        Assert.True(snapshot.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder));

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        await source.EmitAsync(delayed);
        await WaitForAccessRowsAsync(factory!, rows => rows.Count == 1);
        CloudOperationJournalEntry row = Assert.Single(await AccessRowsAsync(factory!));
        Assert.Equal(CloudStateOperationKind.MetadataUpdate, row.Kind);
        Assert.Null(row.ItemId);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
    }

    [Trait("Category", "AccessJournal")]
    [Fact]
    public async Task MatchedCreationRetryKeepsTheOriginalFileBindingBoundary()
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "pause-creation-retry"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "retry-source", "r1");
        CloudFilePlaceholderSpec spec = CloudFilePlaceholderSpec.CreateBuilder(file.RelativePath, identity, 0)
            .WithInSyncState(true).Build();
        (await fixture.System.Root.CreatePlaceholdersAsync([spec], cancellationToken: token)).ThrowIfAnyFailed();
        CloudStateCheckpoint original = await ReadProofAsync();
        factory!.PauseNextTransaction();
        Task<CloudPlaceholderBatchResult> retry = fixture.System.Root.CreatePlaceholdersAsync([spec], cancellationToken: token).AsTask();
        LocalChangeSourceEvent size;
        try
        {
            await factory.TransactionPaused.Task.WaitAsync(token);
            await File.WriteAllBytesAsync(file.FullPath, [31], token);
            size = await CaptureContentGrowthAsync(fixture.Root, file.RelativePath, file.FullPath, 32, token);
        }
        finally { factory.ResumeTransaction.TrySetResult(); }
        (await retry.WaitAsync(token)).ThrowIfAnyFailed();
        CloudStateCheckpoint retained = await ReadProofAsync();
        Assert.Equal(original.UpdatedAt, retained.UpdatedAt);
        Assert.Equal(original.Value.ToArray(), retained.Value.ToArray());

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        await source.EmitAsync(size);
        CloudOperationJournalEntry entry = await WaitForSingleMetadataJournalEntryAsync(factory.Store!, token);
        Assert.Equal(identity.ItemId, entry.ItemId);
        Assert.False((await feed.BeginScanAsync(token)).RequiresFullRescan);

        async Task<CloudStateCheckpoint> ReadProofAsync()
        {
            await using ICloudStateTransaction transaction = await factory!.Store!.BeginTransactionAsync(token);
            return Assert.IsType<CloudStateCheckpoint>(
                await transaction.Checkpoints.GetAsync(CloudFileProvenance.Name(identity.ItemId), token));
        }
    }

    private sealed class SourceWriteWatcher(string root, Func<Task>? beforeRearm = null) : ILocalChangeSource
    {
        private readonly WindowsLocalChangeSource _source = new(root, 4096);
        private int _contentCount;
        internal int ContentCount => Volatile.Read(ref _contentCount);
        internal TaskCompletionSource WriteObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SizeObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Rearmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(Func<LocalChangeSourceEvent, ValueTask> eventHandler, CancellationToken cancellationToken) =>
            _source.StartAsync(change =>
            {
                ValueTask delivery = eventHandler(change);
                if (change.Action is LocalChangeSourceAction.Modified or LocalChangeSourceAction.SizeModified)
                {
                    Interlocked.Increment(ref _contentCount);
                    if (change.SizeChange is { } size)
                    {
                        if (size.Length > 65_537) { SizeObserved.TrySetResult(); }
                    }
                    else { WriteObserved.TrySetResult(); }
                }
                return delivery;
            }, cancellationToken);

        public async ValueTask<bool> AdvanceReadWindowsAsync()
        {
            if (beforeRearm is not null) { await beforeRearm(); }
            bool advanced = await _source.AdvanceReadWindowsAsync();
            Rearmed.TrySetResult();
            return advanced;
        }

        public ValueTask DisposeAsync() => _source.DisposeAsync();
    }
}
