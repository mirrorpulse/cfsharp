namespace CfSharp.IntegrationTests;

public sealed partial class CloudContentConfirmationTests
{
    private const string OriginalSizePath = "original.bin";
    private const string PreparedDirectoryMoveSource = "original-directory";
    private const string PreparedDirectoryMoveTarget = "remote-directory";
    private const string DirectoryMoveOutcomeBatchId = "directory-move-outcome";
    private const string FileMoveOutcomeBatchId = "file-move-outcome";

    [Trait("Category", "AccessJournal")]
    [Fact]
    public async Task CleanHydrationSizeDuringPreparedRemoteMoveDoesNotRequireRescan()
    {
        byte[] bytes = "read-only bytes"u8.ToArray();
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "file-move-prepared"),
            hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "move-hydrated", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(file.RelativePath, identity, bytes.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file.FullPath, token));
        Assert.True(fixture.Provider.Fetches > 0);
        CloudItemSnapshot hydrated = await file.InspectAsync(token);
        Assert.Equal(CloudSynchronizationState.InSync, hydrated.SynchronizationState);
        LocalChangeSourceEvent size = SizeFromPlaceholderSnapshot(file, hydrated);

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        const string target = "remote.bin";
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.File, target, identity.ItemId, previousRemoteRevision: identity.RemoteRevision,
            previousRelativePath: file.RelativePath);
        factory!.Armed = true;
        Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(
            new("move-hydrated", new byte[] { 7 }, [change], new byte[] { 8 }), cancellationToken: token).AsTask();
        try
        {
            await factory.OutcomePaused.Task.WaitAsync(token);
            Assert.True(File.Exists(file.FullPath));
            Assert.False(File.Exists(Path.Combine(fixture.Root, target)));
            const string fence = "hydration-fence";
            Directory.CreateDirectory(Path.Combine(fixture.Root, fence));
            await source.EmitAsync(size);
            // This shares the Size event's input channel and cannot commit before it is processed.
            await source.EmitAsync(new(LocalChangeSourceAction.Created, fence));
            while (true)
            {
                await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
                {
                    if (await read.Items.GetByRelativePathAsync(fence, token) is not null) { break; }
                }
                await Task.Delay(20, token);
            }
        }
        finally { factory.ResumeOutcome.TrySetResult(); }

        CloudRemoteApplyResult completed = await apply;
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(completed.Entries).Status);
        Assert.Equal(new byte[] { 8 }, completed.SafeCursor.ToArray());
        Assert.False(File.Exists(file.FullPath));
        CloudFile moved = fixture.System.GetFile(target);
        Assert.Equal(hydrated.LocalBinding, (await moved.InspectAsync(token)).LocalBinding);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(moved.FullPath, token));
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        Assert.False(page.RequiresFullRescan);
        Assert.Equal(CloudLocalChangeKind.Create, Assert.Single(page.Changes).Kind);
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PreparedRemoteMoveConflictsWithNewUnboundSizeObservation(bool resolveInline, bool observeTarget)
    {
        byte[] bytes = "original bytes"u8.ToArray();
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "file-move-prepared"),
            hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        const string target = "remote.bin";
        string observedPath = observeTarget ? target : file.RelativePath;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "move-observed", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(file.RelativePath, identity, bytes.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        await file.SetInSyncAsync(false, cancellationToken: token);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file.FullPath, token));
        CloudItemSnapshot hydrated = await file.InspectAsync(token);
        Assert.Equal(CloudSynchronizationState.NotInSync, hydrated.SynchronizationState);
        LocalChangeSourceEvent delayedSize = observeTarget
            ? await CaptureRemovedFileSizeObservationAsync(fixture.Root, target, token)
            : SizeFromPlaceholderSnapshot(file, hydrated);
        await file.SetInSyncAsync(true, cancellationToken: token);
        Assert.Equal(CloudSynchronizationState.InSync, (await file.InspectAsync(token)).SynchronizationState);

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.File, target, identity.ItemId, previousRemoteRevision: identity.RemoteRevision,
            previousRelativePath: file.RelativePath);
        CloudRemoteApplyOptions options = CloudRemoteApplyOptions.Default with
        {
            ConflictResolver = resolveInline ? new KeepRemoteMoveResolver() : null,
        };
        factory!.Armed = true;
        Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(
            new("move-observed", new byte[] { 7 }, [change], new byte[] { 8 }), options, token).AsTask();
        CloudOperationJournalEntry unbound;
        try
        {
            await factory.OutcomePaused.Task.WaitAsync(token);
            Assert.False(Path.Exists(Path.Combine(fixture.Root, target)));
            await source.EmitAsync(delayedSize);
            await WaitForMetadataRescanMarkerAsync(factory.Store!, token);
            await using ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token);
            Assert.Single(await read.Checkpoints.ListAsync(RemoteMoveIntent.Prefix, token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(observedPath), token));
            if (observeTarget)
            {
                Assert.Null(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(file.RelativePath), token));
                Assert.Null(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(identity.ItemId), token));
            }
            else
            {
                Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(identity.ItemId), token));
            }
            unbound = Assert.Single(await read.Operations.ListAsync(10, token));
            Assert.Equal(CloudStateOperationKind.ContentUpdate, unbound.Kind);
            Assert.Null(unbound.ItemId);
        }
        finally { factory.ResumeOutcome.TrySetResult(); }

        CloudRemoteApplyResult completed = await apply;
        CloudRemoteApplyEntryResult blocked = Assert.Single(completed.Entries);
        Assert.False(Path.Exists(Path.Combine(fixture.Root, target)), $"Rename reached the protected target. {blocked.Error}");
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, blocked.Status);
        Assert.Equal(CloudRemoteConflictReason.Metadata, blocked.Conflict!.Reason);
        Assert.False(completed.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, completed.SafeCursor.ToArray());
        Guid conflictId = Assert.Single(completed.ConflictIds);
        CloudItemSnapshot original = await file.InspectAsync(token);
        Assert.Equal(hydrated.LocalBinding, original.LocalBinding);
        Assert.Equal(identity.Encode(), original.PlaceholderIdentity.ToArray());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file.FullPath, token));
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteMoveIntent.Prefix, token));
            CloudItemState owner = Assert.IsType<CloudItemState>(await read.Items.GetByItemIdAsync(identity.ItemId, token));
            Assert.Equal((file.RelativePath, identity.RemoteRevision), (owner.RelativePath, owner.RemoteRevision));
        }
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChange retained = Assert.Single((await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal((unbound.OperationId, unbound.Sequence, observedPath, (Guid?)null),
            (retained.OperationId, retained.Sequence, retained.RelativePath, retained.ItemId));
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, true, true)]
    public async Task KeepRemoteAfterPreparedMoveConflictRejectsReplacementSource(bool directory, bool legacy, bool dismiss, bool waitForDismissal)
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path,
            directory ? "directory-move-prepared" : "file-move-prepared"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        CancellationToken token = deadline.Token;
        string original = directory ? PreparedDirectoryMoveSource : fixture.File.RelativePath;
        string target = directory ? PreparedDirectoryMoveTarget : "remote.bin";
        string sourcePath = Path.Combine(fixture.Root, original);
        string targetPath = Path.Combine(fixture.Root, target);
        string relocated = Path.Combine(fixture.Root, "relocated");
        string keptReplacement = Path.Combine(fixture.Root, "replacement-kept");
        CloudItemKind kind = directory ? CloudItemKind.Directory : CloudItemKind.File;
        CloudItem SourceItem() => directory ? fixture.System.GetDirectory(original) : fixture.File;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "move-conflict-source", "revision-1");
        CloudPlaceholderSpec spec = directory
            ? CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build()
            : CloudFilePlaceholderSpec.CreateBuilder(original, identity, 0).WithInSyncState(true).Build();
        (await fixture.System.Root.CreatePlaceholdersAsync([spec], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding originalBinding = Assert.IsType<CloudLocalFileBinding>((await SourceItem().InspectAsync(token)).LocalBinding);
        LocalChangeSourceEvent delayedSize = await CaptureRemovedFileSizeObservationAsync(fixture.Root, target, token);
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2", kind,
            target, identity.ItemId, previousRemoteRevision: identity.RemoteRevision, previousRelativePath: original);
        CloudRemoteChangeBatch batch = new("move-conflict-source", new byte[] { 7 }, [change], new byte[] { 8 });
        Guid conflictId;
        CloudOperationJournalEntry observation;
        ControlledMetadataSource source = new();
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source))
        {
            await feed.StartAsync(token);
            factory!.Armed = true;
            Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token).AsTask();
            try
            {
                await factory.OutcomePaused.Task.WaitAsync(token);
                await source.EmitAsync(delayedSize);
                observation = await WaitForSingleMetadataJournalEntryAsync(factory.Store!, token);
            }
            finally { factory.ResumeOutcome.TrySetResult(); }
            CloudRemoteApplyResult conflicted = await apply;
            Assert.Equal(CloudRemoteConflictReason.Metadata, Assert.Single(conflicted.Entries).Conflict!.Reason);
            Assert.Equal(new byte[] { 8 }, conflicted.SafeCursor.ToArray());
            conflictId = Assert.Single(conflicted.ConflictIds);
            await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        }

        if (directory) { Directory.Move(sourcePath, relocated); }
        else { File.Move(sourcePath, relocated); }
        CloudPlaceholderNativeBatchResult copy = CloudPlaceholderPlatform.CreatePlaceholders(fixture.Root, [spec], stopOnFirstFailure: true);
        Assert.Equal(0, copy.HResult);
        Assert.Equal(0, Assert.Single(copy.Entries).HResult);
        CloudItemSnapshot replacement = await SourceItem().InspectAsync(token);
        Assert.NotEqual(originalBinding, replacement.LocalBinding);
        Assert.Equal(identity.Encode(), replacement.PlaceholderIdentity.ToArray());
        await fixture.RestartAsync();

        CloudRemoteConflictResolution keepRemote = new(CloudRemoteConflictDecision.KeepRemote);
        string conflictEvidence = directory ? RemoteMoveIntent.DirectoryConflictName(conflictId) : RemoteMoveIntent.FileConflictName(conflictId);
        if (legacy)
        {
            await using (ICloudStateTransaction write = await factory!.Store!.BeginTransactionAsync(token))
            {
                await write.Checkpoints.RemoveAsync(conflictEvidence, token);
                await write.CommitAsync(token);
            }

            CloudRemoteApplyEntryResult unresolved = await fixture.System.ResolveRemoteConflictAsync(conflictId, keepRemote, token);
            Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, unresolved.Status);
            Assert.False(Path.Exists(targetPath));
            Assert.Equal(replacement.LocalBinding, (await SourceItem().InspectAsync(token)).LocalBinding);
            Assert.Equal(CloudRemoteConflictDismissalStatus.Dismissed, await fixture.System.DismissRemoteConflictAsync(conflictId, token));
            return;
        }

        Exception? refusal = await Record.ExceptionAsync(async () => await fixture.System.ResolveRemoteConflictAsync(conflictId, keepRemote, token));
        Assert.False(Path.Exists(targetPath), "KeepRemote moved a replacement at the original source.");
        Assert.NotNull(refusal);
        Assert.Equal(replacement.LocalBinding, (await SourceItem().InspectAsync(token)).LocalBinding);
        Assert.True(Path.Exists(relocated));
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
            Assert.NotNull(await read.Checkpoints.GetAsync(conflictEvidence, token));
            Assert.Null(await read.Checkpoints.GetAsync(RemoteMoveIntent.FileResolutionName(conflictId), token));
            Assert.NotNull(await read.Operations.GetAsync(observation.OperationId, token));
        }

        if (directory)
        {
            Directory.Move(sourcePath, keptReplacement);
            Directory.Move(relocated, sourcePath);
        }
        else
        {
            File.Move(sourcePath, keptReplacement);
            File.Move(relocated, sourcePath);
            await using FileStream writer = new(sourcePath, FileMode.Open, FileAccess.Write, FileShare.Read);
            await writer.WriteAsync(new byte[] { 42 }, token);
        }

        if (!directory)
        {
            await using (ICloudStateTransaction write = await factory.Store!.BeginTransactionAsync(token))
            {
                // A later content observation can refresh the official timestamp while
                // leaving the original owner and its acknowledged revision unchanged.
                CloudItemState owner = Assert.IsType<CloudItemState>(await write.Items.GetByItemIdAsync(identity.ItemId, token));
                await write.Items.UpsertAsync(new(owner.ItemId, owner.RemoteId, owner.RelativePath, owner.Kind,
                    owner.RemoteRevision, owner.LocalFileId, owner.IsTombstone, owner.UpdatedAt.AddSeconds(1)), token);
                await write.CommitAsync(token);
            }
            await using CloudLocalChangeFeed? waitingFeed = waitForDismissal
                ? fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource())
                : null;
            Task<CloudLocalChangeBatch>? waiting = null;
            if (waitingFeed is not null)
            {
                await waitingFeed.StartAsync(token);
                await waitingFeed.AcknowledgeAsync([observation.OperationId], token);
                Assert.False((await waitingFeed.BeginScanAsync(token)).RequiresFullRescan);
                waiting = waitingFeed.ReadBatchAsync(token).AsTask();
                Assert.False(waiting.IsCompleted);
            }

            factory.FailFileMoveConflictRemoval = conflictId;
            IOException interrupted = await Assert.ThrowsAsync<IOException>(() =>
                fixture.System.ResolveRemoteConflictAsync(conflictId, keepRemote, token).AsTask());
            Assert.Equal("Injected file move conflict outcome failure.", interrupted.Message);
            Assert.Equal(originalBinding, (await fixture.System.GetFile(target).InspectAsync(token)).LocalBinding);
            if (waiting is not null)
            {
                Assert.False(waiting.IsCompleted);
                Assert.Equal(CloudRemoteConflictDismissalStatus.Dismissed, await fixture.System.DismissRemoteConflictAsync(conflictId, token));
                CloudLocalChangeBatch notice = await waiting.WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.True(notice.RequiresFullRescan);
                Assert.Empty(notice.Changes);
            }
            await fixture.RestartAsync();
        }

        if (dismiss)
        {
            if (!waitForDismissal)
            {
                Assert.Equal(CloudRemoteConflictDismissalStatus.Dismissed, await fixture.System.DismissRemoteConflictAsync(conflictId, token));
            }
            await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
            {
                Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(original), token));
                Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(target), token));
            }
            await using CloudLocalChangeFeed recovered = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
            await recovered.StartAsync(token);
            Assert.True((await recovered.BeginScanAsync(token)).RequiresFullRescan);
            await recovered.AcknowledgeFullRescanAsync(recovered.BeginFullRescan(), token);
            Assert.False((await recovered.BeginScanAsync(token)).RequiresFullRescan);
        }
        else
        {
            CloudRemoteApplyEntryResult resolved = await fixture.System.ResolveRemoteConflictAsync(conflictId, keepRemote, token);
            Assert.Equal(CloudRemoteApplyEntryStatus.Applied, resolved.Status);
        }
        CloudItem moved = directory ? fixture.System.GetDirectory(target) : fixture.System.GetFile(target);
        Assert.Equal(originalBinding, (await moved.InspectAsync(token)).LocalBinding);
        if (!directory) { Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(targetPath, token)); }
        Assert.True(Path.Exists(keptReplacement));
        await using ICloudStateTransaction verify = await factory.Store!.BeginTransactionAsync(token);
        Assert.Null(await verify.Conflicts.GetAsync(conflictId, token));
        Assert.Null(await verify.Checkpoints.GetAsync(conflictEvidence, token));
        Assert.Null(await verify.Checkpoints.GetAsync(RemoteMoveIntent.FileResolutionName(conflictId), token));
        Assert.Equal(!waitForDismissal, await verify.Operations.GetAsync(observation.OperationId, token) is not null);
    }

    private sealed class KeepRemoteMoveResolver(Action<CloudRemoteConflict>? beforeDecision = null) : ICloudRemoteConflictResolver
    {
        public ValueTask<CloudRemoteConflictResolution> ResolveAsync(CloudRemoteConflict conflict, CancellationToken cancellationToken)
        {
            beforeDecision?.Invoke(conflict);
            return ValueTask.FromResult(new CloudRemoteConflictResolution(CloudRemoteConflictDecision.KeepRemote));
        }
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedRemoteDirectoryMoveConflictsWithNewUnboundSizeObservation(bool prepareReplacement)
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "directory-move-prepared"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string original = PreparedDirectoryMoveSource;
        const string target = PreparedDirectoryMoveTarget;
        string targetPath = Path.Combine(fixture.Root, target);
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "directory-move-observed", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudDirectory originalDirectory = fixture.System.GetDirectory(original);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await originalDirectory.InspectAsync(token)).LocalBinding);
        LocalChangeSourceEvent delayedSize = await CaptureRemovedFileSizeObservationAsync(fixture.Root, target, token);

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.Directory, target, identity.ItemId, previousRemoteRevision: identity.RemoteRevision,
            previousRelativePath: original);
        factory!.Armed = true;
        Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(
            new("directory-move-observed", new byte[] { 7 }, [change], new byte[] { 8 }), cancellationToken: token).AsTask();
        CloudOperationJournalEntry unbound;
        try
        {
            await factory.OutcomePaused.Task.WaitAsync(token);
            Assert.True(Directory.Exists(originalDirectory.FullPath));
            Assert.False(Path.Exists(targetPath));
            await source.EmitAsync(delayedSize);
            unbound = await WaitForSingleMetadataJournalEntryAsync(factory.Store!, token);
            Assert.Equal(CloudStateOperationKind.ContentUpdate, unbound.Kind);
            Assert.Null(unbound.ItemId);
            await using ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token);
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(target), token));
            Assert.Null(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(original), token));
            Assert.Null(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(identity.ItemId), token));
        }
        finally { factory.ResumeOutcome.TrySetResult(); }

        CloudRemoteApplyResult completed = await apply;
        CloudRemoteApplyEntryResult blocked = Assert.Single(completed.Entries);
        Assert.False(Path.Exists(targetPath), $"The protected target was populated. Remote result: {blocked.Status}.");
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, blocked.Status);
        Assert.Equal(CloudRemoteConflictReason.Metadata, blocked.Conflict!.Reason);
        Assert.False(completed.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, completed.SafeCursor.ToArray());
        Guid conflictId = Assert.Single(completed.ConflictIds);
        CloudItemSnapshot retained = await originalDirectory.InspectAsync(token);
        Assert.Equal(binding, retained.LocalBinding);
        Assert.Equal(identity.Encode(), retained.PlaceholderIdentity.ToArray());
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
            Assert.Null(await read.Items.GetByRelativePathAsync(target, token));
            Assert.Empty(await read.EchoSuppressions.ListActiveAsync(DateTimeOffset.UtcNow, token));
            CloudItemState owner = Assert.IsType<CloudItemState>(await read.Items.GetByItemIdAsync(identity.ItemId, token));
            Assert.Equal((original, identity.RemoteRevision), (owner.RelativePath, owner.RemoteRevision));
        }

        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChange observation = Assert.Single((await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal((unbound.OperationId, unbound.Sequence, target, (Guid?)null),
            (observation.OperationId, observation.Sequence, observation.RelativePath, observation.ItemId));

        string intentName = CloudDirectoryMoveEvidence.IntentName(original, target);
        string conflictEvidence = RemoteMoveIntent.DirectoryConflictName(conflictId);
        CloudDirectoryMoveProof originalProof;
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            CloudStateCheckpoint saved = Assert.IsType<CloudStateCheckpoint>(await read.Checkpoints.GetAsync(conflictEvidence, token));
            originalProof = RemoteDirectoryMoveIntent.Decode(saved.Value.Span).Proof;
            Assert.Equal(originalProof.Encode(), (await read.Checkpoints.GetAsync(intentName, token))?.Value.ToArray());
        }

        await originalDirectory.MoveToAsync(fixture.System.Root, "relocated", cancellationToken: token);
        CloudPlaceholderIdentity replacementIdentity = new(Guid.NewGuid(), "replacement-directory", "replacement-revision");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudDirectoryPlaceholderSpec.CreateBuilder(original, replacementIdentity).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudDirectoryMoveProof? replacementProof = prepareReplacement
            ? await originalDirectory.PrepareMoveAsync(fixture.System.Root, target, token)
            : null;

        Assert.Equal(CloudRemoteConflictDismissalStatus.Dismissed, await fixture.System.DismissRemoteConflictAsync(conflictId, token));
        Assert.Equal(CloudRemoteConflictDismissalStatus.AlreadyDismissed, await fixture.System.DismissRemoteConflictAsync(conflictId, token));
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Null(await read.Conflicts.GetAsync(conflictId, token));
            Assert.Null(await read.Checkpoints.GetAsync(conflictEvidence, token));
            Assert.NotNull(await read.Checkpoints.GetAsync(CloudDirectoryMoveEvidence.ProofName(originalProof.ProofId), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(CloudDirectoryMoveEvidence.MembersName(originalProof.ProofId), token));
            Assert.Equal(replacementProof?.Encode(), (await read.Checkpoints.GetAsync(intentName, token))?.Value.ToArray());
        }

        Directory.Move(originalDirectory.FullPath, targetPath);
        await source.EmitAsync(new(LocalChangeSourceAction.RenamedOldName, original));
        await source.EmitAsync(new(LocalChangeSourceAction.RenamedNewName, target));
        CloudLocalChange? move = null;
        while (move is null)
        {
            CloudLocalChangeScan scan = await feed.BeginScanAsync(token);
            Assert.False(scan.RequiresFullRescan);
            CloudLocalChangePage page = await feed.ReadPageAsync(scan, 0, 10, token);
            move = page.Changes.SingleOrDefault(change => change.Kind == CloudLocalChangeKind.Move);
            if (move is null)
            {
                await Task.Delay(20, token);
            }
        }

        Assert.Equal((replacementIdentity.ItemId, original, target, true),
            (move.ItemId, move.PreviousRelativePath, move.RelativePath, move.IsDirectory));
        Assert.True(move.Sequence > observation.Sequence);
        await using ICloudStateTransaction final = await factory.Store!.BeginTransactionAsync(token);
        Assert.Equal("relocated", (await final.Items.GetByItemIdAsync(identity.ItemId, token))?.RelativePath);
        Assert.Equal(replacementIdentity.ItemId, (await final.Items.GetByRelativePathAsync(target, token))?.ItemId);
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedRemoteDirectoryMoveDoesNotRenameReplacementSource(bool? retainNewerIndex)
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "directory-move-prepared"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string original = PreparedDirectoryMoveSource;
        const string target = PreparedDirectoryMoveTarget;
        const string relocated = "locally-relocated";
        string sourcePath = Path.Combine(fixture.Root, original);
        string targetPath = Path.Combine(fixture.Root, target);
        string relocatedPath = Path.Combine(fixture.Root, relocated);
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "directory-move-source", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>(
            (await fixture.System.GetDirectory(original).InspectAsync(token)).LocalBinding);
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.Directory, target, identity.ItemId, previousRemoteRevision: identity.RemoteRevision,
            previousRelativePath: original);
        CloudRemoteChangeBatch batch = new("directory-move-replacement", new byte[] { 7 }, [change], new byte[] { 8 });
        factory!.Armed = true;
        Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token).AsTask();
        const string marker = "local-marker.txt";
        const string contents = "replacement directory content";
        try
        {
            await factory.OutcomePaused.Task.WaitAsync(token);
            factory.PauseNextTransaction();
            factory.ResumeOutcome.TrySetResult();
            await factory.TransactionPaused.Task.WaitAsync(token);
            // The preparation has closed its source handle and the final state check is pending.
            Directory.Move(sourcePath, relocatedPath);
            Directory.CreateDirectory(sourcePath);
            await File.WriteAllTextAsync(Path.Combine(sourcePath, marker), contents, token);
        }
        finally
        {
            factory.ResumeOutcome.TrySetResult();
            factory.ResumeTransaction.TrySetResult();
        }

        CloudRemoteApplyResult failed = await apply;
        Assert.False(Path.Exists(targetPath));
        Assert.Equal(contents, await File.ReadAllTextAsync(Path.Combine(sourcePath, marker), token));
        Assert.Equal(CloudRemoteApplyEntryStatus.Failed, Assert.Single(failed.Entries).Status);
        Assert.True(failed.RequiresRetry);
        Assert.Equal(new byte[] { 7 }, failed.SafeCursor.ToArray());
        Assert.Empty(failed.ConflictIds);
        CloudItemSnapshot retained = await fixture.System.GetDirectory(relocated).InspectAsync(token);
        Assert.Equal(binding, retained.LocalBinding);
        Assert.Equal(identity.Encode(), retained.PlaceholderIdentity.ToArray());
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Empty(await read.EchoSuppressions.ListActiveAsync(DateTimeOffset.UtcNow, token));
            Assert.Null(await read.Items.GetByRelativePathAsync(target, token));
            CloudItemState owner = Assert.IsType<CloudItemState>(await read.Items.GetByItemIdAsync(identity.ItemId, token));
            Assert.Equal((original, identity.RemoteRevision), (owner.RelativePath, owner.RemoteRevision));
        }

        string ordinaryReplacement = Path.Combine(fixture.Root, "ordinary-replacement-kept");
        Directory.Move(sourcePath, ordinaryReplacement);
        CloudPlaceholderNativeBatchResult copy = CloudPlaceholderPlatform.CreatePlaceholders(fixture.Root,
            [CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build()], stopOnFirstFailure: true);
        Assert.Equal(0, copy.HResult);
        Assert.Equal(0, Assert.Single(copy.Entries).HResult);
        await File.WriteAllTextAsync(Path.Combine(sourcePath, marker), contents, token);
        CloudDirectory replacement = fixture.System.GetDirectory(original);
        await replacement.SetInSyncAsync(true, cancellationToken: token);
        CloudItemSnapshot replacementSnapshot = await replacement.InspectAsync(token);
        Assert.NotEqual(binding, replacementSnapshot.LocalBinding);
        Assert.Equal(identity.Encode(), replacementSnapshot.PlaceholderIdentity.ToArray());
        Assert.Equal(CloudSynchronizationState.InSync, replacementSnapshot.SynchronizationState);
        // The public path-pair index can now point at a newer preparation for these same paths.
        CloudDirectoryMoveProof? unrelated = null;
        if (retainNewerIndex != false)
        {
            unrelated = await replacement.PrepareMoveAsync(fixture.System.Root, target, token);
            Assert.Equal(replacementSnapshot.LocalBinding, unrelated.ExpectedBinding);
        }

        await fixture.RestartAsync();
        CloudRemoteApplyResult mismatched = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.False(Path.Exists(targetPath), $"Replay moved a replacement with the original cloud identity: {Assert.Single(mismatched.Entries).Status}.");
        Assert.Equal(CloudRemoteApplyEntryStatus.Failed, Assert.Single(mismatched.Entries).Status);
        Assert.True(mismatched.RequiresRetry);
        Assert.Equal(new byte[] { 7 }, mismatched.SafeCursor.ToArray());
        Assert.Equal(replacementSnapshot.LocalBinding, (await fixture.System.GetDirectory(original).InspectAsync(token)).LocalBinding);
        Assert.Equal(binding, (await fixture.System.GetDirectory(relocated).InspectAsync(token)).LocalBinding);
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            CloudStateCheckpoint originalPreparation = Assert.IsType<CloudStateCheckpoint>(
                await read.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryName(batch.BatchId, 0), token));
            Assert.Equal(binding, RemoteDirectoryMoveIntent.Decode(originalPreparation.Value.Span).Proof.ExpectedBinding);
        }

        if (retainNewerIndex.HasValue)
        {
            ControlledMetadataSource notifications = new();
            await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, notifications);
            await feed.StartAsync(token);
            const string local = "offline-local.txt";
            await File.WriteAllTextAsync(Path.Combine(fixture.Root, local), "local journal content", token);
            await notifications.EmitAsync(new(LocalChangeSourceAction.Created, local));
            CloudOperationJournalEntry observation = await WaitForSingleMetadataJournalEntryAsync(factory.Store!, token);
            CloudLocalChangeRescan stale = feed.BeginFullRescan();
            await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(stale, token).AsTask());
            CloudRemoteChangeBatch wrongBatch = new(batch.BatchId, batch.InitialCursor, [change], new byte[] { 9 });
            await Assert.ThrowsAsync<ArgumentException>(() => fixture.System.ReconcileRemoteDirectoryMoveAsync(wrongBatch, 0, token).AsTask());

            CloudRemoteApplyResult closed = await fixture.System.ReconcileRemoteDirectoryMoveAsync(batch, 0, token);
            CloudRemoteApplyEntryResult entry = Assert.Single(closed.Entries);
            Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, entry.Status);
            Assert.Equal(CloudRemoteConflictReason.RemoteDirectoryMoveReconciliationRequired, entry.Conflict!.Reason);
            Assert.Equal(new byte[] { 8 }, closed.SafeCursor.ToArray());
            Assert.False(closed.RequiresRetry);
            Guid conflictId = Assert.Single(closed.ConflictIds);
            Assert.NotNull(await fixture.System.GetRemoteConflictAsync(conflictId, token));
            CloudRemoteApplyResult repeated = await fixture.System.ReconcileRemoteDirectoryMoveAsync(batch, 0, token);
            Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied, Assert.Single(repeated.Entries).Status);
            Assert.Empty(repeated.ConflictIds);
            CloudRemoteApplyEntryResult resolution = await fixture.System.ResolveRemoteConflictAsync(conflictId,
                new(CloudRemoteConflictDecision.KeepRemote), token);
            Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, resolution.Status);
            Assert.False(Path.Exists(targetPath));
            Assert.Equal(replacementSnapshot.LocalBinding, (await fixture.System.GetDirectory(original).InspectAsync(token)).LocalBinding);
            Assert.Equal(binding, (await fixture.System.GetDirectory(relocated).InspectAsync(token)).LocalBinding);
            Assert.Equal(contents, await File.ReadAllTextAsync(Path.Combine(sourcePath, marker), token));
            Assert.Equal(contents, await File.ReadAllTextAsync(Path.Combine(ordinaryReplacement, marker), token));
            await using (ICloudStateTransaction verify = await factory.Store!.BeginTransactionAsync(token))
            {
                Assert.Null(await verify.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryName(batch.BatchId, 0), token));
                string indexName = CloudDirectoryMoveEvidence.IntentName(original, target);
                Assert.Equal(unrelated?.Encode(), (await verify.Checkpoints.GetAsync(indexName, token))?.Value.ToArray());
                Assert.Equal(original, (await verify.Items.GetByItemIdAsync(identity.ItemId, token))?.RelativePath);
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(stale, token).AsTask());
            await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
            CloudLocalChange delivered = Assert.Single((await feed.ReadBatchAsync(token)).Changes);
            Assert.Equal((observation.OperationId, observation.Sequence, local), (delivered.OperationId, delivered.Sequence, delivered.RelativePath));
            return;
        }

        string replacementPath = Path.Combine(fixture.Root, "placeholder-replacement-kept");
        Directory.Move(sourcePath, replacementPath);
        Directory.Move(relocatedPath, sourcePath);
        CloudDirectory restored = fixture.System.GetDirectory(original);
        Assert.Equal(binding, (await restored.InspectAsync(token)).LocalBinding);
        // Restore the original sync state after the two external renames.
        await restored.SetInSyncAsync(true, cancellationToken: token);
        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(replay.Entries).Status);
        Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
        Assert.Equal(binding, (await fixture.System.GetDirectory(target).InspectAsync(token)).LocalBinding);
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Null(await read.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryName(batch.BatchId, 0), token));
        }
        Assert.Equal(contents, await File.ReadAllTextAsync(Path.Combine(replacementPath, marker), token));
        Assert.Equal(contents, await File.ReadAllTextAsync(Path.Combine(ordinaryReplacement, marker), token));
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PreparedRemoteFileMoveReplayRecordsConflictAfterLocalWrite(bool caseOnly, bool sameLength)
    {
        byte[] bytes = "original bytes"u8.ToArray();
        byte[] edited = sameLength ? "modified bytes"u8.ToArray() : [.. bytes, (byte)42];
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "file-move-prepared"),
            hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        string original = file.RelativePath;
        string target = caseOnly ? original.ToUpperInvariant() : "remote.bin";
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "file-move-written", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(original, identity, bytes.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file.FullPath, token));
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await file.InspectAsync(token)).LocalBinding);
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.File, target, identity.ItemId, previousRemoteRevision: identity.RemoteRevision,
            previousRelativePath: original);
        CloudRemoteChangeBatch batch = new("file-move-written", new byte[] { 7 }, [change], new byte[] { 8 });

        ControlledMetadataSource source = new();
        IReadOnlyList<CloudOperationJournalEntry> observations;
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source))
        {
            await feed.StartAsync(token);
            using CancellationTokenSource interrupted = CancellationTokenSource.CreateLinkedTokenSource(token);
            factory!.Armed = true;
            Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: interrupted.Token).AsTask();
            try
            {
                await factory.OutcomePaused.Task.WaitAsync(token);
                LocalChangeSourceEvent notification = sameLength
                    ? await CaptureNativeModificationAsync(fixture.Root, original, async () =>
                    {
                        await using FileStream writer = new(file.FullPath, FileMode.Open, FileAccess.Write, FileShare.Read);
                        await writer.WriteAsync(edited, token);
                    }, token)
                    : await CaptureContentGrowthAsync(fixture.Root, original, file.FullPath, 42, token);
                Assert.Equal(sameLength ? LocalChangeSourceAction.Modified : LocalChangeSourceAction.SizeModified, notification.Action);
                await source.EmitAsync(notification);
                await WaitForMetadataRescanMarkerAsync(factory.Store!, token);
                await using ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token);
                Assert.Empty(await read.Checkpoints.ListAsync(RemoteMetadataIntent.FileTimeObservationName(original), token));
                Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(original), token));
                Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(identity.ItemId), token));
                observations = await read.Operations.ListAsync(10, token);
            }
            finally
            {
                interrupted.Cancel();
                factory.ResumeOutcome.TrySetResult();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await apply);
            Assert.Equal(CloudSynchronizationState.NotInSync, (await file.InspectAsync(token)).SynchronizationState);
        }

        await fixture.RestartAsync();
        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.DoesNotContain(Directory.EnumerateFiles(fixture.Root), path => Path.GetFileName(path) == target);
        CloudRemoteApplyEntryResult outcome = Assert.Single(replay.Entries);
        Assert.True(outcome.Status == CloudRemoteApplyEntryStatus.Conflict, $"Replay returned {outcome.Status}. {outcome.Error}");
        Assert.Equal(CloudRemoteConflictReason.Metadata, outcome.Conflict!.Reason);
        Assert.False(replay.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
        CloudItemSnapshot retained = await fixture.File.InspectAsync(token);
        Assert.Equal(binding, retained.LocalBinding);
        Assert.Equal(identity.Encode(), retained.PlaceholderIdentity.ToArray());
        Assert.Equal(edited, await File.ReadAllBytesAsync(fixture.File.FullPath, token));
        CloudOperationJournalEntry observation = Assert.Single(observations);
        Assert.Equal(CloudStateOperationKind.ContentUpdate, observation.Kind);
        Assert.Null(observation.ItemId);
        await using (ICloudStateTransaction transaction = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await transaction.Conflicts.GetAsync(Assert.Single(replay.ConflictIds), token));
            Assert.Empty(await transaction.Checkpoints.ListAsync(RemoteMoveIntent.Prefix, token));
        }

        await using CloudLocalChangeFeed recovered = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await recovered.StartAsync(token);
        Assert.True((await recovered.BeginScanAsync(token)).RequiresFullRescan);
        await recovered.AcknowledgeFullRescanAsync(recovered.BeginFullRescan(), token);
        CloudLocalChangePage page = await recovered.ReadPageAsync(await recovered.BeginScanAsync(token), 0, 10, token);
        Assert.False(page.RequiresFullRescan);
        CloudLocalChange journal = Assert.Single(page.Changes);
        Assert.Equal((observation.OperationId, observation.Sequence, original, (Guid?)null),
            (journal.OperationId, journal.Sequence, journal.RelativePath, journal.ItemId));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task DirectoryMoveReplayPreservesALaterAcknowledgedRevision(bool specifyPreviousRevision, bool legacy, bool beforeRevision)
    {
        MetadataFaultFactory? factory = null;
        string boundary = beforeRevision ? "directory-move-revision-before" : "directory-move-outcome-before";
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, boundary));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string original = PreparedDirectoryMoveSource;
        const string target = PreparedDirectoryMoveTarget;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "directory-with-ack", "r1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding? binding = (await fixture.System.GetDirectory(original).InspectAsync(token)).LocalBinding;
        Assert.NotNull(binding);
        Guid operationId = Guid.NewGuid();
        await using (ICloudStateTransaction seed = await factory!.Store!.BeginTransactionAsync(token))
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await seed.Operations.EnqueueAsync(new(operationId, CloudStateOperationKind.MetadataUpdate, identity.ItemId,
                new LocalChangePayload(original, null, true, now).Encode(), now), token);
            await seed.CommitAsync(token);
        }

        CloudRemoteChange move = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "r2", CloudItemKind.Directory, target,
            identity.ItemId, previousRemoteRevision: specifyPreviousRevision ? identity.RemoteRevision : null, previousRelativePath: original);
        CloudRemoteChangeBatch batch = new(DirectoryMoveOutcomeBatchId, new byte[] { 7 }, [move], new byte[] { 8 });
        CloudRemoteApplyOptions force = CloudRemoteApplyOptions.Default with { PreserveUnsynchronizedLocalContent = false };
        string intentName = RemoteMoveIntent.DirectoryName(batch.BatchId, 0);
        string revisionName;
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource()))
        {
            await feed.StartAsync(token);
            Assert.Equal(operationId, Assert.Single((await feed.ReadBatchAsync(token)).Changes).OperationId);
            factory.Armed = true;
            if (beforeRevision)
            {
                CloudRemoteApplyResult interrupted = await fixture.System.ApplyRemoteChangesAsync(batch, force, token);
                Assert.True(interrupted.RequiresRetry);
                Assert.Contains(boundary, Assert.IsType<IOException>(Assert.Single(interrupted.Entries).Error).Message, StringComparison.Ordinal);
            }
            else
            {
                await Assert.ThrowsAsync<IOException>(() => fixture.System.ApplyRemoteChangesAsync(batch, force, token).AsTask());
            }
            await using (ICloudStateTransaction read = await factory.Store.BeginTransactionAsync(token))
            {
                CloudItemState projected = Assert.IsType<CloudItemState>(await read.Items.GetByItemIdAsync(identity.ItemId, token));
                Assert.Equal((target, beforeRevision ? "r1" : "r2"), (projected.RelativePath, projected.RemoteRevision));
                Assert.Equal(batch.InitialCursor.ToArray(), (await read.RemoteBatches.GetAsync(batch.BatchId, token))!.Cursor.ToArray());
                CloudStateCheckpoint preparation = Assert.IsType<CloudStateCheckpoint>(await read.Checkpoints.GetAsync(intentName, token));
                revisionName = RemoteDirectoryMoveRevision.Name(RemoteDirectoryMoveIntent.Decode(preparation.Value.Span).Proof.ProofId);
                Assert.Equal(!beforeRevision, RemoteDirectoryMoveRevision.IsSettled(await read.Checkpoints.GetAsync(revisionName, token)));
            }
            await feed.AcknowledgeAsync([new CloudLocalChangeAcknowledgement(operationId, "r3")], token);
        }
        if (legacy)
        {
            await using ICloudStateTransaction write = await factory.Store!.BeginTransactionAsync(token);
            await write.Checkpoints.RemoveAsync(revisionName, token);
            await write.CommitAsync(token);
        }

        await fixture.RestartAsync();
        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, force, token);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(replay.Entries).Status);
        Assert.Equal(batch.FinalCursor.ToArray(), replay.SafeCursor.ToArray());
        Assert.Empty(replay.ConflictIds);
        Assert.False(Path.Exists(Path.Combine(fixture.Root, original)));
        Assert.Equal(binding, (await fixture.System.GetDirectory(target).InspectAsync(token)).LocalBinding);
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            CloudItemState owner = Assert.IsType<CloudItemState>(await read.Items.GetByItemIdAsync(identity.ItemId, token));
            Assert.Equal((target, "r3"), (owner.RelativePath, owner.RemoteRevision));
            Assert.Null(await read.Operations.GetAsync(operationId, token));
            Assert.Null(await read.Checkpoints.GetAsync(intentName, token));
            Assert.Null(await read.Checkpoints.GetAsync(revisionName, token));
        }

        CloudRemoteChange update = new("update", CloudRemoteChangeKind.DirectoryUpsert, identity.RemoteId, "r4", CloudItemKind.Directory,
            target, identity.ItemId, previousRemoteRevision: "r3", metadata: CloudPlaceholderMetadata.CreateDirectoryBuilder().Build());
        CloudRemoteApplyResult next = await fixture.System.ApplyRemoteChangesAsync(
            new("after-directory-move-ack", batch.FinalCursor, [update], new byte[] { 9 }), force, token);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(next.Entries).Status);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task PreparedDirectoryMoveSettlesLostTargetParentOnlyWhileSourceRemains(bool replaceParent, bool originalWasMoved,
        bool replaceWithFile)
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "directory-move-prepared"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string source = PreparedDirectoryMoveSource;
        const string parent = "original-parent";
        string target = Path.Combine(parent, PreparedDirectoryMoveTarget);
        string parentPath = Path.Combine(fixture.Root, parent);
        string sourcePath = Path.Combine(fixture.Root, source);
        string targetPath = Path.Combine(fixture.Root, target);
        string movedParent = Path.Combine(fixture.Root, "moved-parent");
        Directory.CreateDirectory(parentPath);
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "lost-move-parent", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudDirectoryPlaceholderSpec.CreateBuilder(source, identity).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await fixture.System.GetDirectory(source).InspectAsync(token)).LocalBinding);
        CloudRemoteChange move = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.Directory, target, identity.ItemId, previousRelativePath: source);
        CloudRemoteChangeBatch batch = new("lost-move-parent", new byte[] { 7 }, [move], new byte[] { 8 });
        await InterruptPreparedMoveAsync(fixture, factory!, batch, token);
        if (originalWasMoved)
        {
            Directory.Move(sourcePath, targetPath);
            Directory.Move(parentPath, movedParent);
        }
        else { Directory.Delete(parentPath); }

        string marker = replaceWithFile ? parentPath : Path.Combine(parentPath, "unrelated.bin");
        if (replaceParent)
        {
            if (!replaceWithFile) { Directory.CreateDirectory(parentPath); }
            await File.WriteAllBytesAsync(marker, [42], token);
        }
        await fixture.RestartAsync();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await feed.StartAsync(token);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token).AsTask());
        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.False(Path.Exists(targetPath));
        if (replaceParent) { Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(marker, token)); }
        if (originalWasMoved)
        {
            Assert.True(replay.RequiresRetry);
            Assert.Equal(new byte[] { 7 }, replay.SafeCursor.ToArray());
            Assert.Empty(replay.ConflictIds);
            Assert.True(Directory.Exists(Path.Combine(movedParent, PreparedDirectoryMoveTarget)));
            return;
        }

        CloudRemoteApplyEntryResult outcome = Assert.Single(replay.Entries);
        Assert.True(outcome.Status == CloudRemoteApplyEntryStatus.Conflict, $"Replay returned {outcome.Status}. {outcome.Error}");
        Assert.Equal(CloudRemoteConflictReason.PathCollision, outcome.Conflict!.Reason);
        Assert.False(replay.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
        Guid conflictId = Assert.Single(replay.ConflictIds);
        Assert.Equal(binding, (await fixture.System.GetDirectory(source).InspectAsync(token)).LocalBinding);
        await using (ICloudStateTransaction read = await factory!.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryConflictName(conflictId), token));
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteMoveIntent.DirectoryPrefix, token));
        }
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        Assert.False((await feed.BeginScanAsync(token)).RequiresFullRescan);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PreparedRemoteDirectoryMoveRejectsReplacementTargetParent(bool resolveConflict, bool legacyPreparation)
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "directory-move-prepared"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string target = PreparedDirectoryMoveTarget;
        const string source = PreparedDirectoryMoveSource;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "directory-move-parent", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudDirectoryPlaceholderSpec.CreateBuilder(source, identity).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        string parent = Path.Combine(fixture.Root, "parent");
        string displaced = Path.Combine(fixture.Root, "displaced-parent");
        Directory.CreateDirectory(parent);
        string nested = Path.Combine("parent", target);
        string targetPath = Path.Combine(fixture.Root, nested);
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.Directory, nested, identity.ItemId, previousRelativePath: source);
        CloudRemoteChangeBatch batch = new("directory-move-parent", new byte[] { 7 }, [change], new byte[] { 8 });
        await InterruptPreparedMoveAsync(fixture, factory!, batch, token);
        Guid? conflictId = null;
        CloudRemoteConflictResolution keepRemote = new(CloudRemoteConflictDecision.KeepRemote);
        if (resolveConflict)
        {
            LocalChangeSourceEvent size = await CaptureRemovedFileSizeObservationAsync(fixture.Root, nested, token);
            ControlledMetadataSource notifications = new();
            await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, notifications);
            await feed.StartAsync(token);
            await notifications.EmitAsync(size);
            await WaitForSingleMetadataJournalEntryAsync(factory!.Store!, token);
            CloudRemoteApplyResult blocked = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
            Assert.Equal(CloudRemoteConflictReason.Metadata, Assert.Single(blocked.Entries).Conflict?.Reason);
            conflictId = Assert.Single(blocked.ConflictIds);
        }
        if (legacyPreparation)
        {
            await using ICloudStateTransaction write = await factory!.Store!.BeginTransactionAsync(token);
            string name = RemoteMoveIntent.DirectoryName(batch.BatchId, 0);
            CloudStateCheckpoint saved = Assert.IsType<CloudStateCheckpoint>(await write.Checkpoints.GetAsync(name, token));
            RemoteDirectoryMoveIntent legacy = RemoteDirectoryMoveIntent.Decode(saved.Value.Span) with { TargetParent = null };
            await write.Checkpoints.UpsertAsync(new(name, legacy.Encode(), saved.UpdatedAt), token);
            await write.CommitAsync(token);
        }
        Directory.Move(parent, displaced);
        Directory.CreateDirectory(parent);
        await fixture.RestartAsync();

        if (conflictId is Guid id)
        {
            CloudRemoteApplyEntryResult refused = await fixture.System.ResolveRemoteConflictAsync(id, keepRemote, token);
            Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, refused.Status);
        }
        else
        {
            CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
            if (legacyPreparation)
            {
                Assert.Equal(CloudRemoteConflictReason.DirectoryMoveRecoveryUnavailable, Assert.Single(replay.Entries).Conflict?.Reason);
                Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
                Assert.True(Directory.Exists(Path.Combine(fixture.Root, source)));
                Assert.False(Path.Exists(targetPath));
                Assert.Equal(CloudRemoteConflictDismissalStatus.Dismissed,
                    await fixture.System.DismissRemoteConflictAsync(Assert.Single(replay.ConflictIds), token));
                return;
            }
            Assert.Equal(CloudRemoteConflictReason.PathCollision, Assert.Single(replay.Entries).Conflict?.Reason);
            Assert.False(replay.RequiresRetry);
            Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
            conflictId = Assert.Single(replay.ConflictIds);
        }
        Assert.True(Directory.Exists(Path.Combine(fixture.Root, source)));
        Assert.False(Path.Exists(targetPath));
        Assert.False(Path.Exists(Path.Combine(displaced, target)));
        Directory.Delete(parent);
        Directory.Move(displaced, parent);
        CloudRemoteApplyEntryResult resolved = await fixture.System.ResolveRemoteConflictAsync(conflictId!.Value, keepRemote, token);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, resolved.Status);
        Assert.True(Directory.Exists(targetPath));
    }

    [Fact]
    public async Task PreparedRemoteDirectoryMoveSettlesTrackedRenameIntoTarget()
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "directory-move-prepared"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string source = PreparedDirectoryMoveSource;
        const string target = PreparedDirectoryMoveTarget;
        const string local = "local.bin";
        string targetPath = Path.Combine(fixture.Root, target);
        string localPath = Path.Combine(fixture.Root, local);
        byte[] content = [19, 42];
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "directory-move-local-rename", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudDirectoryPlaceholderSpec.CreateBuilder(source, identity).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding sourceBinding = Assert.IsType<CloudLocalFileBinding>(
            (await fixture.System.GetDirectory(source).InspectAsync(token)).LocalBinding);
        CloudRemoteChange move = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.Directory, target, identity.ItemId, previousRelativePath: source);
        CloudRemoteChangeBatch batch = new("directory-move-local-rename", new byte[] { 7 }, [move], new byte[] { 8 });

        ControlledMetadataSource notifications = new();
        CloudOperationJournalEntry observation;
        Guid localItemId;
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, notifications))
        {
            await feed.StartAsync(token);
            await File.WriteAllBytesAsync(localPath, content, token);
            await notifications.EmitAsync(new(LocalChangeSourceAction.Created, local));
            CloudOperationJournalEntry creation = await WaitForSingleMetadataJournalEntryAsync(factory!.Store!, token);
            localItemId = Assert.IsType<Guid>(creation.ItemId);
            await feed.AcknowledgeAsync([creation.OperationId], token);

            await InterruptPreparedMoveAsync(fixture, factory!, batch, token);
            File.Move(localPath, targetPath);
            await notifications.EmitAsync(new(LocalChangeSourceAction.RenamedOldName, local));
            await notifications.EmitAsync(new(LocalChangeSourceAction.RenamedNewName, target));
            observation = await WaitForSingleMetadataJournalEntryAsync(factory.Store!, token);
            Assert.Equal((CloudStateOperationKind.Move, (Guid?)localItemId), (observation.Kind, observation.ItemId));
        }

        await fixture.RestartAsync();
        await using CloudLocalChangeFeed reopened = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await reopened.StartAsync(token);
        Assert.True((await reopened.BeginScanAsync(token)).RequiresFullRescan);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.AcknowledgeFullRescanAsync(reopened.BeginFullRescan(), token).AsTask());
        await using (ICloudStateTransaction read = await factory!.Store!.BeginTransactionAsync(token))
        {
            Assert.Equal(localItemId, (await read.Items.GetByRelativePathAsync(target, token))?.ItemId);
        }

        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        CloudRemoteApplyEntryResult outcome = Assert.Single(replay.Entries);
        Assert.True(outcome.Status == CloudRemoteApplyEntryStatus.Conflict, $"Replay returned {outcome.Status}. {outcome.Error}");
        Assert.Equal(CloudRemoteConflictReason.PathCollision, outcome.Conflict!.Reason);
        Assert.False(replay.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
        Assert.Equal(sourceBinding, (await fixture.System.GetDirectory(source).InspectAsync(token)).LocalBinding);
        Assert.Equal(content, await File.ReadAllBytesAsync(targetPath, token));
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Guid conflictId = Assert.Single(replay.ConflictIds);
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryConflictName(conflictId), token));
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteMoveIntent.DirectoryPrefix, token));
            Assert.Equal(localItemId, (await read.Items.GetByRelativePathAsync(target, token))?.ItemId);
        }

        await reopened.AcknowledgeFullRescanAsync(reopened.BeginFullRescan(), token);
        CloudLocalChange retained = Assert.Single((await reopened.ReadPageAsync(await reopened.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal((observation.OperationId, observation.Sequence, CloudLocalChangeKind.Move, local, target, (Guid?)localItemId),
            (retained.OperationId, retained.Sequence, retained.Kind, retained.PreviousRelativePath, retained.RelativePath, retained.ItemId));
    }

    [Fact]
    public async Task PreparedRemoteDirectoryMoveBlocksRescanAcknowledgementUntilReplay()
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "directory-move-prepared"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string original = PreparedDirectoryMoveSource;
        const string target = PreparedDirectoryMoveTarget;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "directory-move-rescan", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.Directory, target, identity.ItemId, previousRelativePath: original);
        CloudRemoteChangeBatch batch = new("directory-move-rescan", new byte[] { 7 }, [change], new byte[] { 8 });
        LocalChangeSourceEvent delayedSize = await CaptureRemovedFileSizeObservationAsync(fixture.Root, target, token);
        ControlledMetadataSource source = new();
        CloudOperationJournalEntry observation;
        bool preparationRequiresRescan;
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source))
        {
            await feed.StartAsync(token);
            CloudLocalChangeScan earlier = await feed.BeginScanAsync(token);
            Assert.False(earlier.RequiresFullRescan);
            await InterruptPreparedMoveAsync(fixture, factory!, batch, token);
            CloudLocalChangeScan pending = await feed.BeginScanAsync(token);
            CloudLocalChangePage page = await feed.ReadPageAsync(earlier, 0, 10, token);
            preparationRequiresRescan = pending.RequiresFullRescan && page.RequiresFullRescan;
            await source.EmitAsync(delayedSize);
            observation = await WaitForSingleMetadataJournalEntryAsync(factory!.Store!, token);
            Assert.Null(observation.ItemId);
        }

        await fixture.RestartAsync();
        await using CloudLocalChangeFeed reopened = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await reopened.StartAsync(token);
        InvalidOperationException pendingMove = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.AcknowledgeFullRescanAsync(reopened.BeginFullRescan(), token).AsTask());
        Assert.Contains("Replay pending remote", pendingMove.Message, StringComparison.Ordinal);
        Assert.True(preparationRequiresRescan);
        await using (ICloudStateTransaction read = await factory!.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(target), token));
        }

        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.Equal(CloudRemoteConflictReason.Metadata, Assert.Single(replay.Entries).Conflict?.Reason);
        Assert.False(replay.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
        Assert.Single(replay.ConflictIds);
        Assert.True(Directory.Exists(Path.Combine(fixture.Root, original)));
        Assert.False(Path.Exists(Path.Combine(fixture.Root, target)));
        await reopened.AcknowledgeFullRescanAsync(reopened.BeginFullRescan(), token);
        CloudLocalChange retained = Assert.Single((await reopened.ReadPageAsync(await reopened.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal((observation.OperationId, observation.Sequence, target, (Guid?)null),
            (retained.OperationId, retained.Sequence, retained.RelativePath, retained.ItemId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedRemoteMoveWakesWaitingReadersAfterCommitThrows(bool directory)
    {
        string boundary = directory ? "directory-move-preparation-after" : "file-move-preparation-after";
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, boundary));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string original = PreparedDirectoryMoveSource;
        const string target = PreparedDirectoryMoveTarget;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "move-reader", "revision-1");
        CloudPlaceholderSpec spec = directory
            ? CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build()
            : CloudFilePlaceholderSpec.CreateBuilder(original, identity, 0).WithInSyncState(true).Build();
        (await fixture.System.Root.CreatePlaceholdersAsync([spec], cancellationToken: token)).ThrowIfAnyFailed();
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            directory ? CloudItemKind.Directory : CloudItemKind.File, target, identity.ItemId, previousRelativePath: original);
        CloudRemoteChangeBatch batch = new("move-reader", new byte[] { 7 }, [change], new byte[] { 8 });
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await feed.StartAsync(token);
        Assert.False((await feed.BeginScanAsync(token)).RequiresFullRescan);

        // Both readers must have taken empty snapshots before the preparation commits.
        factory!.PauseNextTransactionRollback(count: 2);
        Task<CloudLocalChangeBatch>[] waiting = [feed.ReadBatchAsync(token).AsTask(), feed.ReadBatchAsync(token).AsTask()];
        try { await factory.TransactionPaused.Task.WaitAsync(token); }
        finally { factory.ResumeTransaction.TrySetResult(); }
        Assert.All(waiting, reader => Assert.False(reader.IsCompleted));

        factory.Armed = true;
        CloudRemoteApplyResult failed = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.True(failed.RequiresRetry);
        Assert.Contains(boundary, Assert.IsType<IOException>(Assert.Single(failed.Entries).Error).Message, StringComparison.Ordinal);
        Assert.Equal(batch.InitialCursor.ToArray(), failed.SafeCursor.ToArray());
        Assert.True(Path.Exists(Path.Combine(fixture.Root, original)));
        Assert.False(Path.Exists(Path.Combine(fixture.Root, target)));
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);

        CloudLocalChangeBatch[] notices = await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.All(notices, notice =>
        {
            Assert.True(notice.RequiresFullRescan);
            Assert.Empty(notice.Changes);
        });
        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(replay.Entries).Status);
        Assert.Equal(batch.FinalCursor.ToArray(), replay.SafeCursor.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileMoveOutcomePreservesALaterAcknowledgedRevision(bool restart)
    {
        string boundary = restart ? "file-move-outcome-before" : "move-projection-paused-after";
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, boundary));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string original = PreparedDirectoryMoveSource;
        const string target = PreparedDirectoryMoveTarget;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "file-with-ack", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(original, identity, 0).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>(
            (await fixture.System.GetFile(original).InspectAsync(token)).LocalBinding);
        Guid operationId = Guid.NewGuid();
        Guid pendingOperation = Guid.NewGuid();
        await using (ICloudStateTransaction seed = await factory!.Store!.BeginTransactionAsync(token))
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await seed.Operations.EnqueueAsync(new(operationId, CloudStateOperationKind.ContentUpdate, identity.ItemId,
                new LocalChangePayload(original, null, false, now).Encode(), now), token);
            await seed.Operations.EnqueueAsync(new(pendingOperation, CloudStateOperationKind.MetadataUpdate, identity.ItemId,
                new LocalChangePayload(original, null, false, now).Encode(), now), token);
            await seed.CommitAsync(token);
        }

        CloudRemoteChange move = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2", CloudItemKind.File,
            target, identity.ItemId, previousRemoteRevision: identity.RemoteRevision, previousRelativePath: original);
        CloudRemoteChangeBatch batch = new(FileMoveOutcomeBatchId, new byte[] { 7 }, [move], new byte[] { 8 });
        CloudRemoteApplyOptions force = CloudRemoteApplyOptions.Default with { PreserveUnsynchronizedLocalContent = false };
        CloudRemoteApplyResult? result = null;
        CloudLocalChangeFeedOptions feedOptions = CloudLocalChangeFeedOptions.Default with { BatchSize = 1 };
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(feedOptions, new ControlledMetadataSource()))
        {
            await feed.StartAsync(token);
            Assert.Equal(operationId, Assert.Single((await feed.ReadBatchAsync(token)).Changes).OperationId);
            factory.Armed = true;
            Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(batch, force, token).AsTask();
            try
            {
                if (restart)
                {
                    IOException failure = await Assert.ThrowsAsync<IOException>(() => apply);
                    Assert.Contains(boundary, failure.Message, StringComparison.Ordinal);
                }
                else
                {
                    await factory.OutcomePaused.Task.WaitAsync(token);
                }
                Assert.False(Path.Exists(Path.Combine(fixture.Root, original)));
                await feed.AcknowledgeAsync([new CloudLocalChangeAcknowledgement(operationId, "revision-3")], token);
                await using ICloudStateTransaction read = await factory.Store.BeginTransactionAsync(token);
                Assert.Equal(batch.InitialCursor.ToArray(), (await read.RemoteBatches.GetAsync(batch.BatchId, token))!.Cursor.ToArray());
                Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMoveIntent.Name(batch.BatchId, 0), token));
            }
            finally
            {
                factory.ResumeOutcome.TrySetResult();
            }
            if (!restart) { result = await apply; }
        }
        if (restart)
        {
            await fixture.RestartAsync();
            result = await fixture.System.ApplyRemoteChangesAsync(batch, force, token);
        }
        Assert.NotNull(result);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(result.Entries).Status);
        Assert.Equal(batch.FinalCursor.ToArray(), result.SafeCursor.ToArray());
        Assert.Equal(binding, (await fixture.System.GetFile(target).InspectAsync(token)).LocalBinding);
        await using ICloudStateTransaction final = await factory.Store!.BeginTransactionAsync(token);
        CloudItemState projected = Assert.IsType<CloudItemState>(await final.Items.GetByItemIdAsync(identity.ItemId, token));
        Assert.Equal((target, "revision-3"), (projected.RelativePath, projected.RemoteRevision));
        Assert.Null(await final.Operations.GetAsync(operationId, token));
        Assert.Equal(identity.ItemId, (await final.Operations.GetAsync(pendingOperation, token))!.ItemId);
        Assert.Null(await final.Checkpoints.GetAsync(RemoteMoveIntent.Name(batch.BatchId, 0), token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteMoveCannotPublishAppliedForReplacedProjectedTarget(bool directory)
    {
        const string boundary = "move-projection-paused-after";
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, boundary));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string original = PreparedDirectoryMoveSource;
        const string target = PreparedDirectoryMoveTarget;
        string targetPath = Path.Combine(fixture.Root, target);
        string relocatedPath = Path.Combine(fixture.Root, "relocated-after-projection");
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "move-outcome-target", "revision-1");
        CloudPlaceholderSpec spec = directory
            ? CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build()
            : CloudFilePlaceholderSpec.CreateBuilder(original, identity, 0).WithInSyncState(true).Build();
        (await fixture.System.Root.CreatePlaceholdersAsync([spec], cancellationToken: token)).ThrowIfAnyFailed();
        CloudItemKind kind = directory ? CloudItemKind.Directory : CloudItemKind.File;
        CloudItem originalItem = directory ? fixture.System.GetDirectory(original) : fixture.System.GetFile(original);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await originalItem.InspectAsync(token)).LocalBinding);
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            kind, target, identity.ItemId, previousRelativePath: original);
        CloudRemoteChangeBatch batch = new("move-outcome-target", new byte[] { 7 }, [change], new byte[] { 8 });
        factory!.Armed = true;
        Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token).AsTask();
        try
        {
            await factory.OutcomePaused.Task.WaitAsync(token);
            factory.PauseNextTransaction();
            factory.ResumeOutcome.TrySetResult();
            await factory.TransactionPaused.Task.WaitAsync(token);
            Assert.False(Path.Exists(Path.Combine(fixture.Root, original)));
            if (directory)
            {
                Directory.Move(targetPath, relocatedPath);
                Directory.CreateDirectory(targetPath);
            }
            else
            {
                File.Move(targetPath, relocatedPath);
                File.WriteAllBytes(targetPath, [42]);
            }
        }
        finally
        {
            factory.ResumeOutcome.TrySetResult();
            factory.ResumeTransaction.TrySetResult();
        }

        await Assert.ThrowsAsync<IOException>(() => apply);
        await using ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token);
        Assert.Equal(batch.InitialCursor.ToArray(), (await read.RemoteBatches.GetAsync(batch.BatchId, token))!.Cursor.ToArray());
        Assert.NotNull(await read.Checkpoints.GetAsync(directory ? RemoteMoveIntent.DirectoryName(batch.BatchId, 0) :
            RemoteMoveIntent.Name(batch.BatchId, 0), token));
        await read.RollbackAsync(token);
        CloudItem retained = directory ? fixture.System.GetDirectory("relocated-after-projection") : fixture.System.GetFile("relocated-after-projection");
        Assert.Equal(binding, (await retained.InspectAsync(token)).LocalBinding);
        Assert.True(Path.Exists(targetPath));
    }

    private static async Task InterruptPreparedMoveAsync(Fixture fixture, MetadataFaultFactory factory,
        CloudRemoteChangeBatch batch, CancellationToken token)
    {
        using CancellationTokenSource interrupted = CancellationTokenSource.CreateLinkedTokenSource(token);
        factory.Armed = true;
        Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: interrupted.Token).AsTask();
        try { await factory.OutcomePaused.Task.WaitAsync(token); }
        finally
        {
            interrupted.Cancel();
            factory.ResumeOutcome.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await apply);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedRemoteDirectoryMoveConflictsAfterUnobservedLocalChange(bool legacyPreparation)
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "directory-move-prepared"),
            inSyncPolicy: CloudInSyncPolicy.TrackAll);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string original = PreparedDirectoryMoveSource;
        const string target = PreparedDirectoryMoveTarget;
        string sourcePath = Path.Combine(fixture.Root, original);
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "directory-move-dirty", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>(
            (await fixture.System.GetDirectory(original).InspectAsync(token)).LocalBinding);
        CloudRemoteChange move = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.Directory, target, identity.ItemId, previousRemoteRevision: identity.RemoteRevision,
            previousRelativePath: original, cursorAfter: new byte[] { 8 });
        CloudRemoteChange next = new("next", CloudRemoteChangeKind.DirectoryUpsert, "next-directory", "revision-1",
            CloudItemKind.Directory, "next", metadata: CloudPlaceholderMetadata.CreateDirectoryBuilder().Build());
        CloudRemoteChangeBatch batch = new("directory-move-dirty", new byte[] { 7 }, [move, next], new byte[] { 9 });
        using CancellationTokenSource interrupted = CancellationTokenSource.CreateLinkedTokenSource(token);
        factory!.Armed = true;
        Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: interrupted.Token).AsTask();
        try
        {
            await factory.OutcomePaused.Task.WaitAsync(token);
        }
        finally
        {
            interrupted.Cancel();
            factory.ResumeOutcome.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await apply);

        string preparationName = RemoteMoveIntent.DirectoryName(batch.BatchId, 0);
        if (legacyPreparation)
        {
            await using ICloudStateTransaction write = await factory.Store!.BeginTransactionAsync(token);
            CloudStateCheckpoint index = Assert.IsType<CloudStateCheckpoint>(await write.Checkpoints.GetAsync(
                CloudDirectoryMoveEvidence.IntentName(original, target), token));
            await write.Checkpoints.UpsertAsync(new(preparationName, index.Value.Span, DateTimeOffset.UtcNow), token);
            await write.CommitAsync(token);
        }
        File.SetAttributes(sourcePath, File.GetAttributes(sourcePath) | FileAttributes.Hidden);
        await fixture.RestartAsync();
        CloudItemSnapshot dirty = await fixture.System.GetDirectory(original).InspectAsync(token);
        Assert.Equal(CloudSynchronizationState.NotInSync, dirty.SynchronizationState);
        Assert.Equal(binding, dirty.LocalBinding);
        CloudRemoteApplyOptions weaker = CloudRemoteApplyOptions.Default with { PreserveUnsynchronizedLocalContent = false };
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.System.ApplyRemoteChangesAsync(batch, weaker, token).AsTask());
        Assert.False(Path.Exists(Path.Combine(fixture.Root, target)));
        Assert.True(File.GetAttributes(sourcePath).HasFlag(FileAttributes.Hidden));
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Empty(await read.Operations.ListAsync(10, token));
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteMetadataIntent.PendingObservationPrefix, token));
            Assert.NotNull(await read.Checkpoints.GetAsync(preparationName, token));
            CloudRemoteBatchState progress = Assert.IsType<CloudRemoteBatchState>(await read.RemoteBatches.GetAsync(batch.BatchId, token));
            Assert.Equal(0, progress.AppliedEntryCount);
            Assert.Equal(new byte[] { 7 }, progress.Cursor.ToArray());
        }

        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.True(replay.Entries[0].Status == CloudRemoteApplyEntryStatus.Conflict, replay.Entries[0].Error?.ToString());
        Assert.Equal(CloudRemoteConflictReason.Move, replay.Entries[0].Conflict!.Reason);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, replay.Entries[1].Status);
        Assert.False(replay.RequiresRetry);
        Assert.Equal(new byte[] { 9 }, replay.SafeCursor.ToArray());
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, target)));
        Assert.True(File.GetAttributes(sourcePath).HasFlag(FileAttributes.Hidden));
        Assert.Equal(binding, (await fixture.System.GetDirectory(original).InspectAsync(token)).LocalBinding);
        Guid conflictId = Assert.Single(replay.ConflictIds);
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
            Assert.Null(await read.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryName(batch.BatchId, 0), token));
            CloudStateCheckpoint retained = Assert.IsType<CloudStateCheckpoint>(
                await read.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryConflictName(conflictId), token));
            Assert.Equal(binding, RemoteDirectoryMoveIntent.Decode(retained.Value.Span).Proof.ExpectedBinding);
        }

        await fixture.RestartAsync();
        CloudRemoteApplyEntryResult resolved = await fixture.System.ResolveRemoteConflictAsync(conflictId,
            new(CloudRemoteConflictDecision.KeepRemote), token);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, resolved.Status);
        Assert.False(Directory.Exists(sourcePath));
        Assert.Equal(binding, (await fixture.System.GetDirectory(target).InspectAsync(token)).LocalBinding);
        await using ICloudStateTransaction verify = await factory.Store!.BeginTransactionAsync(token);
        Assert.Null(await verify.Conflicts.GetAsync(conflictId, token));
        Assert.Null(await verify.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryConflictName(conflictId), token));
    }

    [Theory]
    [InlineData(false, true, "journal")]
    [InlineData(true, true, "journal")]
    [InlineData(false, false, "journal")]
    [InlineData(true, false, "journal")]
    [InlineData(false, true, "not-in-sync")]
    [InlineData(true, true, "not-in-sync")]
    [InlineData(false, false, "not-in-sync")]
    [InlineData(true, false, "not-in-sync")]
    [InlineData(false, true, "stale")]
    [InlineData(true, true, "stale")]
    public async Task KeepRemoteBeforeMovePreparationCannotRenameReplacementSource(bool directory, bool inline, string cause)
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string source = "original";
        const string target = "remote-target";
        const string relocated = "relocated-original";
        CloudItemKind kind = directory ? CloudItemKind.Directory : CloudItemKind.File;
        CloudItem At(string path) => directory ? fixture.System.GetDirectory(path) : fixture.System.GetFile(path);
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "preparation-conflict-move", "revision-1");
        CloudPlaceholderSpec spec = directory
            ? CloudDirectoryPlaceholderSpec.CreateBuilder(source, identity).WithInSyncState(true).Build()
            : CloudFilePlaceholderSpec.CreateBuilder(source, identity, 0).WithInSyncState(true).Build();
        (await fixture.System.Root.CreatePlaceholdersAsync([spec], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding originalBinding = Assert.IsType<CloudLocalFileBinding>((await At(source).InspectAsync(token)).LocalBinding);

        Guid operationId = Guid.NewGuid();
        if (cause == "journal")
        {
            await using ICloudStateTransaction write = await factory!.Store!.BeginTransactionAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await write.Operations.EnqueueAsync(new(operationId, CloudStateOperationKind.MetadataUpdate, identity.ItemId,
                new LocalChangePayload(source, null, directory, now).Encode(), now), token);
            await write.CommitAsync(token);
        }
        if (cause == "not-in-sync")
        {
            await At(source).SetInSyncAsync(false, cancellationToken: token);
            Assert.Equal(CloudSynchronizationState.NotInSync, (await At(source).InspectAsync(token)).SynchronizationState);
        }

        void ReplaceSource()
        {
            if (directory) { Directory.Move(At(source).FullPath, At(relocated).FullPath); }
            else { File.Move(At(source).FullPath, At(relocated).FullPath); }
            CloudPlaceholderNativeBatchResult replacement = CloudPlaceholderPlatform.CreatePlaceholders(fixture.Root, [spec], true);
            Assert.Equal(0, replacement.HResult);
            Assert.Equal(0, Assert.Single(replacement.Entries).HResult);
        }

        CloudRemoteConflictReason initialReason = cause == "stale" ? CloudRemoteConflictReason.StaleRemoteRevision : CloudRemoteConflictReason.Move;
        bool resolverCalled = false;
        CloudRemoteApplyOptions options = CloudRemoteApplyOptions.Default with
        {
            ConflictResolver = inline ? new KeepRemoteMoveResolver(conflict =>
            {
                Assert.Equal(initialReason, conflict.Reason);
                ReplaceSource();
                resolverCalled = true;
            }) : null,
        };
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2", kind, target, identity.ItemId,
            previousRemoteRevision: cause == "stale" ? "older" : identity.RemoteRevision, previousRelativePath: source);
        CloudRemoteChangeBatch batch = new("preparation-conflict-move", new byte[] { 7 }, [change], new byte[] { 8 });
        CloudRemoteApplyResult applied = await fixture.System.ApplyRemoteChangesAsync(batch, options, token);
        Assert.Equal(inline, resolverCalled);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, Assert.Single(applied.Entries).Status);
        Assert.False(applied.RequiresRetry);
        Assert.Equal(batch.FinalCursor.ToArray(), applied.SafeCursor.ToArray());
        Guid conflictId = Assert.Single(applied.ConflictIds);
        if (!inline) { ReplaceSource(); }

        CloudItemSnapshot replacementSource = await At(source).InspectAsync(token);
        CloudLocalFileBinding replacementBinding = Assert.IsType<CloudLocalFileBinding>(replacementSource.LocalBinding);
        Assert.NotEqual(originalBinding, replacementBinding);
        Assert.Equal(identity.Encode(), replacementSource.PlaceholderIdentity.ToArray());
        Assert.False(Path.Exists(At(target).FullPath));

        await fixture.RestartAsync();
        CloudRemoteApplyEntryResult resolved = await fixture.System.ResolveRemoteConflictAsync(conflictId,
            new(CloudRemoteConflictDecision.KeepRemote), token);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, resolved.Status);
        Assert.False(Path.Exists(At(target).FullPath));
        Assert.Equal(replacementBinding, (await At(source).InspectAsync(token)).LocalBinding);
        Assert.Equal(originalBinding, (await At(relocated).InspectAsync(token)).LocalBinding);
        await using ICloudStateTransaction read = await factory!.Store!.BeginTransactionAsync(token);
        Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
        Assert.Empty(await read.Checkpoints.ListAsync(RemoteMoveIntent.Prefix, token));
        Assert.Empty(await read.Checkpoints.ListAsync(RemoteMoveIntent.DirectoryPrefix, token));
        if (cause == "journal") { Assert.NotNull(await read.Operations.GetAsync(operationId, token)); }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task PreparedRemoteDirectoryMoveReplaysOriginalPolicy(bool preserveContent, bool authorizeInline, bool beforeRename)
    {
        MetadataFaultFactory? factory = null;
        string boundary = beforeRename ? "directory-move-prepared" : "directory-move-outcome-before";
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, boundary), inSyncPolicy: CloudInSyncPolicy.TrackAll);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string original = PreparedDirectoryMoveSource;
        const string target = PreparedDirectoryMoveTarget;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "directory-move-outcome", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>(
            (await fixture.System.GetDirectory(original).InspectAsync(token)).LocalBinding);
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.Directory, target, identity.ItemId, previousRemoteRevision: authorizeInline ? "older" : identity.RemoteRevision,
            previousRelativePath: original);
        CloudRemoteChangeBatch batch = new(DirectoryMoveOutcomeBatchId, new byte[] { 7 }, [change], new byte[] { 8 });
        CloudRemoteApplyOptions options = CloudRemoteApplyOptions.Default with
        {
            PreserveUnsynchronizedLocalContent = preserveContent,
            ConflictResolver = authorizeInline ? new KeepRemoteMoveResolver() : null,
        };

        factory!.Armed = true;
        if (beforeRename)
        {
            using CancellationTokenSource interrupted = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(batch, options, interrupted.Token).AsTask();
            try { await factory.OutcomePaused.Task.WaitAsync(token); }
            finally
            {
                interrupted.Cancel();
                factory.ResumeOutcome.TrySetResult();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await apply);
            Assert.False(Path.Exists(Path.Combine(fixture.Root, target)));
            string path = Path.Combine(fixture.Root, original);
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
            Assert.Equal(CloudSynchronizationState.NotInSync,
                (await fixture.System.GetDirectory(original).InspectAsync(token)).SynchronizationState);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => fixture.System.ApplyRemoteChangesAsync(batch, options, token).AsTask());
            Assert.False(Path.Exists(Path.Combine(fixture.Root, original)));
            Assert.Equal(binding, (await fixture.System.GetDirectory(target).InspectAsync(token)).LocalBinding);
        }
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryName(batch.BatchId, 0), token));
            CloudRemoteBatchState progress = Assert.IsType<CloudRemoteBatchState>(await read.RemoteBatches.GetAsync(batch.BatchId, token));
            Assert.Equal(0, progress.AppliedEntryCount);
            Assert.Equal(new byte[] { 7 }, progress.Cursor.ToArray());
        }

        await fixture.RestartAsync();
        CloudRemoteApplyOptions changed = options with { PreserveUnsynchronizedLocalContent = !preserveContent };
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.System.ApplyRemoteChangesAsync(batch, changed, token).AsTask());
        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, options with { ConflictResolver = null }, token);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(replay.Entries).Status);
        Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
        Assert.False(Path.Exists(Path.Combine(fixture.Root, original)));
        Assert.Equal(binding, (await fixture.System.GetDirectory(target).InspectAsync(token)).LocalBinding);
        if (beforeRename)
        {
            Assert.True(File.GetAttributes(Path.Combine(fixture.Root, target)).HasFlag(FileAttributes.Hidden));
        }
        await using ICloudStateTransaction verify = await factory.Store!.BeginTransactionAsync(token);
        Assert.Null(await verify.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryName(batch.BatchId, 0), token));
        Assert.Single(await verify.EchoSuppressions.ListActiveAsync(DateTimeOffset.UtcNow, token));
        CloudItemState projected = Assert.IsType<CloudItemState>(await verify.Items.GetByItemIdAsync(identity.ItemId, token));
        Assert.Equal((target, change.RemoteRevision), (projected.RelativePath, projected.RemoteRevision));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public async Task PreparedRemoteMoveSettlesTargetObservedOnlyByCreate(bool moveDirectory, bool targetDirectory, bool legacyObservation)
    {
        MetadataFaultFactory? factory = null;
        string boundary = moveDirectory ? "directory-move-prepared" : "file-move-prepared";
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, boundary));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string original = moveDirectory ? PreparedDirectoryMoveSource : fixture.File.RelativePath;
        const string target = PreparedDirectoryMoveTarget;
        string targetPath = Path.Combine(fixture.Root, target);
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "move-created-target", "revision-1");
        CloudPlaceholderSpec spec = moveDirectory
            ? CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build()
            : CloudFilePlaceholderSpec.CreateBuilder(original, identity, 0).WithInSyncState(true).Build();
        (await fixture.System.Root.CreatePlaceholdersAsync([spec], cancellationToken: token)).ThrowIfAnyFailed();
        CloudItem Source() => moveDirectory ? fixture.System.GetDirectory(original) : fixture.File;
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await Source().InspectAsync(token)).LocalBinding);
        CloudRemoteChange move = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            moveDirectory ? CloudItemKind.Directory : CloudItemKind.File, target, identity.ItemId, previousRelativePath: original);
        CloudRemoteChangeBatch batch = new("move-created-target", new byte[] { 7 }, [move], new byte[] { 8 });
        await InterruptPreparedMoveAsync(fixture, factory!, batch, token);

        if (targetDirectory) { Directory.CreateDirectory(targetPath); }
        else { await File.WriteAllBytesAsync(targetPath, [], token); }
        ControlledMetadataSource notifications = new();
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, notifications))
        {
            await feed.StartAsync(token);
            await notifications.EmitAsync(new(LocalChangeSourceAction.Created, target));
        }
        Guid originalOperationId;
        await using (ICloudStateTransaction write = await factory!.Store!.BeginTransactionAsync(token))
        {
            CloudOperationJournalEntry observation = Assert.Single(await write.Operations.ListAsync(10, token));
            originalOperationId = observation.OperationId;
            if (legacyObservation)
            {
                Assert.NotNull(await write.Checkpoints.GetAsync(CloudLocalChangeFeed.NamespaceCreationObservationsPrefix + originalOperationId.ToString("N"), token));
                await write.Operations.RemoveAsync(originalOperationId, token);
                await write.Checkpoints.RemoveAsync(RemoteMetadataIntent.PendingObservationPathName(target), token);
                await write.CommitAsync(token);
            }
        }
        await fixture.RestartAsync();
        await using CloudLocalChangeFeed reopened = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await reopened.StartAsync(token);
        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        CloudRemoteApplyEntryResult outcome = Assert.Single(replay.Entries);
        Assert.True(outcome.Status == CloudRemoteApplyEntryStatus.Conflict, $"Replay returned {outcome.Status}. {outcome.Error}");
        Assert.Equal(CloudRemoteConflictReason.Metadata, outcome.Conflict!.Reason);
        Assert.Single(replay.ConflictIds);
        Assert.False(replay.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
        Assert.Equal(binding, (await Source().InspectAsync(token)).LocalBinding);
        Assert.Equal(targetDirectory, Directory.Exists(targetPath));
        Assert.Equal(!targetDirectory, File.Exists(targetPath));
        await reopened.AcknowledgeFullRescanAsync(reopened.BeginFullRescan(), token);
        CloudLocalChange retained = Assert.Single((await reopened.ReadPageAsync(await reopened.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal(originalOperationId, retained.OperationId);
        Assert.Equal((CloudLocalChangeKind.Create, target, targetDirectory, (Guid?)null),
            (retained.Kind, retained.RelativePath, retained.IsDirectory, retained.ItemId));
    }

    [Fact]
    public async Task PreparedRemoteFileMoveWithObservedOrdinaryTargetSettlesAsConflict()
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "file-move-prepared"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        const string target = "ordinary-target.bin";
        string targetPath = Path.Combine(fixture.Root, target);
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "file-move-ordinary-target", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(file.RelativePath, identity, 0).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await file.InspectAsync(token)).LocalBinding);
        CloudRemoteChange change = new("move", CloudRemoteChangeKind.Move, identity.RemoteId, "revision-2",
            CloudItemKind.File, target, identity.ItemId, previousRelativePath: file.RelativePath);
        CloudRemoteChangeBatch batch = new("file-move-ordinary-target", new byte[] { 7 }, [change], new byte[] { 8 });
        await InterruptPreparedMoveAsync(fixture, factory!, batch, token);
        await File.WriteAllBytesAsync(targetPath, [11], token);
        LocalChangeSourceEvent size = await CaptureContentGrowthAsync(fixture.Root, target, targetPath, 42, token);
        Assert.False(size.SizeChange!.Value.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder));

        await fixture.RestartAsync();
        CloudRemoteApplyResult unobserved = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.True(unobserved.RequiresRetry);
        Assert.Equal(new byte[] { 7 }, unobserved.SafeCursor.ToArray());
        Assert.Empty(unobserved.ConflictIds);

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        await source.EmitAsync(size);
        CloudOperationJournalEntry observation = await WaitForSingleMetadataJournalEntryAsync(factory!.Store!, token);
        Assert.Null(observation.ItemId);

        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        CloudRemoteApplyEntryResult outcome = Assert.Single(replay.Entries);
        Assert.True(outcome.Status == CloudRemoteApplyEntryStatus.Conflict, $"Replay returned {outcome.Status}. {outcome.Error}");
        Assert.Equal(CloudRemoteConflictReason.Metadata, outcome.Conflict!.Reason);
        Assert.False(replay.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
        Assert.Equal(binding, (await fixture.File.InspectAsync(token)).LocalBinding);
        Assert.Equal(new byte[] { 11, 42 }, await File.ReadAllBytesAsync(targetPath, token));
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Guid conflictId = Assert.Single(replay.ConflictIds);
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMoveIntent.FileConflictName(conflictId), token));
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteMoveIntent.Prefix, token));
        }

        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChange retained = Assert.Single((await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal((observation.OperationId, observation.Sequence, target, (Guid?)null),
            (retained.OperationId, retained.Sequence, retained.RelativePath, retained.ItemId));
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(CloudRemoteChangeKind.FileUpsert, CloudItemKind.File, false)]
    [InlineData(CloudRemoteChangeKind.DirectoryUpsert, CloudItemKind.Directory, false)]
    [InlineData(CloudRemoteChangeKind.Move, CloudItemKind.File, false)]
    [InlineData(CloudRemoteChangeKind.Move, CloudItemKind.Directory, false)]
    [InlineData(CloudRemoteChangeKind.Move, CloudItemKind.File, true)]
    [InlineData(CloudRemoteChangeKind.Move, CloudItemKind.Directory, true)]
    public async Task UnboundSizeObservationProtectsTargetBeforeRemotePreparation(CloudRemoteChangeKind kind, CloudItemKind itemKind,
        bool replaceDuringResolution)
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string original = fixture.File.RelativePath;
        const string target = "remote-item";
        string targetPath = Path.Combine(fixture.Root, target);
        bool move = kind == CloudRemoteChangeKind.Move;
        bool directory = itemKind == CloudItemKind.Directory;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "size-before-remote", "revision-1");
        CloudLocalFileBinding? originalBinding = null;
        CloudPlaceholderSpec? spec = null;
        if (move)
        {
            spec = directory
                ? CloudDirectoryPlaceholderSpec.CreateBuilder(original, identity).WithInSyncState(true).Build()
                : CloudFilePlaceholderSpec.CreateBuilder(original, identity, 0).WithInSyncState(true).Build();
            (await fixture.System.Root.CreatePlaceholdersAsync([spec], cancellationToken: token)).ThrowIfAnyFailed();
            CloudItem sourceItem = directory ? fixture.System.GetDirectory(original) : fixture.File;
            originalBinding = Assert.IsType<CloudLocalFileBinding>((await sourceItem.InspectAsync(token)).LocalBinding);
        }
        LocalChangeSourceEvent delayedSize = await CaptureRemovedFileSizeObservationAsync(fixture.Root, target, token);

        ControlledMetadataSource source = new();
        CloudOperationJournalEntry unbound;
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source))
        {
            await feed.StartAsync(token);
            await source.EmitAsync(delayedSize);
            unbound = await WaitForSingleMetadataJournalEntryAsync(factory!.Store!, token);
            Assert.Equal(CloudStateOperationKind.ContentUpdate, unbound.Kind);
            Assert.Null(unbound.ItemId);
        }

        await fixture.RestartAsync();
        Assert.False(Path.Exists(targetPath));
        CloudRemoteChange change = new("change", kind, identity.RemoteId, "revision-2",
            itemKind, target, identity.ItemId,
            previousRemoteRevision: move ? identity.RemoteRevision : null, previousRelativePath: move ? original : null,
            length: kind == CloudRemoteChangeKind.FileUpsert ? 0 : null,
            metadata: move ? null : directory ? CloudPlaceholderMetadata.CreateDirectoryBuilder().Build() :
                CloudPlaceholderMetadata.CreateFileBuilder().Build());
        const string relocated = "relocated-source";
        string relocatedPath = Path.Combine(fixture.Root, relocated);
        bool resolverCalled = false;
        CloudRemoteApplyOptions options = CloudRemoteApplyOptions.Default with
        {
            ConflictResolver = replaceDuringResolution ? new KeepRemoteMoveResolver(conflict =>
            {
                Assert.Equal(CloudRemoteConflictReason.Metadata, conflict.Reason);
                string sourcePath = Path.Combine(fixture.Root, original);
                if (directory) { Directory.Move(sourcePath, relocatedPath); }
                else { File.Move(sourcePath, relocatedPath); }
                CloudPlaceholderNativeBatchResult replacement = CloudPlaceholderPlatform.CreatePlaceholders(fixture.Root, [spec!], stopOnFirstFailure: true);
                Assert.Equal(0, replacement.HResult);
                Assert.Equal(0, Assert.Single(replacement.Entries).HResult);
                resolverCalled = true;
            }) : null,
        };
        CloudRemoteApplyResult result = await fixture.System.ApplyRemoteChangesAsync(
            new("size-before-remote", new byte[] { 7 }, [change], new byte[] { 8 }), options, token);
        Assert.False(Path.Exists(targetPath));
        CloudRemoteApplyEntryResult blocked = Assert.Single(result.Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, blocked.Status);
        Assert.Equal(CloudRemoteConflictReason.Metadata, blocked.Conflict!.Reason);
        Assert.False(result.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, result.SafeCursor.ToArray());
        Guid conflictId = Assert.Single(result.ConflictIds);
        if (move)
        {
            CloudItem sourceItem = directory ? fixture.System.GetDirectory(original) : fixture.File;
            CloudItemSnapshot retained = await sourceItem.InspectAsync(token);
            Assert.Equal(identity.Encode(), retained.PlaceholderIdentity.ToArray());
            if (replaceDuringResolution)
            {
                Assert.True(resolverCalled);
                Assert.NotNull(retained.LocalBinding);
                Assert.NotEqual(originalBinding, retained.LocalBinding);
                CloudItem originalItem = directory ? fixture.System.GetDirectory(relocated) : fixture.System.GetFile(relocated);
                Assert.Equal(originalBinding, (await originalItem.InspectAsync(token)).LocalBinding);
                CloudRemoteApplyEntryResult unresolved = await fixture.System.ResolveRemoteConflictAsync(conflictId,
                    new(CloudRemoteConflictDecision.KeepRemote), token);
                Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, unresolved.Status);
                Assert.False(Path.Exists(targetPath));
            }
            else
            {
                Assert.Equal(originalBinding, retained.LocalBinding);
            }
        }
        await using (ICloudStateTransaction read = await factory!.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(target), token));
            Assert.Null(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(identity.ItemId), token));
            Assert.Null(await read.Items.GetByRelativePathAsync(target, token));
            if (move)
            {
                CloudItemState owner = Assert.IsType<CloudItemState>(await read.Items.GetByItemIdAsync(identity.ItemId, token));
                Assert.Equal((original, identity.RemoteRevision), (owner.RelativePath, owner.RemoteRevision));
            }
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteCreationIntent.Prefix, token));
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteMoveIntent.Prefix, token));
        }

        await using CloudLocalChangeFeed reopened = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await reopened.StartAsync(token);
        Assert.True((await reopened.BeginScanAsync(token)).RequiresFullRescan);
        await reopened.AcknowledgeFullRescanAsync(reopened.BeginFullRescan(), token);
        CloudLocalChange observation = Assert.Single((await reopened.ReadPageAsync(await reopened.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal((unbound.OperationId, unbound.Sequence, target, (Guid?)null),
            (observation.OperationId, observation.Sequence, observation.RelativePath, observation.ItemId));
        await using ICloudStateTransaction reconciled = await factory.Store!.BeginTransactionAsync(token);
        Assert.Null(await reconciled.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(target), token));
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(CloudItemKind.File)]
    [InlineData(CloudItemKind.Directory)]
    public async Task PreparedRemoteCreationConflictsWithNewUnboundSizeObservation(CloudItemKind kind)
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "remote-creation-prepared"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string target = "remote-item";
        string path = Path.Combine(fixture.Root, target);
        LocalChangeSourceEvent delayedSize = await CaptureRemovedFileSizeObservationAsync(fixture.Root, target, token);

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        bool directory = kind == CloudItemKind.Directory;
        Guid itemId = Guid.NewGuid();
        CloudRemoteChange change = new("create", directory ? CloudRemoteChangeKind.DirectoryUpsert : CloudRemoteChangeKind.FileUpsert,
            "create-observed", "revision-1", kind, target, itemId, length: directory ? null : 0,
            metadata: directory ? CloudPlaceholderMetadata.CreateDirectoryBuilder().Build() : CloudPlaceholderMetadata.CreateFileBuilder().Build());
        factory!.Armed = true;
        Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(
            new("create-observed", new byte[] { 7 }, [change], new byte[] { 8 }), cancellationToken: token).AsTask();
        CloudOperationJournalEntry unbound;
        try
        {
            await factory.OutcomePaused.Task.WaitAsync(token);
            Assert.False(Path.Exists(path));
            await source.EmitAsync(delayedSize);
            await WaitForMetadataRescanMarkerAsync(factory.Store!, token);
            await using ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token);
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteCreationIntent.Name(change), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(target), token));
            Assert.Null(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(itemId), token));
            unbound = Assert.Single(await read.Operations.ListAsync(10, token));
            Assert.Equal(CloudStateOperationKind.ContentUpdate, unbound.Kind);
            Assert.Null(unbound.ItemId);
        }
        finally { factory.ResumeOutcome.TrySetResult(); }

        CloudRemoteApplyResult completed = await apply;
        CloudRemoteApplyEntryResult blocked = Assert.Single(completed.Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, blocked.Status);
        Assert.Equal(CloudRemoteConflictReason.Metadata, blocked.Conflict!.Reason);
        Assert.False(completed.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, completed.SafeCursor.ToArray());
        Guid conflictId = Assert.Single(completed.ConflictIds);
        Assert.False(Path.Exists(path));
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
            Assert.Null(await read.Checkpoints.GetAsync(RemoteCreationIntent.Name(change), token));
            Assert.Null(await read.Items.GetByItemIdAsync(itemId, token));
        }
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChange retained = Assert.Single((await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal((unbound.OperationId, unbound.Sequence, target, (Guid?)null),
            (retained.OperationId, retained.Sequence, retained.RelativePath, retained.ItemId));
    }

    [Trait("Category", "AccessJournal")]
    [Fact]
    public async Task UnboundSizeRetryProtectsTargetBeforeQueuedRemoteCreation()
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "remote-creation-prepared"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string target = "remote-item";
        string path = Path.Combine(fixture.Root, target);
        LocalChangeSourceEvent delayedSize = await CaptureRemovedFileSizeObservationAsync(fixture.Root, target, token);
        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);

        Guid itemId = Guid.NewGuid();
        CloudRemoteChange change = new("create", CloudRemoteChangeKind.FileUpsert, "queued-create", "revision-1",
            CloudItemKind.File, target, itemId, length: 0, metadata: CloudPlaceholderMetadata.CreateFileBuilder().Build());
        CloudRemoteChangeBatch batch = new("queued-create", new byte[] { 7 }, [change], new byte[] { 8 });
        using (CancellationTokenSource prepareOnly = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            factory!.Armed = true;
            Task<CloudRemoteApplyResult> preparation = fixture.System.ApplyRemoteChangesAsync(batch,
                cancellationToken: prepareOnly.Token).AsTask();
            try
            {
                await factory.OutcomePaused.Task.WaitAsync(token);
                prepareOnly.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparation);
            }
            finally { factory.ResumeOutcome.TrySetResult(); }
        }

        Task<CloudRemoteApplyResult> queued;
        factory!.PauseNextTransactionDisposal();
        try
        {
            await source.EmitAsync(delayedSize);
            await factory.TransactionPaused.Task.WaitAsync(token);
            await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
            {
                Assert.NotNull(await read.Checkpoints.GetAsync(RemoteCreationIntent.Name(change), token));
                Assert.Null(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(target), token));
                Assert.Empty(await read.Operations.ListAsync(10, token));
            }

            Assert.False(Path.Exists(path));
            // The first Size transaction has released SQLite but still holds publication.
            // Resume the prepared creation on the free store so it queues for publication.
            queued = fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token).AsTask();
            Assert.False(queued.IsCompleted);
        }
        finally { factory.ResumeTransaction.TrySetResult(); }

        CloudRemoteApplyResult result = await queued;
        Assert.False(Path.Exists(path));
        CloudRemoteApplyEntryResult blocked = Assert.Single(result.Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, blocked.Status);
        Assert.Equal(CloudRemoteConflictReason.Metadata, blocked.Conflict!.Reason);
        Assert.False(result.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, result.SafeCursor.ToArray());
        Guid conflictId = Assert.Single(result.ConflictIds);
        await using ICloudStateTransaction verify = await factory.Store!.BeginTransactionAsync(token);
        Assert.NotNull(await verify.Conflicts.GetAsync(conflictId, token));
        Assert.Null(await verify.Checkpoints.GetAsync(RemoteCreationIntent.Name(change), token));
        Assert.NotNull(await verify.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(target), token));
        Assert.Null(await verify.Items.GetByItemIdAsync(itemId, token));
        CloudOperationJournalEntry observed = Assert.Single(await verify.Operations.ListAsync(10, token));
        Assert.Equal(CloudStateOperationKind.ContentUpdate, observed.Kind);
        Assert.Null(observed.ItemId);
        Assert.Equal(target, LocalChangePayload.Decode(observed.Payload).RelativePath);
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(CloudStateOperationKind.ContentUpdate, CloudRemoteChangeKind.FileUpsert, false)]
    [InlineData(CloudStateOperationKind.MetadataUpdate, CloudRemoteChangeKind.FileUpsert, false)]
    [InlineData(CloudStateOperationKind.MetadataUpdate, CloudRemoteChangeKind.MetadataUpdate, false)]
    [InlineData(CloudStateOperationKind.MetadataUpdate, CloudRemoteChangeKind.FileUpsert, true)]
    [InlineData(CloudStateOperationKind.MetadataUpdate, CloudRemoteChangeKind.Move, false)]
    public async Task RemoteFirstRestartProtectsInterruptedLocalObservation(CloudStateOperationKind kind,
        CloudRemoteChangeKind remoteKind, bool renamedLocally)
    {
        byte[] bytes = "local bytes"u8.ToArray();
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), CloudInSyncPolicy.None, hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string name = fixture.File.RelativePath;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "restart-size", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(name, identity, bytes.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();

        bool attributeEdit = kind == CloudStateOperationKind.MetadataUpdate;
        if (attributeEdit)
        {
            string path = fixture.File.FullPath;
            LocalChangeSourceEvent attribute = await CaptureNativeModificationAsync(fixture.Root, name, () =>
            {
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
                return Task.CompletedTask;
            }, token, LocalChangeSourceAction.AttributesModified);
            Assert.NotNull(attribute.SecurityIdentity);
            CloudItemSnapshot hidden = await fixture.File.InspectAsync(token);
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.Hidden));
            Assert.Equal(CloudSynchronizationState.InSync, hidden.SynchronizationState);
        }

        Guid operationId = Guid.NewGuid();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        byte[] payload = new LocalChangePayload(name, null, false, observedAt).Encode();
        CloudOperationJournalEntry original;
        // Model a process exit after the row and validation receipt committed together.
        await using (ICloudStateTransaction interrupted = await factory!.Store!.BeginTransactionAsync(token))
        {
            original = await interrupted.Operations.EnqueueAsync(new(operationId, kind,
                identity.ItemId, payload, observedAt, attemptCount: 2), token);
            await interrupted.Checkpoints.UpsertAsync(new(CloudLocalChangeFeed.SecurityValidationName(operationId), payload, observedAt), token);
            await interrupted.Checkpoints.UpsertAsync(new(CloudLocalChangeFeed.CheckpointName,
                new LocalChangeCheckpoint(12, RequiresFullRescan: false).Encode(), observedAt), token);
            await interrupted.CommitAsync(token);
        }

        const string remoteDestination = "remote.bin";
        bool remoteMove = remoteKind == CloudRemoteChangeKind.Move;
        CloudRemoteChange change = new("update", remoteKind, identity.RemoteId, "revision-2", CloudItemKind.File,
            remoteMove ? remoteDestination : name, identity.ItemId, previousRemoteRevision: identity.RemoteRevision,
            previousRelativePath: remoteMove ? name : null,
            length: remoteKind == CloudRemoteChangeKind.FileUpsert ? bytes.Length : null,
            metadata: remoteMove ? null : CloudPlaceholderMetadata.CreateFileBuilder().WithAttributes(FileAttributes.Normal).Build());
        CloudRemoteChangeBatch batch = new("restart-local-publication", new byte[] { 7 }, [change], new byte[] { 8 });
        CloudRemoteApplyResult pending = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.True(pending.RequiresRetry);
        Assert.Equal(new byte[] { 7 }, pending.SafeCursor.ToArray());
        Assert.Empty(pending.ConflictIds);

        string localName = renamedLocally ? "local.bin" : name;
        if (renamedLocally) { File.Move(fixture.File.FullPath, Path.Combine(fixture.Root, localName)); }
        await fixture.RestartAsync();
        CloudFile retainedFile = fixture.System.GetFile(localName);
        CloudItemSnapshot before = await retainedFile.InspectAsync(token);
        if (renamedLocally) { Assert.False(File.Exists(fixture.File.FullPath)); }
        else { Assert.Equal(CloudSynchronizationState.InSync, before.SynchronizationState); }
        Assert.NotNull(before.LocalBinding);
        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.False(replay.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
        CloudRemoteApplyEntryResult blocked = Assert.Single(replay.Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, blocked.Status);
        Assert.Equal(CloudRemoteConflictReason.Metadata, blocked.Conflict!.Reason);
        Assert.Single(replay.ConflictIds);
        if (renamedLocally) { Assert.False(File.Exists(fixture.File.FullPath)); }
        Assert.False(File.Exists(Path.Combine(fixture.Root, remoteDestination)));
        if (attributeEdit) { Assert.True(File.GetAttributes(retainedFile.FullPath).HasFlag(FileAttributes.Hidden)); }
        CloudItemSnapshot after = await retainedFile.InspectAsync(token);
        Assert.Equal(before.LocalBinding, after.LocalBinding);
        Assert.Equal(identity.Encode(), after.PlaceholderIdentity.ToArray());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(retainedFile.FullPath, token));

        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            CloudItemState owner = Assert.IsType<CloudItemState>(await read.Items.GetByItemIdAsync(identity.ItemId, token));
            Assert.Equal((name, identity.RemoteRevision), (owner.RelativePath, owner.RemoteRevision));
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteCreationIntent.Prefix, token));
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteMoveIntent.Prefix, token));
            Assert.Null(await read.Checkpoints.GetAsync(CloudLocalChangeFeed.SecurityValidationName(operationId), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(name), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(identity.ItemId), token));
            CloudStateCheckpoint checkpoint = Assert.IsType<CloudStateCheckpoint>(
                await read.Checkpoints.GetAsync(CloudLocalChangeFeed.CheckpointName, token));
            Assert.Equal(new LocalChangeCheckpoint(12, RequiresFullRescan: true), LocalChangeCheckpoint.Decode(checkpoint.Value));
            CloudOperationJournalEntry retained = Assert.IsType<CloudOperationJournalEntry>(await read.Operations.GetAsync(operationId, token));
            Assert.Null(retained.ItemId);
            Assert.Equal((original.Kind, original.Sequence, original.CreatedAt, original.AttemptCount),
                (retained.Kind, retained.Sequence, retained.CreatedAt, retained.AttemptCount));
            Assert.Equal(original.Payload.ToArray(), retained.Payload.ToArray());
        }

        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await feed.StartAsync(token);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChange observation = Assert.Single((await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal((original.OperationId, original.Sequence, name, (Guid?)null),
            (observation.OperationId, observation.Sequence, observation.RelativePath, observation.ItemId));
        await feed.AcknowledgeAsync([observation.OperationId], token);
        await using ICloudStateTransaction reconciled = await factory.Store!.BeginTransactionAsync(token);
        Assert.Null(await reconciled.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(name), token));
        Assert.Null(await reconciled.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(identity.ItemId), token));
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteFirstRestartProtectsOriginalItemAfterDurableMove(bool reuseOldPath)
    {
        byte[] bytes = "original content"u8.ToArray();
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), CloudInSyncPolicy.None, hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string original = fixture.File.RelativePath;
        const string moved = "moved.bin";
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "moved-attribute-owner", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(original, identity, bytes.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await fixture.File.InspectAsync(token)).LocalBinding);
        await CaptureNativeModificationAsync(fixture.Root, original, () =>
        {
            string path = fixture.File.FullPath;
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
            return Task.CompletedTask;
        }, token, LocalChangeSourceAction.AttributesModified);

        Guid operationId = Guid.NewGuid();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        byte[] payload = new LocalChangePayload(original, null, false, observedAt).Encode();
        CloudOperationJournalEntry staged;
        // Model an interruption before the final check of the original bound metadata row.
        await using (ICloudStateTransaction state = await factory!.Store!.BeginTransactionAsync(token))
        {
            staged = await state.Operations.EnqueueAsync(new(operationId, CloudStateOperationKind.MetadataUpdate,
                identity.ItemId, payload, observedAt, attemptCount: 2), token);
            await state.Checkpoints.UpsertAsync(new(CloudLocalChangeFeed.SecurityValidationName(operationId), payload, observedAt), token);
            await state.CommitAsync(token);
        }

        await fixture.File.MoveToAsync(fixture.System.Root, moved, cancellationToken: token);
        CloudFile movedFile = fixture.System.GetFile(moved);
        // The provider has accepted the rename. A clean native state must not hide the pending attribute edit.
        await movedFile.SetInSyncAsync(true, cancellationToken: token);
        CloudPlaceholderIdentity successor = new(Guid.NewGuid(), "replacement-owner", "revision-1");
        if (reuseOldPath)
        {
            (await fixture.System.Root.CreatePlaceholdersAsync([
                CloudFilePlaceholderSpec.CreateBuilder(original, successor, 0).WithInSyncState(true).Build(),
            ], cancellationToken: token)).ThrowIfAnyFailed();
        }
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Equal(moved, (await read.Items.GetByItemIdAsync(identity.ItemId, token))?.RelativePath);
            Assert.Equal(reuseOldPath ? successor.ItemId : (Guid?)null, (await read.Items.GetByRelativePathAsync(original, token))?.ItemId);
            Assert.Equal(identity.ItemId, (await read.Operations.GetAsync(operationId, token))?.ItemId);
        }

        await fixture.RestartAsync();
        movedFile = fixture.System.GetFile(moved);
        Assert.Equal(CloudSynchronizationState.InSync, (await movedFile.InspectAsync(token)).SynchronizationState);
        CloudRemoteChange write = new("update", CloudRemoteChangeKind.MetadataUpdate, identity.RemoteId, "revision-2",
            CloudItemKind.File, moved, identity.ItemId, previousRemoteRevision: identity.RemoteRevision,
            metadata: CloudPlaceholderMetadata.CreateFileBuilder().WithAttributes(FileAttributes.Normal).Build());
        CloudRemoteApplyResult apply = await fixture.System.ApplyRemoteChangesAsync(
            new("restart-after-move", new byte[] { 7 }, [write], new byte[] { 8 }), cancellationToken: token);
        Assert.False(apply.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, apply.SafeCursor.ToArray());
        CloudRemoteApplyEntryResult blocked = Assert.Single(apply.Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, blocked.Status);
        Assert.Equal(CloudRemoteConflictReason.Metadata, blocked.Conflict!.Reason);
        Assert.True(File.GetAttributes(movedFile.FullPath).HasFlag(FileAttributes.Hidden));
        CloudItemSnapshot movedSnapshot = await movedFile.InspectAsync(token);
        Assert.Equal(binding, movedSnapshot.LocalBinding);
        Assert.Equal(identity.Encode(), movedSnapshot.PlaceholderIdentity.ToArray());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(movedFile.FullPath, token));

        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Null(await read.Checkpoints.GetAsync(CloudLocalChangeFeed.SecurityValidationName(operationId), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(original), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(identity.ItemId), token));
            Assert.Null(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(successor.ItemId), token));
            CloudOperationJournalEntry retained = Assert.IsType<CloudOperationJournalEntry>(await read.Operations.GetAsync(operationId, token));
            Assert.Null(retained.ItemId);
            Assert.Equal((staged.Sequence, staged.AttemptCount), (retained.Sequence, retained.AttemptCount));
            Assert.Equal(staged.Payload.ToArray(), retained.Payload.ToArray());
        }

        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await feed.StartAsync(token);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChange observation = Assert.Single((await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal((operationId, staged.Sequence, original, (Guid?)null),
            (observation.OperationId, observation.Sequence, observation.RelativePath, observation.ItemId));
        await feed.AcknowledgeAsync([operationId], token);
        await using ICloudStateTransaction reconciled = await factory.Store!.BeginTransactionAsync(token);
        Assert.Empty(await reconciled.Checkpoints.ListAsync(RemoteMetadataIntent.PendingObservationPrefix, token));
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteFirstRestartDoesNotRecreateAnUnjournaledRename(bool preparedByOlderVersion)
    {
        AccessJournalFactory? factory = null;
        byte[] bytes = "original content"u8.ToArray();
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), CloudInSyncPolicy.None, hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string original = fixture.File.RelativePath;
        const string localName = "renamed.bin";
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "renamed-remote", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(original, identity, bytes.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudItemSnapshot before = await fixture.File.InspectAsync(token);
        Assert.NotNull(before.LocalBinding);
        File.Move(fixture.File.FullPath, Path.Combine(fixture.Root, localName));

        CloudRemoteChange change = new("update", CloudRemoteChangeKind.FileUpsert, identity.RemoteId, "revision-2",
            CloudItemKind.File, original, identity.ItemId, previousRemoteRevision: identity.RemoteRevision, length: bytes.Length,
            metadata: CloudPlaceholderMetadata.CreateFileBuilder().WithAttributes(FileAttributes.Normal).Build());
        CloudRemoteChangeBatch batch = new("unobserved-rename", new byte[] { 7 }, [change], new byte[] { 8 });
        if (preparedByOlderVersion)
        {
            await SeedLegacyUnacceptedCreationAsync(fixture.Root, factory!.Store!, batch, change, identity.ItemId, token);
        }

        await fixture.RestartAsync();
        await using (ICloudStateTransaction read = await factory!.Store!.BeginTransactionAsync(token))
        {
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteMetadataIntent.PendingObservationPrefix, token));
            Assert.Empty(await read.Operations.ListAsync(10, token));
            CloudStateCheckpoint? prepared = await read.Checkpoints.GetAsync(RemoteCreationIntent.Name(change), token);
            Assert.Equal(preparedByOlderVersion, prepared is not null);
            if (prepared is not null)
            {
                RemoteCreationIntent intent = RemoteCreationIntent.Decode(prepared.Value);
                Assert.True(intent.PreserveContent);
                Assert.Null(intent.CreatedObject);
                Assert.False(intent.Committed);
            }
        }
        CloudRemoteApplyResult result = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        if (preparedByOlderVersion)
        {
            Assert.True(result.RequiresRetry);
            Assert.Equal(new byte[] { 7 }, result.SafeCursor.ToArray());
            Assert.Empty(result.ConflictIds);
            // The fixture wrote the legacy preparation without issuing the native create.
            Assert.True(await fixture.System.ConfirmLegacyRemoteCreationNotAppliedAsync(change, token));
            result = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        }
        Assert.False(File.Exists(fixture.File.FullPath));
        Assert.False(result.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, result.SafeCursor.ToArray());
        CloudRemoteApplyEntryResult blocked = Assert.Single(result.Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, blocked.Status);
        Assert.Equal(CloudRemoteConflictReason.Move, blocked.Conflict!.Reason);
        Assert.Equal(identity.ItemId, blocked.Conflict.LocalState?.ItemId);
        Guid conflictId = Assert.Single(result.ConflictIds);
        CloudFile renamed = fixture.System.GetFile(localName);
        CloudItemSnapshot after = await renamed.InspectAsync(token);
        Assert.Equal(before.LocalBinding, after.LocalBinding);
        Assert.Equal(identity.Encode(), after.PlaceholderIdentity.ToArray());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(renamed.FullPath, token));
        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Empty(await read.Operations.ListByItemIdAsync(identity.ItemId, int.MaxValue, token));
            CloudItemState owner = Assert.IsType<CloudItemState>(await read.Items.GetByItemIdAsync(identity.ItemId, token));
            Assert.False(owner.IsTombstone);
            Assert.Equal((original, identity.RemoteRevision), (owner.RelativePath, owner.RemoteRevision));
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId, token));
            Assert.Empty(await read.Checkpoints.ListAsync(RemoteCreationIntent.Prefix, token));
        }
        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied, Assert.Single(replay.Entries).Status);
        Assert.Equal(result.SafeCursor.ToArray(), replay.SafeCursor.ToArray());
        Assert.False(File.Exists(fixture.File.FullPath));
    }

    private static async Task SeedLegacyUnacceptedCreationAsync(string root, ICloudStateStore store,
        CloudRemoteChangeBatch batch, CloudRemoteChange change, Guid itemId, CancellationToken token)
    {
        LocalCloudItemInspection metadata = CloudItemInspector.Inspect(root, CloudItemKind.Directory, root);
        RemoteNamespaceObject parent = new(string.Empty, Assert.IsType<CloudLocalFileBinding>(metadata.LocalBinding),
            metadata.PlaceholderIdentity, Assert.IsType<DateTimeOffset>(metadata.CreationTime).ToFileTime(),
            Assert.IsType<DateTimeOffset>(metadata.LastWriteTime).ToFileTime(), metadata.Length ?? 0);
        await using ICloudStateTransaction transaction = await store.BeginTransactionAsync(token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await transaction.RemoteBatches.UpsertAsync(new(batch.BatchId, batch.InitialCursor.Span, 0, batch.Changes.Count,
            CloudRemoteBatchStatus.Applying, [], now, batch.Fingerprint), token);
        // Older producers could commit this version of the receipt for a live owner at an
        // empty path. Keep the actual native parent and store binding from the original root.
        RemoteCreationIntent intent = new(change.RelativePath, change.ItemKind,
            new CloudPlaceholderIdentity(itemId, change.RemoteId, change.RemoteRevision),
            RemoteCreationIntent.GetFingerprint(change), Committed: false,
            await CloudDirectoryMoveEvidence.GetScopeAsync(transaction, true, token), root, [parent],
            PreserveContent: true, LocalOperationsFingerprint: RemoteNamespaceEvidence.FingerprintOperations([]));
        await transaction.Checkpoints.UpsertAsync(new(RemoteCreationIntent.Name(change), intent.Encode(), now), token);
        await transaction.CommitAsync(token);
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, true)]
    public async Task ProviderResizeSizeNoticeCannotHideASubsequentSameLengthWrite(
        bool manualSuppression, bool includeItemId, bool renameBeforeDelivery, bool reuseOldPath)
    {
        byte[] bytes = new byte[4096];
        new Random(20261127).NextBytes(bytes);
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string name = fixture.File.RelativePath;
        string path = fixture.File.FullPath;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "remote-resize-echo", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(name, identity, 0).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        Guid? expectedTicketItemId = includeItemId ? identity.ItemId : null;
        if (manualSuppression)
        {
            await feed.SuppressProviderEchoAsync(CloudStateOperationKind.ContentUpdate, name, DateTimeOffset.UtcNow.AddMinutes(1),
                expectedTicketItemId, cancellationToken: token);
        }

        CloudRemoteChange resize = new("resize", CloudRemoteChangeKind.FileUpsert, identity.RemoteId, "revision-2",
            CloudItemKind.File, name, identity.ItemId, previousRemoteRevision: identity.RemoteRevision, length: bytes.Length,
            metadata: CloudPlaceholderMetadata.CreateFileBuilder().Build());
        LocalChangeSourceEvent size = await CaptureNativeModificationAsync(fixture.Root, name, async () =>
        {
            if (manualSuppression)
            {
                await fixture.File.UpdatePlaceholderAsync(CloudPlaceholderPatch.CreateBuilder()
                    .WithMetadata(resize.Metadata!).WithFileSize(bytes.Length).WithInSyncState(true).Build(), token);
                return;
            }
            CloudRemoteApplyResult result = await fixture.System.ApplyRemoteChangesAsync(
                new("remote-resize-echo", Array.Empty<byte>(), [resize], new byte[] { 1 }), cancellationToken: token);
            Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(result.Entries).Status);
        }, token, LocalChangeSourceAction.SizeModified);
        CloudItemSnapshot resized = await fixture.File.InspectAsync(token);
        Assert.Equal((bytes.LongLength, CloudSynchronizationState.InSync, 0L),
            (resized.Length, resized.SynchronizationState, resized.ModifiedDataSize));
        Assert.Equal(bytes.LongLength, size.SizeChange!.Value.Length);

        await source.EmitAsync(size);
        await DrainThroughMarkerAsync("resize-drained");
        Assert.Empty(await AccessRowsAsync(factory!));
        CloudEchoSuppressionState originalTicket;
        await using (ICloudStateTransaction read = await factory!.Store!.BeginTransactionAsync(token))
        {
            originalTicket = Assert.Single(await read.EchoSuppressions.ListActiveAsync(DateTimeOffset.UtcNow, token));
            Assert.Equal((CloudStateOperationKind.ContentUpdate, expectedTicketItemId), (originalTicket.Kind, originalTicket.ItemId));
        }

        if (reuseOldPath)
        {
            await using ICloudStateTransaction state = await factory.Store!.BeginTransactionAsync(token);
            CloudItemState owner = Assert.IsType<CloudItemState>(await state.Items.GetByItemIdAsync(identity.ItemId, token));
            Assert.Null(owner.LocalFileId);
            if (includeItemId)
            {
                // Also cover a tracked owner whose known NTFS ID differs from the replacement.
                long fileId = Assert.IsType<long>(resized.LocalFileId);
                await state.Items.UpsertAsync(new(owner.ItemId, owner.RemoteId, owner.RelativePath, owner.Kind, owner.RemoteRevision,
                    fileId, owner.IsTombstone, owner.UpdatedAt), token);
                await state.CommitAsync(token);
            }
        }

        // A provider resize can emit only Size, leaving its ContentUpdate ticket available
        // for the genuine LastWrite that follows the first read of the new revision.
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, token));
        bytes[0] ^= 0xff;
        LocalChangeSourceEvent write = await CaptureNativeModificationAsync(fixture.Root, name, async () =>
        {
            await using FileStream writer = new(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            writer.WriteByte(bytes[0]);
            await writer.FlushAsync(token);
        }, token);
        CloudItemSnapshot edited = await fixture.File.InspectAsync(token);
        Assert.Equal(resized.Length, edited.Length);
        Assert.True(edited.ModifiedDataSize > 0);
        const string renamed = "renamed-content.bin";
        const string replacement = "ordinary replacement";
        string currentPath = path;
        if (renameBeforeDelivery)
        {
            currentPath = Path.Combine(fixture.Root, renamed);
            (LocalChangeSourceEvent oldName, LocalChangeSourceEvent newName) = await CaptureRenameAsync(currentPath);
            Assert.False(File.Exists(path));
            Assert.Equal(edited.LocalBinding, (await fixture.System.GetFile(renamed).InspectAsync(token)).LocalBinding);
            if (reuseOldPath)
            {
                await File.WriteAllTextAsync(path, replacement, token);
                CloudItemSnapshot occupant = await fixture.File.InspectAsync(token);
                Assert.False(occupant.IsPlaceholder);
                Assert.NotNull(occupant.LocalBinding);
                Assert.NotEqual(edited.LocalBinding, occupant.LocalBinding);
            }
            // Preserve the name/time source order while delaying delivery until
            // the rename and any reuse of the original path have occurred.
            await source.EmitAsync(write);
            await source.EmitAsync(oldName);
            await source.EmitAsync(newName);
        }
        else { await source.EmitAsync(write); }
        await DrainThroughMarkerAsync("write-drained");

        IReadOnlyList<CloudOperationJournalEntry> journal = await AccessRowsAsync(factory!);
        CloudOperationJournalEntry original = Assert.Single(journal, row => row.Kind == CloudStateOperationKind.ContentUpdate);
        Assert.Equal((CloudStateOperationKind.ContentUpdate, identity.ItemId), (original.Kind, original.ItemId));
        await using (ICloudStateTransaction read = await factory!.Store!.BeginTransactionAsync(token))
        {
            CloudEchoSuppressionState unused = Assert.IsType<CloudEchoSuppressionState>(
                await read.EchoSuppressions.GetAsync(originalTicket.SuppressionId, token));
            Assert.Equal(originalTicket.RemainingObservations, unused.RemainingObservations);
        }
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        Assert.False(page.RequiresFullRescan);
        Assert.Equal(renameBeforeDelivery ? 2 : 1, page.Changes.Count);
        CloudLocalChange local = page.Changes[0];
        Assert.Equal(CloudLocalChangeKind.ContentUpdate, local.Kind);
        Assert.Equal((original.OperationId, original.Sequence, identity.ItemId, name),
            (local.OperationId, local.Sequence, local.ItemId, local.RelativePath));
        if (renameBeforeDelivery)
        {
            CloudOperationJournalEntry persistedMove = Assert.Single(journal, row => row.Kind == CloudStateOperationKind.Move);
            CloudLocalChange move = page.Changes[1];
            Assert.Equal(CloudLocalChangeKind.Move, move.Kind);
            Assert.Equal((persistedMove.OperationId, persistedMove.Sequence, identity.ItemId, name, renamed),
                (move.OperationId, move.Sequence, move.ItemId, move.PreviousRelativePath, move.RelativePath));
            Assert.True(move.Sequence > local.Sequence);
        }
        await feed.AcknowledgeAsync(page.Changes.Select(change => change.OperationId), token);
        Assert.Empty(await AccessRowsAsync(factory!));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(currentPath, token));
        if (reuseOldPath) { Assert.Equal(replacement, await File.ReadAllTextAsync(path, token)); }

        async Task<(LocalChangeSourceEvent OldName, LocalChangeSourceEvent NewName)> CaptureRenameAsync(string target)
        {
            TaskCompletionSource<LocalChangeSourceEvent> oldName = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<LocalChangeSourceEvent> newName = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using WindowsLocalChangeSource native = new(fixture.Root, 4096);
            await native.StartAsync(change =>
            {
                if (change.Action == LocalChangeSourceAction.RenamedOldName && change.RelativePath == name)
                { oldName.TrySetResult(change); }
                if (change.Action == LocalChangeSourceAction.RenamedNewName && change.RelativePath == renamed)
                { newName.TrySetResult(change); }
                return ValueTask.CompletedTask;
            }, token);
            File.Move(path, target);
            return (await oldName.Task.WaitAsync(token), await newName.Task.WaitAsync(token));
        }

        async Task DrainThroughMarkerAsync(string marker)
        {
            Directory.CreateDirectory(Path.Combine(fixture.Root, marker));
            await source.EmitAsync(new(LocalChangeSourceAction.Created, marker));
            await WaitForAccessRowsAsync(factory!, rows => rows.Any(row => LocalChangePayload.Decode(row.Payload).RelativePath == marker));
            CloudOperationJournalEntry fence = Assert.Single(await AccessRowsAsync(factory!),
                row => LocalChangePayload.Decode(row.Payload).RelativePath == marker);
            await feed.AcknowledgeAsync([fence.OperationId], token);
        }
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(CloudInSyncPolicy.None)]
    [InlineData(CloudInSyncPolicy.TrackAll)]
    public async Task ReadOnlyHydrationLeavesNoContentUpdateAndPreservesAnOrdinaryWrite(CloudInSyncPolicy inSyncPolicy)
    {
        byte[] bytes = new byte[65_537];
        new Random(20261125).NextBytes(bytes);
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), inSyncPolicy, hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "read-only-hydration", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(fixture.File.RelativePath, identity, bytes.Length)
                .WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudItemSnapshot before = await fixture.File.InspectAsync(token);
        Assert.Equal(CloudContentAvailability.OnlineOnly, before.ContentAvailability);
        Assert.Equal(0, before.ModifiedDataSize);
        string fullPath = fixture.File.FullPath;

        HydrationJournalSource source = new(fixture.Root);
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        Assert.Empty(await AccessRowsAsync(factory!));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(fullPath, token));
        Assert.True(fixture.Provider.Fetches > 0);
        CloudItemSnapshot hydrated = await fixture.File.InspectAsync(token);
        Assert.Equal((before.LocalBinding, identity.ItemId, identity.RemoteRevision),
            (hydrated.LocalBinding, hydrated.ItemId, hydrated.RemoteRevision));
        Assert.Equal(CloudSynchronizationState.InSync, hydrated.SynchronizationState);
        Assert.Equal(0, hydrated.ModifiedDataSize);
        Assert.Equal(before.LastWriteTime, hydrated.LastWriteTime);
        await source.WaitForFenceAsync(factory!, "read-finished", SizeFromPlaceholderSnapshot(fixture.File, hydrated));
        IReadOnlyList<CloudOperationJournalEntry> afterRead = await AccessRowsAsync(factory!);
        Assert.DoesNotContain(afterRead, row => row.Kind == CloudStateOperationKind.ContentUpdate &&
            LocalChangePayload.Decode(row.Payload).RelativePath == fixture.File.RelativePath);

        bytes[0] ^= 0xff;
        await using (FileStream writer = new(fullPath, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            writer.WriteByte(bytes[0]);
            await writer.FlushAsync(token);
        }
        await WaitForAccessRowsAsync(factory!, rows => rows.Any(row => row.Kind == CloudStateOperationKind.ContentUpdate &&
            row.ItemId == identity.ItemId && afterRead.All(previous => previous.OperationId != row.OperationId)));
        await feed.DisposeAsync();
        IReadOnlyList<CloudOperationJournalEntry> edits = (await AccessRowsAsync(factory!)).Where(row =>
            row.Kind == CloudStateOperationKind.ContentUpdate && row.ItemId == identity.ItemId).ToArray();
        Assert.NotEmpty(edits);
        await fixture.RestartAsync();
        HydrationJournalSource restartedSource = new(fixture.Root);
        await using CloudLocalChangeFeed reopened = fixture.System.CreateLocalChangeFeed(null, restartedSource);
        await reopened.StartAsync(token);
        int fetches = fixture.Provider.Fetches;
        Assert.Equal(bytes, await File.ReadAllBytesAsync(fullPath, token));
        Assert.Equal(fetches, fixture.Provider.Fetches);
        await restartedSource.WaitForFenceAsync(factory!, "dirty-read-finished");
        IReadOnlyList<CloudOperationJournalEntry> retained = (await AccessRowsAsync(factory!)).Where(row =>
            row.Kind == CloudStateOperationKind.ContentUpdate && row.ItemId == identity.ItemId).ToArray();
        Assert.Equal(edits.Select(row => (row.OperationId, row.Sequence)), retained.Select(row => (row.OperationId, row.Sequence)));
        CloudRemoteChange update = new("content", CloudRemoteChangeKind.FileUpsert, identity.RemoteId, "revision-2",
            CloudItemKind.File, fixture.File.RelativePath, identity.ItemId, previousRemoteRevision: identity.RemoteRevision,
            length: bytes.Length, metadata: CloudPlaceholderMetadata.CreateFileBuilder().Build());
        CloudRemoteApplyEntryResult conflict = Assert.Single((await fixture.System.ApplyRemoteChangesAsync(
            new("dirty-hydration-update", Array.Empty<byte>(), [update], new byte[] { 1 }), cancellationToken: token)).Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, conflict.Status);
        Assert.Equal(CloudRemoteConflictReason.Content, conflict.Conflict!.Reason);
        CloudLocalChangePage page = await reopened.ReadPageAsync(await reopened.BeginScanAsync(token), 0, 100, token);
        Assert.False(page.RequiresFullRescan);
        foreach (CloudOperationJournalEntry edit in edits)
        {
            Assert.Contains(page.Changes, change => change.OperationId == edit.OperationId &&
                change.Sequence == edit.Sequence && change.ItemId == identity.ItemId);
            await reopened.AcknowledgeAsync([edit.OperationId], token);
        }
        Assert.DoesNotContain(await AccessRowsAsync(factory!), row => edits.Any(edit => edit.OperationId == row.OperationId));
    }

    [Trait("Category", "AccessJournal")]
    [Fact]
    public async Task PartialReadOnlyHydrationAndReconnectPreserveTheAcceptedContent()
    {
        byte[] bytes = new byte[256 * 1024];
        new Random(20261125).NextBytes(bytes);
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), hydrationContent: bytes,
            hydrationPolicy: CloudHydrationPolicy.Partial);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "partial-read-only-hydration", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(fixture.File.RelativePath, identity, bytes.Length)
                .WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudLocalFileBinding? original = (await fixture.File.InspectAsync(token)).LocalBinding;
        HydrationJournalSource source = new(fixture.Root);
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source))
        {
            await feed.StartAsync(token);
            await fixture.File.HydrateAsync(new(0, Environment.SystemPageSize), token);
            CloudItemSnapshot partial = await fixture.File.InspectAsync(token);
            Assert.Equal(CloudContentAvailability.PartiallyAvailable, partial.ContentAvailability);
            Assert.Equal(CloudSynchronizationState.InSync, partial.SynchronizationState);
            await source.WaitForFenceAsync(factory!, "partial-read-finished", SizeFromPlaceholderSnapshot(fixture.File, partial));
            Assert.DoesNotContain(await AccessRowsAsync(factory!), IsHydrationContentRow);
        }
        int firstFetches = fixture.Provider.Fetches;
        await fixture.RestartAsync();
        HydrationJournalSource restartedSource = new(fixture.Root);
        await using CloudLocalChangeFeed reopened = fixture.System.CreateLocalChangeFeed(null, restartedSource);
        await reopened.StartAsync(token);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(fixture.File.FullPath, token));
        Assert.True(fixture.Provider.Fetches > firstFetches);
        int completedFetches = fixture.Provider.Fetches;
        Assert.Equal(bytes, await File.ReadAllBytesAsync(fixture.File.FullPath, token));
        Assert.Equal(completedFetches, fixture.Provider.Fetches);
        CloudItemSnapshot complete = await fixture.File.InspectAsync(token);
        Assert.Equal((original, identity.ItemId, identity.RemoteRevision), (complete.LocalBinding, complete.ItemId, complete.RemoteRevision));
        Assert.Equal(CloudSynchronizationState.InSync, complete.SynchronizationState);
        await restartedSource.WaitForFenceAsync(factory!, "complete-read-finished", SizeFromPlaceholderSnapshot(fixture.File, complete));
        Assert.DoesNotContain(await AccessRowsAsync(factory!), IsHydrationContentRow);
        CloudLocalChangePage page = await reopened.ReadPageAsync(await reopened.BeginScanAsync(token), 0, 100, token);
        Assert.False(page.RequiresFullRescan);
        Assert.DoesNotContain(page.Changes, row => row.Kind == CloudLocalChangeKind.ContentUpdate &&
            row.RelativePath == fixture.File.RelativePath);

        bool IsHydrationContentRow(CloudOperationJournalEntry row) => row.Kind == CloudStateOperationKind.ContentUpdate &&
            LocalChangePayload.Decode(row.Payload).RelativePath == fixture.File.RelativePath;
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DelayedHydrationSizeNoticeAndGenuineWriteKeepSeparateJournalIds(bool metadataEdit, bool collideTimestamps)
    {
        byte[] bytes = new byte[65_537];
        new Random(20261125).NextBytes(bytes);
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path),
            metadataEdit ? CloudInSyncPolicy.TrackAll : CloudInSyncPolicy.None,
            hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string path = fixture.File.FullPath;
        string name = fixture.File.RelativePath;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "delayed-read-only-hydration", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(name, identity, bytes.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);

        if (metadataEdit) { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden); }
        long hydrationReadBoundary = CloudFileProvenance.NextOrder();
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, token));
        CloudItemSnapshot hydrated = await fixture.File.InspectAsync(token);
        Assert.Equal(metadataEdit ? CloudSynchronizationState.NotInSync : CloudSynchronizationState.InSync, hydrated.SynchronizationState);
        Assert.Equal(0, hydrated.ModifiedDataSize);
        LocalChangeSourceEvent hydration = SizeFromPlaceholderSnapshot(fixture.File, hydrated);
        LocalChangeSourceEvent write = await CaptureNativeModificationAsync(fixture.Root, name, async () =>
        {
            await using FileStream writer = new(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            writer.WriteByte((byte)(bytes[0] ^ 0xff));
            await writer.FlushAsync(token);
        }, token);
        if (collideTimestamps)
        {
            CloudItemSnapshot edited = await fixture.File.InspectAsync(token);
            Assert.True(edited.ModifiedDataSize > 0);
            LocalSizeChange original = hydration.SizeChange!.Value;
            LocalSizeChange dirty = SizeFromPlaceholderSnapshot(fixture.File, edited).SizeChange!.Value;
            Assert.Equal((original.Identity, original.Length), (dirty.Identity, dirty.Length));
            // The earlier hydration and the later write can expose identical NTFS times.
            LocalSizeChange overlapping = original with
            {
                LastWriteTime = dirty.LastWriteTime,
                ChangeTime = dirty.ChangeTime,
                ReadBoundary = hydrationReadBoundary,
            };
            hydration = hydration with { SizeChange = overlapping };
        }
        await source.EmitAsync(hydration);
        await source.EmitAsync(write);
        await WaitForAccessRowsAsync(factory!, rows => rows.Count == 2);
        IReadOnlyList<CloudOperationJournalEntry> originals = await AccessRowsAsync(factory!);
        Assert.Null(originals[0].ItemId);
        Assert.Equal(identity.ItemId, originals[1].ItemId);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.DisposeAsync();
        await fixture.RestartAsync();
        await using CloudLocalChangeFeed reopened = fixture.System.CreateLocalChangeFeed(null, new ControlledMetadataSource());
        await reopened.StartAsync(token);
        await reopened.AcknowledgeFullRescanAsync(reopened.BeginFullRescan(), token);
        CloudLocalChangePage page = await reopened.ReadPageAsync(await reopened.BeginScanAsync(token), 0, 10, token);
        Assert.Equal(originals.Select(row => (row.OperationId, row.Sequence, row.ItemId)),
            page.Changes.Select(row => (row.OperationId, row.Sequence, row.ItemId)));
        Assert.All(page.Changes, row => Assert.Equal(CloudLocalChangeKind.ContentUpdate, row.Kind));
        await reopened.AcknowledgeAsync([originals[0].OperationId], token);
        Assert.Equal(originals[1].OperationId, Assert.Single(await AccessRowsAsync(factory!)).OperationId);
        await reopened.AcknowledgeAsync([originals[1].OperationId], token);
        Assert.Empty(await AccessRowsAsync(factory!));
        bytes[0] ^= 0xff;
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, token));
    }

    [Trait("Category", "AccessJournal")]
    [Fact]
    public async Task ReadOnlyHydrationAfterAttributeEditRetainsUnboundSizeObservation()
    {
        byte[] bytes = new byte[65_537];
        new Random(20261125).NextBytes(bytes);
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path),
            CloudInSyncPolicy.TrackAll, hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string name = fixture.File.RelativePath;
        string path = fixture.File.FullPath;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "metadata-only-hydration", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(name, identity, bytes.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudItemSnapshot before = await fixture.File.InspectAsync(token);
        Assert.Equal(CloudSynchronizationState.InSync, before.SynchronizationState);
        Assert.Equal(CloudContentAvailability.OnlineOnly, before.ContentAvailability);

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        CloudItemSnapshot metadataOnly = await fixture.File.InspectAsync(token);
        Assert.Equal(CloudSynchronizationState.NotInSync, metadataOnly.SynchronizationState);
        Assert.Equal(CloudContentAvailability.OnlineOnly, metadataOnly.ContentAvailability);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, token));
        Assert.True(fixture.Provider.Fetches > 0);
        CloudItemSnapshot hydrated = await fixture.File.InspectAsync(token);
        Assert.Equal(CloudSynchronizationState.NotInSync, hydrated.SynchronizationState);
        Assert.False(hydrated.PlaceholderState.HasFlag(CloudPlaceholderState.InSync));
        Assert.Equal(0, hydrated.ModifiedDataSize);
        Assert.True(hydrated.OnDiskDataSize > metadataOnly.OnDiskDataSize);
        Assert.Equal((before.LocalBinding, before.Length, before.LastWriteTime),
            (hydrated.LocalBinding, hydrated.Length, hydrated.LastWriteTime));

        // Allocation notifications can be coalesced. Deliver the Size record from
        // the actual post-hydration snapshot through the controlled source.
        await source.EmitAsync(SizeFromPlaceholderSnapshot(fixture.File, hydrated));
        CloudOperationJournalEntry observation = await WaitForSingleMetadataJournalEntryAsync(factory!.Store!, token);
        Assert.Equal(CloudStateOperationKind.ContentUpdate, observation.Kind);
        Assert.Null(observation.ItemId);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        CloudLocalChange change = Assert.Single(page.Changes);
        Assert.Equal((observation.OperationId, observation.Sequence, name, (Guid?)null),
            (change.OperationId, change.Sequence, change.RelativePath, change.ItemId));
        await feed.AcknowledgeAsync([change.OperationId], token);
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task DelayedHydrationSizeNoticeStaysUnboundAfterAcknowledgingTheWrite(bool collideTimestamps,
        bool acknowledgeRevision)
    {
        byte[] bytes = new byte[65_537];
        new Random(20261125).NextBytes(bytes);
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), CloudInSyncPolicy.TrackAll,
            hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string name = fixture.File.RelativePath;
        string path = fixture.File.FullPath;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "acked-hydration-size", "revision-1");
        DateTimeOffset originalWrite = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(name, identity, bytes.Length)
                .WithMetadata(CloudPlaceholderMetadata.CreateFileBuilder().WithLastWriteTime(originalWrite).Build())
                .WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);

        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        Assert.Equal(CloudContentAvailability.OnlineOnly, (await fixture.File.InspectAsync(token)).ContentAvailability);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, token));
        CloudItemSnapshot hydrated = await fixture.File.InspectAsync(token);
        Assert.Equal(CloudSynchronizationState.NotInSync, hydrated.SynchronizationState);
        Assert.Equal(0, hydrated.ModifiedDataSize);
        LocalChangeSourceEvent hydration = SizeFromPlaceholderSnapshot(fixture.File, hydrated);

        bytes[0] ^= 0xff;
        LocalChangeSourceEvent write = await CaptureNativeModificationAsync(fixture.Root, name, async () =>
        {
            await using FileStream writer = new(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            writer.WriteByte(bytes[0]);
            await writer.FlushAsync(token);
        }, token);
        if (collideTimestamps) { File.SetLastWriteTimeUtc(path, originalWrite.UtcDateTime); }
        CloudItemSnapshot edited = await fixture.File.InspectAsync(token);
        Assert.Equal((hydrated.Length, hydrated.LocalBinding, hydrated.SynchronizationState),
            (edited.Length, edited.LocalBinding, edited.SynchronizationState));
        Assert.True(edited.ModifiedDataSize > 0);
        Assert.Equal(collideTimestamps, hydrated.LastWriteTime == edited.LastWriteTime);
        if (collideTimestamps)
        {
            // Model NTFS reporting the same change time for both operations independently
            // of the runner's timestamp granularity and scheduling.
            LocalSizeChange captured = hydration.SizeChange!.Value;
            LocalSizeChange afterWrite = SizeFromPlaceholderSnapshot(fixture.File, edited).SizeChange!.Value;
            Assert.Equal(captured.LastWriteTime, afterWrite.LastWriteTime);
            hydration = hydration with { SizeChange = captured with { ChangeTime = afterWrite.ChangeTime } };
        }

        await source.EmitAsync(write);
        CloudLocalChangeBatch writeBatch = await feed.ReadBatchAsync(token);
        Assert.False(writeBatch.RequiresFullRescan);
        CloudLocalChange content = Assert.Single(writeBatch.Changes);
        Assert.Equal((CloudLocalChangeKind.ContentUpdate, identity.ItemId), (content.Kind, content.ItemId));
        await feed.AcknowledgeAsync([new CloudLocalChangeAcknowledgement(content.OperationId,
            acknowledgeRevision ? "revision-2" : null)], token);
        Assert.Empty(await AccessRowsAsync(factory!));

        await source.EmitAsync(hydration);
        CloudOperationJournalEntry retained = await WaitForSingleMetadataJournalEntryAsync(factory!.Store!, token);
        Assert.Null(retained.ItemId);
        Assert.NotEqual(content.OperationId, retained.OperationId);
        Assert.True(retained.Sequence > content.Sequence);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        CloudLocalChange observation = Assert.Single(page.Changes);
        Assert.Equal((retained.OperationId, retained.Sequence, name, (Guid?)null),
            (observation.OperationId, observation.Sequence, observation.RelativePath, observation.ItemId));
        await feed.AcknowledgeAsync([observation.OperationId], token);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, token));
    }

    private static LocalChangeSourceEvent SizeFromPlaceholderSnapshot(CloudFile file, CloudItemSnapshot snapshot)
    {
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>(snapshot.LocalBinding);
        long fileId = Assert.IsType<long>(snapshot.LocalFileId);
        LocalCloudItemInspection local = CloudItemInspector.Inspect(file.FullPath, CloudItemKind.File);
        LocalSizeChange size = new(new(binding.VolumeSerialNumber, binding.SyncRootFileId, unchecked((ulong)fileId),
            ParentFileId: 0, IsDirectory: false), Assert.IsType<long>(snapshot.Length), snapshot.PlaceholderState,
            Assert.IsType<DateTimeOffset>(local.LastWriteTime).ToFileTime(), local.ChangeTime);
        return new(LocalChangeSourceAction.SizeModified, file.RelativePath, SizeChange: size);
    }

    private sealed class HydrationJournalSource(string root) : ILocalChangeSource
    {
        private const string FencePrefix = "journal-fence-";
        private readonly WindowsLocalChangeSource _native = new(root, 4096);
        private Func<LocalChangeSourceEvent, ValueTask>? _deliver;

        public Task StartAsync(Func<LocalChangeSourceEvent, ValueTask> eventHandler, CancellationToken cancellationToken)
        {
            _deliver = eventHandler;
            return _native.StartAsync(change => change.RelativePath.StartsWith(FencePrefix, StringComparison.Ordinal)
                ? ValueTask.CompletedTask : eventHandler(change), cancellationToken);
        }

        internal async Task WaitForFenceAsync(AccessJournalFactory factory, string fence, LocalChangeSourceEvent? size = null)
        {
            string name = FencePrefix + fence;
            Directory.CreateDirectory(Path.Combine(root, name));
            // Windows can coalesce away the actual Size notice. Supply one based on
            // the hydrated object's native snapshot, followed by a marker in the same
            // channel. A notification from another watcher cannot satisfy the fence.
            if (size is { } target) { await _deliver!(target); }
            await _deliver!(new(LocalChangeSourceAction.Created, name));
            await WaitForAccessRowsAsync(factory, rows => rows.Any(row => row.Kind == CloudStateOperationKind.Create &&
                LocalChangePayload.Decode(row.Payload).RelativePath == name));
        }

        public ValueTask DisposeAsync() => _native.DisposeAsync();
    }

    [Fact]
    public async Task DelayedOrdinarySizeNoticeDoesNotInterruptTheOrderedMove()
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        CancellationToken token = deadline.Token;
        const string original = OriginalSizePath;
        const string moved = "moved.bin";
        string originalPath = Path.Combine(fixture.Root, original);
        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        await File.WriteAllTextAsync(originalPath, "local content", token);
        LocalChangeSourceEvent size = await CaptureSizeChangeAsync(fixture.Root, original, originalPath, token);
        Assert.False(size.SizeChange!.Value.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder));
        await source.EmitAsync(new(LocalChangeSourceAction.Created, original));
        await WaitForAccessRowsAsync(factory!, rows => rows.Count == 1);
        File.Move(originalPath, Path.Combine(fixture.Root, moved));
        await source.EmitAsync(new(LocalChangeSourceAction.RenamedOldName, original));
        await source.EmitAsync(new(LocalChangeSourceAction.RenamedNewName, moved));
        await source.EmitAsync(size);
        await WaitForAccessRowsAsync(factory!, rows => rows.Count == 3);

        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        Assert.False(page.RequiresFullRescan);
        Assert.Collection(page.Changes,
            change => { Assert.Equal(CloudLocalChangeKind.Create, change.Kind); Assert.NotNull(change.ItemId); },
            change => { Assert.Equal(CloudLocalChangeKind.Move, change.Kind); Assert.Equal(moved, change.RelativePath); },
            change =>
            {
                Assert.Equal(CloudLocalChangeKind.ContentUpdate, change.Kind);
                Assert.Equal(original, change.RelativePath);
                Assert.Null(change.ItemId);
            });
        Assert.Equal(page.Changes[0].ItemId, page.Changes[1].ItemId);
        await using ICloudStateTransaction state = await factory!.Store!.BeginTransactionAsync(token);
        Assert.Null(await state.Items.GetByRelativePathAsync(original, token));
    }

    private static Task<LocalChangeSourceEvent> CaptureSizeChangeAsync(string root, string relativePath, string fullPath, CancellationToken token) =>
        CaptureNativeModificationAsync(root, relativePath, () =>
        {
            using FileStream file = new(fullPath, FileMode.Open, FileAccess.Write, FileShare.Read);
            file.SetLength(4096);
            file.Flush(flushToDisk: true);
            return Task.CompletedTask;
        }, token, LocalChangeSourceAction.SizeModified);

    private static Task<LocalChangeSourceEvent> CaptureContentGrowthAsync(string root, string relativePath, string fullPath,
        byte value, CancellationToken token) =>
        CaptureNativeModificationAsync(root, relativePath, () =>
        {
            using FileStream file = new(fullPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            file.WriteByte(value);
            file.Flush(flushToDisk: true);
            return Task.CompletedTask;
        }, token, LocalChangeSourceAction.SizeModified);

    private static async Task<LocalChangeSourceEvent> CaptureRemovedFileSizeObservationAsync(string root, string relativePath,
        CancellationToken token)
    {
        string fullPath = Path.Combine(root, relativePath);
        await File.WriteAllTextAsync(fullPath, "previous object", token);
        LocalChangeSourceEvent size = await CaptureContentGrowthAsync(root, relativePath, fullPath, 42, token);
        File.Delete(fullPath);
        return size;
    }

    [Trait("Category", "AccessJournal")]
    [Fact]
    public async Task SizeAfterRevisionAcknowledgementRemainsBoundToTheSamePlaceholder()
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), hydrationContent: "seed"u8.ToArray());
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string name = fixture.File.RelativePath;
        string path = fixture.File.FullPath;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "acked-size-owner", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(name, identity, 4).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        Assert.Equal("seed"u8.ToArray(), await File.ReadAllBytesAsync(path, token));
        CloudItemSnapshot original = await fixture.File.InspectAsync(token);
        await fixture.File.UpdatePlaceholderAsync(CloudPlaceholderPatch.CreateBuilder().WithInSyncState(false).Build(), token);

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        await source.EmitAsync(await CaptureContentGrowthAsync(fixture.Root, name, path, (byte)'1', token));
        CloudLocalChangeBatch firstBatch = await feed.ReadBatchAsync(token);
        Assert.False(firstBatch.RequiresFullRescan);
        CloudLocalChange first = Assert.Single(firstBatch.Changes);
        Assert.Equal((CloudLocalChangeKind.ContentUpdate, identity.ItemId, name), (first.Kind, first.ItemId, first.RelativePath));
        await feed.AcknowledgeAsync([new CloudLocalChangeAcknowledgement(first.OperationId, "revision-2")], token);
        await using (ICloudStateTransaction transaction = await factory!.Store!.BeginTransactionAsync(token))
        {
            CloudItemState owner = Assert.IsType<CloudItemState>(await transaction.Items.GetByItemIdAsync(identity.ItemId, token));
            Assert.Equal("revision-2", owner.RemoteRevision);
            Assert.Null(await transaction.Operations.GetAsync(first.OperationId, token));
        }
        Assert.Equal(identity.Encode(), (await fixture.File.InspectAsync(token)).PlaceholderIdentity.ToArray());

        LocalChangeSourceEvent secondNotice = await CaptureContentGrowthAsync(fixture.Root, name, path, (byte)'2', token);
        CloudItemSnapshot resized = await fixture.File.InspectAsync(token);
        Assert.Equal(6L, secondNotice.SizeChange!.Value.Length);
        Assert.Equal((original.LocalBinding, 6L), (resized.LocalBinding, resized.Length));
        Assert.True(resized.ModifiedDataSize > 0);
        Assert.Equal(identity.Encode(), resized.PlaceholderIdentity.ToArray());
        await source.EmitAsync(secondNotice);
        CloudLocalChangeBatch secondBatch = await feed.ReadBatchAsync(token);
        Assert.False(secondBatch.RequiresFullRescan);
        CloudLocalChange second = Assert.Single(secondBatch.Changes);
        Assert.Equal((first.Kind, first.ItemId, first.RelativePath), (second.Kind, second.ItemId, second.RelativePath));
        Assert.NotEqual(first.OperationId, second.OperationId);
        Assert.True(second.Sequence > first.Sequence);
        await feed.AcknowledgeAsync([second.OperationId], token);
        Assert.Empty(await AccessRowsAsync(factory!));
        Assert.Equal("seed12"u8.ToArray(), await File.ReadAllBytesAsync(path, token));
    }

    [Trait("Category", "AccessJournal")]
    [Fact]
    public async Task SizeBeforeRenamePreservesTheOriginalItemId()
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        CancellationToken token = deadline.Token;
        const string renamed = "renamed.bin";
        string originalPath = Path.Combine(fixture.Root, OriginalSizePath);
        string renamedPath = Path.Combine(fixture.Root, renamed);
        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        await using WindowsLocalChangeSource native = new(fixture.Root, 4096);
        TaskCompletionSource<LocalChangeSourceEvent> renamedSize = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await native.StartAsync(change =>
        {
            if (change.RelativePath == renamed && change.SizeChange is { Length: 16 }) { renamedSize.TrySetResult(change); }
            return ValueTask.CompletedTask;
        }, token);
        await File.WriteAllTextAsync(originalPath, "original", token);
        await source.EmitAsync(new(LocalChangeSourceAction.Created, OriginalSizePath));
        CloudOperationJournalEntry created = await WaitForSingleMetadataJournalEntryAsync(factory!.Store!, token);
        Guid itemId = Assert.IsType<Guid>(created.ItemId);
        await feed.AcknowledgeAsync([created.OperationId], token);

        File.Move(originalPath, renamedPath);
        await File.AppendAllTextAsync(renamedPath, " changed", token);
        LocalChangeSourceEvent sizeChange = await renamedSize.Task.WaitAsync(token);
        await source.EmitAsync(sizeChange);
        CloudOperationJournalEntry size = await WaitForSingleMetadataJournalEntryAsync(factory.Store!, token);
        Assert.Null(size.ItemId);
        await using (ICloudStateTransaction state = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Null(await state.Items.GetByRelativePathAsync(renamed, token));
            Assert.Equal(itemId, (await state.Items.GetByRelativePathAsync(OriginalSizePath, token))!.ItemId);
        }

        await source.EmitAsync(new(LocalChangeSourceAction.RenamedOldName, OriginalSizePath));
        await source.EmitAsync(new(LocalChangeSourceAction.RenamedNewName, renamed));
        await WaitForAccessRowsAsync(factory, rows => rows.Count == 2);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        Assert.False(page.RequiresFullRescan);
        Assert.Collection(page.Changes,
            change =>
            {
                Assert.Equal((size.OperationId, size.Sequence, renamed), (change.OperationId, change.Sequence, change.RelativePath));
                Assert.Equal(CloudLocalChangeKind.ContentUpdate, change.Kind);
                Assert.Null(change.ItemId);
            },
            change =>
            {
                Assert.Equal(CloudLocalChangeKind.Move, change.Kind);
                Assert.Equal((itemId, OriginalSizePath, renamed), (change.ItemId, change.PreviousRelativePath, change.RelativePath));
            });
        await using ICloudStateTransaction confirmed = await factory.Store!.BeginTransactionAsync(token);
        CloudItemState owner = Assert.Single(await confirmed.Items.ListSubtreeAsync(string.Empty, token));
        Assert.Equal((itemId, renamed), (owner.ItemId, owner.RelativePath));
    }

    [Fact]
    public async Task SizeAfterSuppressedCreateIsRetainedForReconciliation()
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        CancellationToken token = deadline.Token;
        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        await feed.SuppressProviderEchoAsync(CloudStateOperationKind.Create, OriginalSizePath, DateTimeOffset.UtcNow.AddMinutes(1),
            cancellationToken: token);
        await using WindowsLocalChangeSource native = new(fixture.Root, 4096);
        TaskCompletionSource<LocalChangeSourceEvent> created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<LocalChangeSourceEvent> truncated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await native.StartAsync(change =>
        {
            if (change.RelativePath == OriginalSizePath)
            {
                if (change.Action == LocalChangeSourceAction.Created) { created.TrySetResult(change); }
                if (change.SizeChange is { Length: 2 }) { truncated.TrySetResult(change); }
            }
            return ValueTask.CompletedTask;
        }, token);

        string path = Path.Combine(fixture.Root, OriginalSizePath);
        await File.WriteAllBytesAsync(path, new byte[] { 11, 22, 33, 44 }, token);
        await source.EmitAsync(await created.Task.WaitAsync(token));
        await using (FileStream stream = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.SetLength(2);
            stream.Flush(flushToDisk: true);
        }
        await source.EmitAsync(await truncated.Task.WaitAsync(token));
        const string fence = "after-truncate";
        Directory.CreateDirectory(Path.Combine(fixture.Root, fence));
        await source.EmitAsync(new(LocalChangeSourceAction.Created, fence));
        await WaitForAccessRowsAsync(factory!, rows => rows.Any(row => LocalChangePayload.Decode(row.Payload).RelativePath == fence));

        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        CloudLocalChange retained = Assert.Single(page.Changes, change => change.RelativePath == OriginalSizePath);
        Assert.Equal(CloudLocalChangeKind.ContentUpdate, retained.Kind);
        Assert.Null(retained.ItemId);
        await using ICloudStateTransaction read = await factory!.Store!.BeginTransactionAsync(token);
        Assert.Null(await read.Items.GetByRelativePathAsync(OriginalSizePath, token));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task NativeSizeBeforeCreateIsRetained(bool deliverCreate, bool disposeWhileWaiting)
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        CancellationToken token = deadline.Token;
        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        using ManualResetEventSlim releaseCreate = new();
        TaskCompletionSource deferred = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using WindowsLocalChangeSource native = new(fixture.Root, 4096,
            beforeCreatedDelivery: () => releaseCreate.Wait(TimeSpan.FromSeconds(15)),
            afterInitialSizeDeferred: change =>
            {
                if (change.RelativePath != OriginalSizePath || change.SizeChange is not { Length: 4 }) { return; }
                deferred.TrySetResult();
                if (deliverCreate) { releaseCreate.Set(); }
            });
        int forwardedSize = 0;
        await native.StartAsync(change => change.RelativePath == OriginalSizePath &&
            ((deliverCreate && change.Action == LocalChangeSourceAction.Created) ||
                (change.SizeChange is { Length: 4 } && Interlocked.Exchange(ref forwardedSize, 1) == 0))
            ? source.EmitAsync(change) : ValueTask.CompletedTask, token);
        byte[] bytes = [11, 22, 33, 44];
        string path = Path.Combine(fixture.Root, OriginalSizePath);
        try
        {
            await File.WriteAllBytesAsync(path, bytes, token);
            await deferred.Task.WaitAsync(token);
            if (disposeWhileWaiting)
            {
                Task disposing = native.DisposeAsync().AsTask();
                releaseCreate.Set();
                await disposing.WaitAsync(token);
            }
            if (!deliverCreate)
            {
                // Loss can be visible to readers before the unbound observation commits.
                // Capture the reconciliation boundary after the actual Size row is durable.
                await WaitForAccessRowsAsync(factory!, rows => rows.Any(row => row.Kind == CloudStateOperationKind.ContentUpdate));
            }
            CloudLocalChangeBatch batch = await feed.ReadBatchAsync(token);
            Assert.Equal(!deliverCreate, batch.RequiresFullRescan);
            Guid? itemId = null;
            if (deliverCreate)
            {
                CloudLocalChange create = batch.Changes[0];
                Assert.Equal((CloudLocalChangeKind.Create, OriginalSizePath), (create.Kind, create.RelativePath));
                itemId = Assert.IsType<Guid>(create.ItemId);
                await feed.AcknowledgeAsync([create.OperationId], token);
            }
            else
            {
                await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
            }

            CloudLocalChangeBatch content = await feed.ReadBatchAsync(token);
            Assert.False(content.RequiresFullRescan);
            CloudLocalChange size = Assert.Single(content.Changes);
            Assert.Equal((CloudLocalChangeKind.ContentUpdate, OriginalSizePath, itemId), (size.Kind, size.RelativePath, size.ItemId));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path, token));
            await feed.AcknowledgeAsync([size.OperationId], token);
        }
        finally { releaseCreate.Set(); }
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData("size-before-append", true, false)]
    [InlineData("size-before-commit", true, false)]
    [InlineData("size-publication-committed", true, false)]
    [InlineData("size-publication-committed", false, false)]
    [InlineData("size-publication-committed", true, true)]
    [InlineData("size-publication-committed", false, true)]
    public async Task TrackedSizeObservationPublishesOnlyVerifiedAssociation(string boundary, bool replace, bool placeholder)
    {
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, boundary), hydrationContent: "old"u8.ToArray());
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        CancellationToken token = deadline.Token;
        string path = Path.Combine(fixture.Root, OriginalSizePath);
        string retiredPath = Path.Combine(fixture.Root, "retired.bin");
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "size-owner", "revision-1");
        if (placeholder)
        {
            (await fixture.System.Root.CreatePlaceholdersAsync([
                CloudFilePlaceholderSpec.CreateBuilder(OriginalSizePath, identity, 3).WithInSyncState(true).Build(),
            ], cancellationToken: token)).ThrowIfAnyFailed();
            Assert.Equal("old"u8.ToArray(), await File.ReadAllBytesAsync(path, token));
            // Capture the resize after the placeholder is already out of sync so the
            // test pauses publication, independent of the timing of the native flag change.
            await fixture.System.GetFile(OriginalSizePath).UpdatePlaceholderAsync(
                CloudPlaceholderPatch.CreateBuilder().WithInSyncState(false).Build(), token);
        }
        else { await File.WriteAllTextAsync(path, "old", token); }
        LocalChangeSourceEvent size = placeholder
            ? await CaptureContentGrowthAsync(fixture.Root, OriginalSizePath, path, 42, token)
            : await CaptureSizeChangeAsync(fixture.Root, OriginalSizePath, path, token);
        Assert.Equal(placeholder, size.SizeChange!.Value.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder));
        if (placeholder)
        {
            CloudItemSnapshot resized = await fixture.System.GetFile(OriginalSizePath).InspectAsync(token);
            Assert.False(size.SizeChange.Value.PlaceholderState.HasFlag(CloudPlaceholderState.InSync));
            Assert.Equal(CloudSynchronizationState.NotInSync, resized.SynchronizationState);
            Assert.Equal(resized.Length, size.SizeChange.Value.Length);
            Assert.True(resized.ModifiedDataSize > 0);
        }
        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        Guid ownerId = identity.ItemId;
        if (!placeholder)
        {
            await source.EmitAsync(new(LocalChangeSourceAction.Created, OriginalSizePath));
            CloudOperationJournalEntry created = await WaitForSingleMetadataJournalEntryAsync(factory!.Store!, token);
            ownerId = Assert.IsType<Guid>(created.ItemId);
            await feed.AcknowledgeAsync([created.OperationId], token);
        }
        factory!.Armed = true;
        await source.EmitAsync(size);
        CloudOperationJournalEntry? provisional = null;
        CloudRemoteChangeBatch? remoteBatch = null;
        try
        {
            await factory.OutcomePaused.Task.WaitAsync(token);
            if (replace && placeholder)
            {
                CloudFile file = fixture.System.GetFile(OriginalSizePath);
                CloudItemSnapshot before = await file.InspectAsync(token);
                Assert.Equal(identity.Encode(), before.PlaceholderIdentity.ToArray());
                CloudPlaceholderIdentity revised = new(identity.ItemId, identity.RemoteId, "revision-2");
                Assert.Equal(0, ReplaceNativeIdentity(path, revised));
                CloudItemSnapshot after = await file.InspectAsync(token);
                Assert.NotNull(before.LocalBinding);
                Assert.Equal(before.LocalBinding, after.LocalBinding);
                Assert.Equal(revised.Encode(), after.PlaceholderIdentity.ToArray());
            }
            else if (replace)
            {
                File.Move(path, retiredPath);
                await File.WriteAllBytesAsync(path, new byte[4096], token);
            }
            if (boundary == "size-publication-committed")
            {
                provisional = await WaitForSingleMetadataJournalEntryAsync(factory.Store!, token);
                Assert.Equal(ownerId, provisional.ItemId);
                CloudLocalChangePage waiting = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
                Assert.False(waiting.RequiresFullRescan);
                Assert.Empty(waiting.Changes);
                Assert.True(waiting.HasMore);
                Assert.Equal(0, waiting.LastScannedSequence);
                await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeAsync([provisional.OperationId], token).AsTask());

                if (placeholder)
                {
                    CloudRemoteChange remote = new("remote-size", CloudRemoteChangeKind.FileUpsert, identity.RemoteId, "revision-3",
                        CloudItemKind.File, OriginalSizePath, ownerId, previousRemoteRevision: identity.RemoteRevision,
                        length: 4, metadata: CloudPlaceholderMetadata.CreateFileBuilder().Build());
                    remoteBatch = new("size-awaiting-validation", new byte[] { 7 }, [remote], new byte[] { 8 });
                    CloudRemoteApplyResult waitingRemote = await fixture.System.ApplyRemoteChangesAsync(remoteBatch, cancellationToken: token);
                    Assert.True(waitingRemote.RequiresRetry);
                    Assert.Equal(new byte[] { 7 }, waitingRemote.SafeCursor.ToArray());
                    CloudRemoteApplyEntryResult deferred = Assert.Single(waitingRemote.Entries);
                    Assert.Equal(CloudRemoteApplyEntryStatus.Failed, deferred.Status);
                    Assert.IsType<IOException>(deferred.Error);
                    Assert.Empty(waitingRemote.ConflictIds);
                    await using ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token);
                    Assert.Empty(await read.Conflicts.ListAsync(cancellationToken: token));
                    CloudRemoteBatchState progress = Assert.IsType<CloudRemoteBatchState>(
                        await read.RemoteBatches.GetAsync(remoteBatch.BatchId, token));
                    Assert.Equal(0, progress.AppliedEntryCount);
                    Assert.Equal(new byte[] { 7 }, progress.Cursor.ToArray());
                }
            }
        }
        finally { factory.ResumeOutcome.TrySetResult(); }

        CloudLocalChangeBatch published = await feed.ReadBatchAsync(token);
        Assert.Equal(replace, published.RequiresFullRescan);
        if (replace) { await WaitForMetadataRescanMarkerAsync(factory.Store!, token); }
        CloudOperationJournalEntry original = await WaitForSingleMetadataJournalEntryAsync(factory.Store!, token);
        if (provisional is not null)
        {
            Assert.Equal((provisional.OperationId, provisional.Sequence), (original.OperationId, original.Sequence));
        }
        Guid? expectedItemId = replace ? null : ownerId;
        Assert.Equal(expectedItemId, original.ItemId);
        Assert.Equal(CloudStateOperationKind.ContentUpdate, original.Kind);
        await using (ICloudStateTransaction transaction = await factory.Store!.BeginTransactionAsync(token))
        {
            CloudItemState retainedOwner = Assert.Single(await transaction.Items.ListSubtreeAsync(string.Empty, token));
            Assert.Equal((ownerId, OriginalSizePath), (retainedOwner.ItemId, retainedOwner.RelativePath));
            if (placeholder) { Assert.Equal(identity.RemoteRevision, retainedOwner.RemoteRevision); }
            Assert.Empty(await transaction.Conflicts.ListAsync(cancellationToken: token));
        }

        if (remoteBatch is not null && !replace)
        {
            // The same batch can now use the validated observation as evidence of real local work.
            while (true)
            {
                await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
                {
                    if (await read.Checkpoints.GetAsync(CloudLocalChangeFeed.SecurityValidationName(original.OperationId), token) is null)
                    {
                        break;
                    }
                }
                await Task.Delay(20, token);
            }
            CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(remoteBatch, cancellationToken: token);
            Assert.False(replay.RequiresRetry);
            Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
            CloudRemoteApplyEntryResult conflict = Assert.Single(replay.Entries);
            Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, conflict.Status);
            Assert.Equal(CloudRemoteConflictReason.Content, conflict.Conflict!.Reason);
            Assert.Single(replay.ConflictIds);
        }

        if (replace)
        {
            await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
            if (!placeholder)
            {
                Assert.Equal(new byte[4096], await File.ReadAllBytesAsync(path, token));
                Assert.Equal((byte)'o', (await File.ReadAllBytesAsync(retiredPath, token))[0]);
            }
        }
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        CloudLocalChange retained = Assert.Single(page.Changes);
        Assert.Equal((original.OperationId, original.Sequence, OriginalSizePath), (retained.OperationId, retained.Sequence, retained.RelativePath));
        Assert.Equal(expectedItemId, retained.ItemId);
        await feed.AcknowledgeAsync([retained.OperationId], token);
    }

    [Trait("Category", "AccessJournal")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedSizePublicationProtectsOriginalItemAfterDurableMove(bool reuseOldPath)
    {
        byte[] seed = "old"u8.ToArray();
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "size-publication-committed"),
            hydrationContent: seed);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        const string moved = "moved.bin";
        string original = fixture.File.RelativePath;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "moved-size-owner", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(original, identity, seed.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        Assert.Equal(seed, await File.ReadAllBytesAsync(fixture.File.FullPath, token));
        await fixture.File.SetInSyncAsync(false, cancellationToken: token);
        LocalChangeSourceEvent size = await CaptureContentGrowthAsync(fixture.Root, original, fixture.File.FullPath, 42, token);
        CloudItemSnapshot originalSnapshot = await fixture.File.InspectAsync(token);
        Assert.True(originalSnapshot.ModifiedDataSize > 0);
        Assert.NotNull(originalSnapshot.LocalBinding);

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        factory!.Armed = true;
        await source.EmitAsync(size);
        CloudPlaceholderIdentity successor = new(Guid.NewGuid(), "size-replacement-owner", "revision-1");
        CloudOperationJournalEntry staged;
        CloudFile movedFile = fixture.System.GetFile(moved);
        try
        {
            await factory.OutcomePaused.Task.WaitAsync(token);
            staged = await WaitForSingleMetadataJournalEntryAsync(factory.Store!, token);
            Assert.Equal(identity.ItemId, staged.ItemId);
            Assert.Equal(CloudStateOperationKind.ContentUpdate, staged.Kind);
            await fixture.File.MoveToAsync(fixture.System.Root, moved, cancellationToken: token);
            // Make the pending observation the only reason for the remote write to conflict.
            await movedFile.SetInSyncAsync(true, cancellationToken: token);
            if (reuseOldPath)
            {
                (await fixture.System.Root.CreatePlaceholdersAsync([
                    CloudFilePlaceholderSpec.CreateBuilder(original, successor, 0).WithInSyncState(true).Build(),
                ], cancellationToken: token)).ThrowIfAnyFailed();
            }
            await using ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token);
            Assert.Equal(moved, (await read.Items.GetByItemIdAsync(identity.ItemId, token))?.RelativePath);
            Assert.Equal(reuseOldPath ? successor.ItemId : (Guid?)null, (await read.Items.GetByRelativePathAsync(original, token))?.ItemId);
        }
        finally { factory.ResumeOutcome.TrySetResult(); }

        await WaitForMetadataRescanMarkerAsync(factory.Store!, token);
        Assert.Equal(CloudSynchronizationState.InSync, (await movedFile.InspectAsync(token)).SynchronizationState);
        CloudRemoteChange write = new("upsert", CloudRemoteChangeKind.FileUpsert, identity.RemoteId, "revision-2",
            CloudItemKind.File, moved, identity.ItemId, previousRemoteRevision: identity.RemoteRevision,
            length: seed.Length, metadata: CloudPlaceholderMetadata.CreateFileBuilder().Build());
        CloudRemoteApplyResult apply = await fixture.System.ApplyRemoteChangesAsync(
            new("upsert-after-size-validation", new byte[] { 7 }, [write], new byte[] { 8 }), cancellationToken: token);
        Assert.False(apply.RequiresRetry);
        Assert.Equal(new byte[] { 8 }, apply.SafeCursor.ToArray());
        CloudRemoteApplyEntryResult blocked = Assert.Single(apply.Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, blocked.Status);
        Assert.Equal(CloudRemoteConflictReason.Metadata, blocked.Conflict!.Reason);
        CloudItemSnapshot preserved = await movedFile.InspectAsync(token);
        Assert.Equal(originalSnapshot.LocalBinding, preserved.LocalBinding);
        Assert.Equal(identity.Encode(), preserved.PlaceholderIdentity.ToArray());
        Assert.Equal("old*"u8.ToArray(), await File.ReadAllBytesAsync(movedFile.FullPath, token));

        await using (ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Null(await read.Checkpoints.GetAsync(CloudLocalChangeFeed.SecurityValidationName(staged.OperationId), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationPathName(original), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(identity.ItemId), token));
            Assert.Null(await read.Checkpoints.GetAsync(RemoteMetadataIntent.PendingObservationItemName(successor.ItemId), token));
            CloudOperationJournalEntry retained = Assert.IsType<CloudOperationJournalEntry>(await read.Operations.GetAsync(staged.OperationId, token));
            Assert.Null(retained.ItemId);
            Assert.Equal((staged.Sequence, staged.Kind), (retained.Sequence, retained.Kind));
            Assert.Equal(staged.Payload.ToArray(), retained.Payload.ToArray());
        }

        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChange observation = Assert.Single((await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token)).Changes);
        Assert.Equal((staged.OperationId, staged.Sequence, original, (Guid?)null),
            (observation.OperationId, observation.Sequence, observation.RelativePath, observation.ItemId));
        await feed.AcknowledgeAsync([observation.OperationId], token);
    }

    [Trait("Category", "AccessJournal")]
    [Fact]
    public async Task OrdinarySizeObservationDoesNotReuseAnUnboundPlaceholderItem()
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        CancellationToken token = deadline.Token;
        string relativePath = fixture.File.RelativePath;
        string path = fixture.File.FullPath;
        string retiredPath = Path.Combine(fixture.Root, "retired.bin");
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "original-size-placeholder", "revision-1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(relativePath, identity, 4096).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        CloudItemState original;
        await using (ICloudStateTransaction transaction = await factory!.Store!.BeginTransactionAsync(token))
        {
            original = Assert.IsType<CloudItemState>(await transaction.Items.GetByRelativePathAsync(relativePath, token));
            Assert.Equal(identity.ItemId, original.ItemId);
            Assert.Null(original.LocalFileId);
        }

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        File.Move(path, retiredPath);
        await File.WriteAllTextAsync(path, "replacement", token);
        LocalChangeSourceEvent size = await CaptureSizeChangeAsync(fixture.Root, relativePath, path, token);
        Assert.False(size.SizeChange!.Value.PlaceholderState.HasFlag(CloudPlaceholderState.Placeholder));
        // Deliver Size before the name source has projected the replacement.
        await source.EmitAsync(size);

        CloudOperationJournalEntry observation = await WaitForSingleMetadataJournalEntryAsync(factory!.Store!, token);
        Assert.Equal(CloudStateOperationKind.ContentUpdate, observation.Kind);
        Assert.Null(observation.ItemId);
        await using (ICloudStateTransaction transaction = await factory.Store!.BeginTransactionAsync(token))
        {
            CloudItemState retained = Assert.IsType<CloudItemState>(await transaction.Items.GetByRelativePathAsync(relativePath, token));
            Assert.Equal((original.ItemId, original.RemoteId, original.RemoteRevision, original.LocalFileId, original.UpdatedAt),
                (retained.ItemId, retained.RemoteId, retained.RemoteRevision, retained.LocalFileId, retained.UpdatedAt));
        }

        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        CloudLocalChange change = Assert.Single(page.Changes);
        Assert.Equal((observation.OperationId, observation.Sequence, relativePath), (change.OperationId, change.Sequence, change.RelativePath));
        Assert.Null(change.ItemId);
        await feed.AcknowledgeAsync([change.OperationId], token);
        Assert.Empty(await AccessRowsAsync(factory));
        Assert.Equal("replacement"u8.ToArray(), (await File.ReadAllBytesAsync(path, token))[..11]);
        Assert.True(File.Exists(retiredPath));
    }
}
