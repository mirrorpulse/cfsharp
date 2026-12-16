using System.Diagnostics;

using CfSharp.Native;

using Microsoft.Data.Sqlite;

namespace CfSharp.IntegrationTests;

public sealed partial class RemoteRecreationTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task InlineResolutionReusesAuthorizedCreationAcrossRestart(bool directory, bool keepBoth, bool failProjection)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        CloudRemoteChange original = root.SuccessorBatch.Changes[0];
        CloudRemoteChange change = new(original.ChangeId, original.Kind, keepBoth ? "original-remote" : original.RemoteId,
            original.RemoteRevision, original.ItemKind, original.RelativePath, original.ItemId,
            previousRemoteRevision: keepBoth ? null : "missing-revision", length: original.Length, metadata: original.Metadata);
        CloudRemoteChangeBatch batch = new("successor", new byte[] { 2 }, [change], new byte[] { 3 });
        CopyResolver resolver = new(keepBoth);
        string actualPath = keepBoth ? "Docs\\copy" : root.Target;
        CloudItem item = directory ? root.FileSystem.GetDirectory(actualPath) : root.FileSystem.GetFile(actualPath);
        if (failProjection) { root.Factory.Boundary = "projection-before"; }
        try
        {
            CloudRemoteApplyResult initial = await root.FileSystem.ApplyRemoteChangesAsync(batch, new() { ConflictResolver = resolver });
            if (failProjection)
            {
                Assert.True(initial.RequiresRetry);
                Assert.Same(root.Factory.Error, Assert.Single(initial.Entries).Error);
            }
            else { AssertApplied(initial, batch); }
            Guid allocated = CloudPlaceholderIdentity.Decode((await item.InspectAsync()).PlaceholderIdentity.Span).ItemId;
            if (keepBoth) { Assert.NotEqual(root.SuccessorId, allocated); }
            else { Assert.Equal(root.SuccessorId, allocated); }
            Assert.Equal(1, resolver.Calls);
            await root.RestartAsync();
            item = directory ? root.FileSystem.GetDirectory(actualPath) : root.FileSystem.GetFile(actualPath);
            CloudRemoteApplyResult replay = await root.FileSystem.ApplyRemoteChangesAsync(batch);
            Assert.False(replay.RequiresRetry);
            Assert.Equal(failProjection ? CloudRemoteApplyEntryStatus.Applied : CloudRemoteApplyEntryStatus.AlreadyApplied,
                Assert.Single(replay.Entries).Status);
            Assert.Equal(allocated, CloudPlaceholderIdentity.Decode((await item.InspectAsync()).PlaceholderIdentity.Span).ItemId);
            Assert.Equal(1, resolver.Calls);
            await using ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync();
            Assert.True((await verify.Items.GetByItemIdAsync(root.OriginalId))!.IsTombstone);
            Assert.Equal(allocated, (await verify.Items.GetByRelativePathAsync(actualPath))!.ItemId);
            Assert.Empty(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix));
            Assert.NotNull(await verify.Checkpoints.GetAsync(RemoteCreationIntent.IdentityConflictName(batch.BatchId, 0)));
            Assert.Equal(0, root.Reads);
        }
        finally
        {
            if (keepBoth && (File.Exists(Path.Combine(root.FileSystem.SyncRootPath, actualPath)) ||
                Directory.Exists(Path.Combine(root.FileSystem.SyncRootPath, actualPath))))
            {
                await item.DeleteAsync();
            }
        }
    }

    private sealed class CopyResolver(bool keepBoth) : ICloudRemoteConflictResolver
    {
        internal int Calls { get; private set; }
        public ValueTask<CloudRemoteConflictResolution> ResolveAsync(CloudRemoteConflict conflict, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(keepBoth ? new(CloudRemoteConflictDecision.KeepBoth, "Docs\\copy") :
                new CloudRemoteConflictResolution(CloudRemoteConflictDecision.KeepRemote));
        }
    }

    [Theory]
    [InlineData(false, "directory", "prepare-after")]
    [InlineData(true, "directory", "prepare-after")]
    [InlineData(false, "file", "prepare-after")]
    [InlineData(true, "missing", "prepare-after")]
    [InlineData(false, "directory", "native-before")]
    [InlineData(true, "directory", "native-after")]
    public async Task ChangedParentAcrossReopenSettlesOnlyUnstartedSuccessor(bool directory, string replacement, string boundary)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        root.Factory.Boundary = boundary;
        Assert.True((await root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch)).RequiresRetry);
        bool attempted = boundary != "prepare-after";
        CloudStateCheckpoint preparation;
        await using (ICloudStateTransaction capture = await root.Factory.Store!.BeginTransactionAsync())
        {
            preparation = Assert.Single(await capture.Checkpoints.ListAsync(RemoteCreationIntent.Prefix));
            Assert.Equal(attempted, RemoteCreationIntent.Decode(preparation.Value).NativeCreateStarted);
        }
        string parent = Path.Combine(root.FileSystem.SyncRootPath, "Docs");
        string retained = Path.Combine(root.FileSystem.SyncRootPath, "retained-parent");
        Directory.Move(parent, retained);
        string marker = replacement == "directory" ? Path.Combine(parent, "local.txt") : parent;
        if (replacement == "directory") { Directory.CreateDirectory(parent); }
        const string markerContent = "local replacement";
        if (replacement != "missing") { await File.WriteAllTextAsync(marker, markerContent); }
        try
        {
            await root.RestartAsync();
            await using CloudLocalChangeFeed feed = root.FileSystem.CreateLocalChangeFeed();
            await feed.StartAsync();
            Assert.True((await feed.BeginScanAsync()).RequiresFullRescan);
            await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), CancellationToken.None).AsTask());
            CloudRemoteApplyResult replay = await root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch);
            CloudRemoteApplyEntryResult entry = Assert.Single(replay.Entries);
            Assert.False(Path.Exists(Path.Combine(parent, "recreated")));
            Assert.Equal(attempted, Path.Exists(Path.Combine(retained, "recreated")));
            if (replacement != "missing") { Assert.Equal(markerContent, await File.ReadAllTextAsync(marker)); }
            else { Assert.False(Path.Exists(parent)); }

            await using (ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync())
            {
                Assert.True((await verify.Items.GetByItemIdAsync(root.OriginalId))!.IsTombstone);
                if (attempted)
                {
                    Assert.True(replay.RequiresRetry);
                    Assert.Equal(0, replay.AppliedEntryCount);
                    Assert.IsType<IOException>(entry.Error);
                    Assert.Equal(preparation.Value.ToArray(), Assert.Single(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix)).Value.ToArray());
                    Assert.Empty(replay.ConflictIds);
                }
                else
                {
                    Assert.False(replay.RequiresRetry);
                    Assert.Equal(1, replay.AppliedEntryCount);
                    Assert.Equal(root.SuccessorBatch.FinalCursor.ToArray(), replay.SafeCursor.ToArray());
                    Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, entry.Status);
                    Assert.Equal(CloudRemoteConflictReason.PathCollision, entry.Conflict!.Reason);
                    Assert.NotNull(await verify.Conflicts.GetAsync(Assert.Single(replay.ConflictIds)));
                    Assert.Empty(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix));
                }
            }

            if (attempted)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), CancellationToken.None).AsTask());
            }
            else
            {
                await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), CancellationToken.None);
                Assert.False((await feed.BeginScanAsync()).RequiresFullRescan);
            }
        }
        finally
        {
            if (replacement != "missing") { File.Delete(marker); }
            if (replacement == "directory") { Directory.Delete(parent); }
            Directory.Move(retained, parent);
        }
    }

    [Theory]
    [InlineData(false, "prepare-after", false)]
    [InlineData(true, "native-before", false)]
    [InlineData(false, "projection-before", false)]
    [InlineData(true, "outcome-before", false)]
    [InlineData(false, "prepare-after", true)]
    [InlineData(true, "prepare-after", true)]
    public async Task ReconcileCreationWhenPreparedPathHasAnExternalJunction(bool directory, string boundary, bool replaceLeaf)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudRemoteChangeBatch batch = root.SuccessorBatch;
        CloudRemoteChange change = Assert.Single(batch.Changes);
        string intentName = RemoteCreationIntent.Name(change);
        root.Factory.Boundary = boundary;
        if (boundary == "outcome-before")
        {
            Assert.Same(root.Factory.Error, await Assert.ThrowsAsync<IOException>(() =>
                root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token).AsTask()));
        }
        else { Assert.True((await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token)).RequiresRetry); }

        CloudStateCheckpoint preparation;
        await using (ICloudStateTransaction read = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            preparation = Assert.IsType<CloudStateCheckpoint>(await read.Checkpoints.GetAsync(intentName, token));
            RemoteCreationIntent intent = RemoteCreationIntent.Decode(preparation.Value);
            Assert.Equal(boundary != "prepare-after", intent.NativeCreateStarted);
            Assert.Equal(boundary is "projection-before" or "outcome-before", intent.CreatedObject is not null);
        }

        string syncRoot = root.FileSystem.SyncRootPath;
        string junctionPath = Path.Combine(syncRoot, replaceLeaf ? root.Target : "Docs");
        string moved = Path.Combine(syncRoot, "retained-parent");
        string area = Path.GetDirectoryName(syncRoot)!;
        string outside = Path.Combine(area, "outside");
        string staging = Path.Combine(area, "junction-staging");
        Directory.CreateDirectory(outside);
        string outsideLeaf = Path.Combine(outside, Path.GetFileName(root.Target));
        byte[] outsideBytes = [11, 22, 33];
        await File.WriteAllBytesAsync(outsideLeaf, outsideBytes, token);
        ProcessStartInfo start = new("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "/c", "mklink", "/J", staging, outside }) { start.ArgumentList.Add(argument); }
        using (Process junction = Process.Start(start)!)
        {
            await junction.WaitForExitAsync(token);
            Assert.Equal(0, junction.ExitCode);
        }
        if (!replaceLeaf) { Directory.Move(junctionPath, moved); }
        bool linked = false;
        try
        {
            Directory.Move(staging, junctionPath);
            linked = true;
            await root.RestartAsync();
            Assert.Throws<ArgumentException>(() => root.FileSystem.GetFile(root.Target));
            if (replaceLeaf)
            {
                CloudRemoteApplyResult replay = await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token);
                Assert.True(replay.RequiresRetry);
                Assert.Equal(batch.InitialCursor.ToArray(), replay.SafeCursor.ToArray());
                Assert.Empty(replay.ConflictIds);
                Assert.IsType<ArgumentException>(Assert.Single(replay.Entries).Error);
            }
            await using CloudLocalChangeFeed feed = root.FileSystem.CreateLocalChangeFeed(null, new RecreationSource());
            await feed.StartAsync(token);
            Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
            await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token).AsTask());

            CloudRemoteApplyResult closed = await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token);
            Assert.False(closed.RequiresRetry);
            Assert.Equal(batch.FinalCursor.ToArray(), closed.SafeCursor.ToArray());
            Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, Assert.Single(closed.Entries).Conflict?.Reason);
            Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied, Assert.Single(
                (await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token)).Entries).Status);
            await using (ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync(token))
            {
                Assert.NotNull(await verify.Conflicts.GetAsync(Assert.Single(closed.ConflictIds), token));
                Assert.Null(await verify.Checkpoints.GetAsync(intentName, token));
                CloudStateCheckpoint archived = Assert.IsType<CloudStateCheckpoint>(await verify.Checkpoints.GetAsync(
                    RemoteCreationIntent.ReconciledName(change), token));
                Assert.Equal(preparation.Value.ToArray(), archived.Value.ToArray());
                Assert.NotNull(await verify.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledItemName(root.SuccessorId), token));
                Assert.NotNull(await verify.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledRemoteName(change.RemoteId), token));
            }
            await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
            Assert.False((await feed.BeginScanAsync(token)).RequiresFullRescan);
            Assert.Equal(outsideBytes, await File.ReadAllBytesAsync(outsideLeaf, token));
            Assert.Equal(outside, new DirectoryInfo(junctionPath).ResolveLinkTarget(true)!.FullName);
            if (!replaceLeaf)
            {
                Assert.Equal(boundary != "prepare-after", Path.Exists(Path.Combine(moved, Path.GetFileName(root.Target))));
            }
            Assert.Equal(0, root.Reads);
        }
        finally
        {
            if (linked) { Directory.Delete(junctionPath); }
            else { Directory.Delete(staging); }
            if (!replaceLeaf) { Directory.Move(moved, junctionPath); }
        }
    }

    [Theory]
    [InlineData(false, "prepare-before")]
    [InlineData(true, "prepare-before")]
    [InlineData(false, "prepare-after")]
    [InlineData(true, "prepare-after")]
    [InlineData(false, "native-after")]
    [InlineData(true, "native-after")]
    [InlineData(false, "projection-before")]
    [InlineData(true, "projection-before")]
    [InlineData(false, "projection-after")]
    [InlineData(true, "projection-after")]
    [InlineData(false, "outcome-before")]
    [InlineData(true, "outcome-before")]
    [InlineData(false, "outcome-after")]
    [InlineData(true, "outcome-after")]
    public async Task InterruptedSuccessorUsesOriginalIdentityAcrossOfficialStoreReopen(bool directory, string boundary)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        root.Factory.Boundary = boundary;
        if (boundary.StartsWith("outcome", StringComparison.Ordinal))
        {
            Assert.Same(root.Factory.Error, await Assert.ThrowsAsync<IOException>(() => root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch).AsTask()));
        }
        else
        {
            CloudRemoteApplyResult failed = await root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch);
            Assert.True(failed.RequiresRetry);
            Assert.Equal(0, failed.AppliedEntryCount);
            Assert.Equal(new byte[] { 2 }, failed.SafeCursor.ToArray());
            Assert.Same(root.Factory.Error, Assert.Single(failed.Entries).Error);
        }
        Assert.Equal(1, root.Factory.Faults);
        await root.RestartAsync();
        CloudRemoteApplyResult replay = await root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch);
        Assert.False(replay.RequiresRetry);
        Assert.Equal(1, replay.AppliedEntryCount);
        Assert.Equal(new byte[] { 3 }, replay.SafeCursor.ToArray());
        await root.AssertGenerationsAsync();
        await using ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync();
        Assert.Empty(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix));
        Assert.Equal(root.SuccessorBatch.Fingerprint.ToArray(), (await verify.RemoteBatches.GetAsync("successor"))!.Fingerprint.ToArray());
    }

    [Theory]
    [InlineData(false, true, true, "none")]
    [InlineData(true, true, true, "none")]
    [InlineData(false, true, false, "none")]
    [InlineData(true, false, true, "none")]
    [InlineData(false, true, false, "leaf")]
    [InlineData(true, false, true, "leaf")]
    [InlineData(true, true, true, "parent")]
    [InlineData(false, true, false, "direct")]
    [InlineData(true, false, true, "direct")]
    [InlineData(false, true, false, "replacement-parent")]
    [InlineData(true, false, true, "replacement-parent-then-leaf")]
    public async Task ReconcileUnstartedCreationWithAnOverlappingPlaceholder(bool directory, bool sameItem, bool sameRemote, string movement)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        CloudRemoteChangeBatch batch = root.SuccessorBatch;
        string name = RemoteCreationIntent.Name(batch.Changes[0]);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));
        CancellationToken token = deadline.Token;
        root.Factory.Boundary = "prepare-after";
        Assert.True((await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token)).RequiresRetry);
        Assert.False((await root.Item.InspectAsync(token)).Exists);
        await Assert.ThrowsAsync<InvalidOperationException>(() => root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token).AsTask());
        string rootPath = root.FileSystem.SyncRootPath;
        if (movement is "replacement-parent" or "replacement-parent-then-leaf")
        {
            string parent = Path.Combine(rootPath, "Docs");
            Directory.Move(parent, Path.Combine(rootPath, "retained-original-parent"));
            Directory.CreateDirectory(parent);
        }
        CloudPlaceholderIdentity occupant = new(sameItem ? root.SuccessorId : Guid.NewGuid(),
            sameRemote ? "successor-remote" : "other-remote", "local-revision");
        CreateNativeOccupant(root, occupant);
        await root.RestartAsync();
        CloudItemSnapshot before = await root.Item.InspectAsync(token);
        Assert.NotNull(before.LocalBinding);
        Assert.Equal(occupant.Encode(), before.PlaceholderIdentity.ToArray());

        Guid operationId = Guid.NewGuid();
        long sequence;
        await using (ICloudStateTransaction seed = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            RemoteCreationIntent retained = RemoteCreationIntent.Decode(Assert.IsType<CloudStateCheckpoint>(
                await seed.Checkpoints.GetAsync(name, token)).Value);
            Assert.False(retained.NativeCreateStarted);
            Assert.Null(retained.CreatedObject);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            CloudOperationJournalEntry queued = await seed.Operations.EnqueueAsync(new(operationId, CloudStateOperationKind.Create, null,
                new LocalChangePayload("local-pending.bin", null, false, now).Encode(), now), token);
            sequence = queued.Sequence;
            await seed.CommitAsync(token);
        }

        if (movement != "direct")
        {
            CloudRemoteApplyResult failed = await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token);
            Assert.True(failed.RequiresRetry);
            Assert.Equal(batch.InitialCursor.ToArray(), failed.SafeCursor.ToArray());
            Assert.Empty(failed.ConflictIds);
            Assert.Contains(nameof(CloudFileSystem.ReconcileRemoteCreationAsync),
                Assert.IsType<IOException>(Assert.Single(failed.Entries).Error).Message);
            await using ICloudStateTransaction read = await root.Factory.Store!.BeginTransactionAsync(token);
            RemoteCreationIntent pending = RemoteCreationIntent.Decode(Assert.IsType<CloudStateCheckpoint>(
                await read.Checkpoints.GetAsync(name, token)).Value);
            Assert.False(pending.NativeCreateStarted);
            Assert.Null(pending.CreatedObject);
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledItemName(pending.Identity.ItemId), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledRemoteName(pending.Identity.RemoteId), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledItemName(occupant.ItemId), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledRemoteName(occupant.RemoteId), token));
        }

        string occupantPath = root.Target;
        if (movement is "parent" or "leaf" or "replacement-parent-then-leaf")
        {
            if (movement == "parent")
            {
                Directory.Move(Path.Combine(rootPath, "Docs"), Path.Combine(rootPath, "relocated-parent"));
                Directory.CreateDirectory(Path.Combine(rootPath, "Docs"));
                occupantPath = Path.Combine("relocated-parent", Path.GetFileName(root.Target));
            }
            else
            {
                occupantPath = "relocated-occupant";
                if (directory) { Directory.Move(Path.Combine(rootPath, root.Target), Path.Combine(rootPath, occupantPath)); }
                else { File.Move(Path.Combine(rootPath, root.Target), Path.Combine(rootPath, occupantPath)); }
            }
            await root.RestartAsync();
            CloudRemoteApplyResult replay = await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token);
            Assert.False(Path.Exists(Path.Combine(rootPath, root.Target)));
            Assert.True(replay.RequiresRetry);
            Assert.Equal(batch.InitialCursor.ToArray(), replay.SafeCursor.ToArray());
            Assert.Contains(nameof(CloudFileSystem.ReconcileRemoteCreationAsync), Assert.IsType<IOException>(Assert.Single(replay.Entries).Error).Message);
        }

        await using CloudLocalChangeFeed feed = root.FileSystem.CreateLocalChangeFeed();
        await feed.StartAsync(token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token).AsTask());

        CloudRemoteApplyResult closed = await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token);
        Guid conflictId = Assert.Single(closed.ConflictIds);
        Assert.False(closed.RequiresRetry);
        Assert.Equal(batch.FinalCursor.ToArray(), closed.SafeCursor.ToArray());
        Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, Assert.Single(closed.Entries).Conflict!.Reason);
        Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied,
            Assert.Single((await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token)).Entries).Status);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, (await root.FileSystem.ResolveRemoteConflictAsync(conflictId,
            new(CloudRemoteConflictDecision.KeepRemote), token)).Status);
        await using (ICloudStateTransaction read = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Null(await read.Items.GetByItemIdAsync(root.SuccessorId, token));
            Assert.True((await read.Items.GetByItemIdAsync(root.OriginalId, token))!.IsTombstone);
            Assert.Null(await read.Checkpoints.GetAsync(name, token));
            RemoteCreationIntent archived = RemoteCreationIntent.Decode(Assert.IsType<CloudStateCheckpoint>(
                await read.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledName(batch.Changes[0]), token)).Value);
            Assert.False(archived.NativeCreateStarted);
            Assert.Null(archived.CreatedObject);
        }
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangeScan scan = await feed.BeginScanAsync(token);
        Assert.False(scan.RequiresFullRescan);
        CloudLocalChangePage page = await feed.ReadPageAsync(scan, 0, 10, token);
        CloudLocalChange local = Assert.Single(page.Changes, change => change.OperationId == operationId);
        Assert.Equal(sequence, local.Sequence);
        await feed.AcknowledgeAsync([operationId], token);

        Assert.Equal(CloudRemoteConflictDismissalStatus.Dismissed, await root.FileSystem.DismissRemoteConflictAsync(conflictId, token));
        CloudRemoteChangeBatch other = root.Birth("duplicate", root.SuccessorId, "successor-remote", "v4", 7, 3, 4, "duplicate");
        CloudRemoteApplyEntryResult rejected = Assert.Single((await root.FileSystem.ApplyRemoteChangesAsync(other, cancellationToken: token)).Entries);
        Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, rejected.Conflict!.Reason);
        Assert.False(Path.Exists(Path.Combine(root.FileSystem.SyncRootPath, "duplicate")));
        if (!sameItem || !sameRemote)
        {
            // Share only the untracked occupant's key which the original preparation did not contain.
            CloudRemoteChangeBatch alias = root.Birth("occupant-alias", sameItem ? Guid.NewGuid() : occupant.ItemId,
                sameRemote ? "new-remote" : occupant.RemoteId, "v4", 7, 4, 5, "occupant-alias");
            CloudRemoteApplyEntryResult aliasResult = Assert.Single((await root.FileSystem.ApplyRemoteChangesAsync(
                alias, cancellationToken: token)).Entries);
            Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, aliasResult.Status);
            Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, aliasResult.Conflict!.Reason);
            Assert.False(Path.Exists(Path.Combine(root.FileSystem.SyncRootPath, "occupant-alias")));
        }
        CloudItem currentOccupant = directory ? root.FileSystem.GetDirectory(occupantPath) : root.FileSystem.GetFile(occupantPath);
        CloudItemSnapshot after = await currentOccupant.InspectAsync(token);
        Assert.Equal(before.LocalBinding, after.LocalBinding);
        Assert.Equal(occupant.Encode(), after.PlaceholderIdentity.ToArray());
        Assert.Equal(0, root.Reads);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ResegmentedBatchCannotConsumeTheOriginalCreationPreparation(bool originalHasPrefix, bool resegmentedHasPrefix)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory: originalHasPrefix || resegmentedHasPrefix);
        CloudRemoteChangeBatch successor = root.SuccessorBatch;
        CloudRemoteChange change = Assert.Single(successor.Changes);
        CloudRemoteChange prefix = new("prefix", CloudRemoteChangeKind.MetadataUpdate, "prefix-remote", "v1",
            CloudItemKind.File, "prefix", metadata: CloudPlaceholderMetadata.CreateFileBuilder().Build());
        CloudRemoteChangeBatch original = originalHasPrefix
            ? new(successor.BatchId, successor.InitialCursor, [prefix, change], successor.FinalCursor)
            : successor;
        int originalIndex = originalHasPrefix ? 1 : 0;
        root.Factory.Boundary = "native-before";
        CloudRemoteApplyResult interrupted = await root.FileSystem.ApplyRemoteChangesAsync(original);
        Assert.True(interrupted.RequiresRetry);
        Assert.Equal(originalIndex, interrupted.AppliedEntryCount);
        CloudItemSnapshot before = await root.Item.InspectAsync();
        Assert.NotNull(before.LocalBinding);
        string name = RemoteCreationIntent.Name(change);
        byte[] preparation;
        await using (ICloudStateTransaction capture = await root.Factory.Store!.BeginTransactionAsync())
        {
            preparation = Assert.IsType<CloudStateCheckpoint>(await capture.Checkpoints.GetAsync(name)).Value.ToArray();
            RemoteCreationBatchOwner owner = Assert.IsType<RemoteCreationBatchOwner>(RemoteCreationIntent.Decode(preparation).BatchOwner);
            Assert.Equal(originalIndex, owner.EntryIndex);
            Assert.Equal(original.Fingerprint.ToArray(), owner.Fingerprint);
        }
        await root.RestartAsync();

        CloudRemoteChangeBatch resegmented = new("resegmented", original.InitialCursor,
            resegmentedHasPrefix ? [prefix, change] : [change], new byte[] { 4 });
        int index = resegmentedHasPrefix ? 1 : 0;
        CloudRemoteApplyResult foreignReplay = await root.FileSystem.ApplyRemoteChangesAsync(resegmented);
        Assert.True(foreignReplay.RequiresRetry);
        Assert.Equal(index, foreignReplay.AppliedEntryCount);
        Assert.Contains("original batch", Assert.IsType<IOException>(foreignReplay.Entries[index].Error).Message);
        IOException rejected = await Assert.ThrowsAsync<IOException>(() =>
            root.FileSystem.ReconcileRemoteCreationAsync(resegmented, index).AsTask());
        Assert.Contains("original batch", rejected.Message);
        await using (ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync())
        {
            Assert.Equal(preparation, Assert.IsType<CloudStateCheckpoint>(await verify.Checkpoints.GetAsync(name)).Value.ToArray());
            Assert.Null(await verify.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledName(change)));
            CloudRemoteBatchState foreign = Assert.IsType<CloudRemoteBatchState>(await verify.RemoteBatches.GetAsync(resegmented.BatchId));
            Assert.Equal(index, foreign.AppliedEntryCount);
            Assert.Equal(foreignReplay.SafeCursor.ToArray(), foreign.Cursor.ToArray());
        }

        CloudRemoteApplyResult closed = await root.FileSystem.ReconcileRemoteCreationAsync(original, originalIndex);
        Assert.False(closed.RequiresRetry);
        Assert.Equal(original.FinalCursor.ToArray(), closed.SafeCursor.ToArray());
        Assert.Single(closed.ConflictIds);
        Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, closed.Entries[originalIndex].Conflict!.Reason);
        CloudItemSnapshot after = await root.Item.InspectAsync();
        Assert.Equal(before.LocalBinding, after.LocalBinding);
        Assert.Equal(before.PlaceholderIdentity.ToArray(), after.PlaceholderIdentity.ToArray());
    }

    [Theory]
    [InlineData(false, true, "native-before")]
    [InlineData(true, false, "native-before")]
    [InlineData(false, false, "legacy")]
    [InlineData(true, true, "native-after")]
    [InlineData(false, false, "prepare-after")]
    public async Task PendingCreationReservesItsIdentityAcrossChangeIds(bool directory, bool shareItemId, string boundary)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        CloudRemoteChangeBatch original = root.SuccessorBatch;
        CloudRemoteChange change = Assert.Single(original.Changes);
        string name = RemoteCreationIntent.Name(change);
        root.Factory.Boundary = boundary == "legacy" ? "native-before" : boundary;
        Assert.True((await root.FileSystem.ApplyRemoteChangesAsync(original)).RequiresRetry);
        CloudItemSnapshot originalObject = await root.Item.InspectAsync();
        Assert.Equal(boundary != "prepare-after", originalObject.Exists);
        byte[] preparation;
        await using (ICloudStateTransaction capture = await root.Factory.Store!.BeginTransactionAsync())
        {
            CloudStateCheckpoint record = Assert.IsType<CloudStateCheckpoint>(await capture.Checkpoints.GetAsync(name));
            RemoteCreationIntent intent = RemoteCreationIntent.Decode(record.Value);
            Assert.Equal(boundary == "native-after", intent.CreatedObject is not null);
            if (boundary == "legacy")
            {
                intent = intent with { NativeCreateStarted = null, BatchOwner = null };
                await capture.Checkpoints.UpsertAsync(new(name, intent.Encode(), record.UpdatedAt));
                await capture.CommitAsync();
            }
            preparation = intent.Encode();
        }
        await root.RestartAsync();

        const string otherPath = "other-creation";
        CloudRemoteChangeBatch other = root.Birth("other-change", shareItemId ? root.SuccessorId : Guid.NewGuid(),
            shareItemId ? "different-remote" : change.RemoteId, "v4", 7, 2, 4, otherPath);
        string otherFullPath = Path.Combine(root.FileSystem.SyncRootPath, otherPath);
        CloudRemoteApplyResult deferred = await root.FileSystem.ApplyRemoteChangesAsync(other,
            new CloudRemoteApplyOptions { PreserveUnsynchronizedLocalContent = false });
        Assert.True(deferred.RequiresRetry);
        Assert.Equal(other.InitialCursor.ToArray(), deferred.SafeCursor.ToArray());
        Assert.Equal(0, deferred.AppliedEntryCount);
        Assert.Empty(deferred.ConflictIds);
        Assert.IsType<IOException>(Assert.Single(deferred.Entries).Error);
        Assert.False(Path.Exists(otherFullPath));
        await using (ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync())
        {
            CloudStateCheckpoint stillPending = Assert.Single(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix));
            Assert.Equal(name, stillPending.Name);
            Assert.Equal(preparation, stillPending.Value.ToArray());
            Assert.Equal(0, (await verify.RemoteBatches.GetAsync(original.BatchId))!.AppliedEntryCount);
        }

        if (boundary is "native-before" or "legacy")
        {
            CloudRemoteApplyResult closed = await root.FileSystem.ReconcileRemoteCreationAsync(original, 0);
            Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, Assert.Single(closed.Entries).Conflict!.Reason);
            Assert.Equal(original.FinalCursor.ToArray(), closed.SafeCursor.ToArray());
        }
        else
        {
            AssertApplied(await root.FileSystem.ApplyRemoteChangesAsync(original), original);
        }
        CloudRemoteApplyResult next = await root.FileSystem.ApplyRemoteChangesAsync(other);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, Assert.Single(next.Entries).Status);
        Assert.Equal(other.FinalCursor.ToArray(), next.SafeCursor.ToArray());
        Assert.False(Path.Exists(otherFullPath));
        CloudItemSnapshot after = await root.Item.InspectAsync();
        Assert.True(after.Exists);
        if (originalObject.Exists)
        {
            Assert.Equal(originalObject.LocalBinding, after.LocalBinding);
            Assert.Equal(originalObject.PlaceholderIdentity.ToArray(), after.PlaceholderIdentity.ToArray());
        }
        Assert.Equal(0, root.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplayedPreparationRechecksOtherCreationsBeforeCallingWindows(bool shareItemId)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory: false);
        CloudRemoteChangeBatch original = root.SuccessorBatch;
        root.Factory.Boundary = "native-before";
        Assert.True((await root.FileSystem.ApplyRemoteChangesAsync(original)).RequiresRetry);
        string otherPath = Path.Combine("Docs", "other-creation");
        CloudRemoteChangeBatch other = root.Birth("other-change", shareItemId ? root.SuccessorId : Guid.NewGuid(),
            shareItemId ? "different-remote" : original.Changes[0].RemoteId, "v4", 7, 2, 4, otherPath);
        CloudRemoteChange change = Assert.Single(other.Changes);
        byte[] pendingOther;
        await using (ICloudStateTransaction seed = await root.Factory.Store!.BeginTransactionAsync())
        {
            RemoteCreationIntent active = RemoteCreationIntent.Decode(
                Assert.Single(await seed.Checkpoints.ListAsync(RemoteCreationIntent.Prefix)).Value);
            RemoteCreationIntent unstarted = active with
            {
                RelativePath = otherPath,
                Identity = new(change.ItemId!.Value, change.RemoteId, change.RemoteRevision),
                Fingerprint = RemoteCreationIntent.GetFingerprint(change),
                NativeCreateStarted = false,
                BatchOwner = new(0, other.Fingerprint.ToArray()),
            };
            pendingOther = unstarted.Encode();
            await seed.Checkpoints.UpsertAsync(new(RemoteCreationIntent.Name(change), pendingOther, DateTimeOffset.UtcNow));
            await seed.CommitAsync();
        }
        await root.RestartAsync();

        CloudRemoteApplyResult replay = await root.FileSystem.ApplyRemoteChangesAsync(other);
        Assert.True(replay.RequiresRetry);
        Assert.Equal(other.InitialCursor.ToArray(), replay.SafeCursor.ToArray());
        Assert.IsType<IOException>(Assert.Single(replay.Entries).Error);
        Assert.False(Path.Exists(Path.Combine(root.FileSystem.SyncRootPath, otherPath)));
        await using (ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync())
        {
            CloudStateCheckpoint pending = Assert.IsType<CloudStateCheckpoint>(
                await verify.Checkpoints.GetAsync(RemoteCreationIntent.Name(change)));
            Assert.Equal(pendingOther, pending.Value.ToArray());
        }
        Assert.Single((await root.FileSystem.ReconcileRemoteCreationAsync(original, 0)).ConflictIds);
        Assert.Single((await root.FileSystem.ReconcileRemoteCreationAsync(other, 0)).ConflictIds);
        await using ICloudStateTransaction complete = await root.Factory.Store!.BeginTransactionAsync();
        Assert.Empty(await complete.Checkpoints.ListAsync(RemoteCreationIntent.Prefix));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostNativeReceiptDoesNotAdoptAnUnprovenMatchingPlaceholder(bool directory)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        root.Factory.Boundary = "native-before";
        Assert.True((await root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch)).RequiresRetry);
        Assert.Equal(root.SuccessorId, (await root.InspectNativeIdentityAsync()).ItemId);
        await root.RestartAsync();
        CloudRemoteApplyResult replay = await root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch);
        Assert.True(replay.RequiresRetry);
        Assert.Equal(0, replay.AppliedEntryCount);
        Assert.IsType<IOException>(Assert.Single(replay.Entries).Error);
        await using ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync();
        RemoteCreationIntent intent = RemoteCreationIntent.Decode(Assert.Single(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix)).Value);
        Assert.Equal(root.SuccessorId, intent.Identity.ItemId);
        Assert.Null(intent.CreatedObject);
        Assert.Null(await verify.Items.GetByItemIdAsync(root.SuccessorId));
        Assert.True((await verify.Items.GetByItemIdAsync(root.OriginalId))!.IsTombstone);
    }

    [Theory]
    [InlineData(false, "none")]
    [InlineData(true, "none")]
    [InlineData(false, "prepare-after")]
    [InlineData(true, "prepare-after")]
    [InlineData(false, "native-after")]
    [InlineData(true, "native-after")]
    public async Task CancellationKeepsSuccessorEvidenceWithoutPublishingAnUnsafeCursor(bool directory, string boundary)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        using CancellationTokenSource cancellation = new();
        if (boundary == "none") { cancellation.Cancel(); }
        else
        {
            root.Factory.Boundary = boundary;
            root.Factory.AtBoundary = cancellation.Cancel;
            root.Factory.ThrowAtBoundary = false;
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => root.FileSystem.ApplyRemoteChangesAsync(
            root.SuccessorBatch, cancellationToken: cancellation.Token).AsTask());
        await using (ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync())
        {
            Assert.True((await verify.Items.GetByItemIdAsync(root.OriginalId))!.IsTombstone);
            Assert.True((await verify.RemoteBatches.GetAsync("successor"))?.AppliedEntryCount is null or 0);
        }
        await root.RestartAsync();
        AssertApplied(await root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch), root.SuccessorBatch);
        await root.AssertGenerationsAsync();
    }

    [Theory]
    [InlineData(false, false, "missing", false)]
    [InlineData(true, false, "copied", false)]
    [InlineData(false, true, "copied", false)]
    [InlineData(true, true, "missing", false)]
    [InlineData(false, true, "ordinary", false)]
    [InlineData(false, false, "timestamp", false)]
    [InlineData(false, true, "timestamp", false)]
    [InlineData(false, false, "shared-item", false)]
    [InlineData(true, false, "shared-remote", false)]
    [InlineData(false, false, "shared-item", true)]
    [InlineData(true, false, "shared-remote", true)]
    public async Task ReconcileCreationAfterOriginalPlaceholderChanges(bool directory, bool projected, string target, bool lostReceipt)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));
        CancellationToken token = deadline.Token;
        CloudRemoteChangeBatch batch = root.SuccessorBatch;
        CloudRemoteChange change = Assert.Single(batch.Changes);
        root.Factory.Boundary = lostReceipt ? "native-before" : projected ? "outcome-before" : "projection-before";
        if (projected)
        {
            Assert.Same(root.Factory.Error, await Assert.ThrowsAsync<IOException>(() =>
                root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token).AsTask()));
        }
        else
        {
            Assert.True((await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token)).RequiresRetry);
        }

        CloudItemSnapshot original = await root.Item.InspectAsync(token);
        Assert.NotNull(original.LocalBinding);
        if (!lostReceipt)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token).AsTask());
        }
        string name = RemoteCreationIntent.Name(change);
        CloudStateCheckpoint preparation;
        CloudItemState? previousProjection;
        CloudOperationJournalEntry observation;
        await using (ICloudStateTransaction seed = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            preparation = Assert.IsType<CloudStateCheckpoint>(await seed.Checkpoints.GetAsync(name, token));
            RemoteCreationIntent intent = RemoteCreationIntent.Decode(preparation.Value);
            Assert.Equal(projected, intent.Committed);
            Assert.True(intent.NativeCreateStarted);
            Assert.Equal(lostReceipt ? null : original.LocalBinding, intent.CreatedObject?.Binding);
            previousProjection = await seed.Items.GetByItemIdAsync(root.SuccessorId, token);
            Assert.Equal(projected, previousProjection is not null);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Assert.Equal(projected, (await seed.EchoSuppressions.ListActiveAsync(now, token))
                .Any(ticket => ticket.ItemId == root.SuccessorId && RemoteCreationIntent.IsCreationEcho(ticket)));
            observation = await seed.Operations.EnqueueAsync(new(Guid.NewGuid(), CloudStateOperationKind.Create, null,
                new LocalChangePayload("local-pending.bin", null, false, now).Encode(), now), token);
            await seed.CommitAsync(token);
        }

        string path = Path.Combine(root.FileSystem.SyncRootPath, root.Target);
        byte[] localBytes = [3, 2, 1];
        CloudPlaceholderIdentity? replacement = target switch
        {
            "copied" => CloudPlaceholderIdentity.Decode(original.PlaceholderIdentity.Span),
            "shared-item" => new(root.SuccessorId, "replacement-remote", "replacement-revision"),
            "shared-remote" => new(Guid.NewGuid(), change.RemoteId, "replacement-revision"),
            _ => null,
        };
        if (replacement is not null)
        {
            ReplaceNative(root, replacement);
        }
        else if (target == "timestamp")
        {
            File.SetLastWriteTimeUtc(path, original.LastWriteTime!.Value.UtcDateTime.AddMinutes(-5));
            await root.Item.SetInSyncAsync(true, cancellationToken: token);
        }
        else
        {
            if (directory) { Directory.Delete(path); }
            else { File.Delete(path); }
            if (target == "ordinary") { await File.WriteAllBytesAsync(path, localBytes, token); }
        }
        await root.RestartAsync();
        CloudItemSnapshot before = await root.Item.InspectAsync(token);
        Assert.Equal(target != "missing", before.Exists);
        if (target == "timestamp")
        {
            Assert.Equal(original.LocalBinding, before.LocalBinding);
            Assert.Equal(CloudSynchronizationState.InSync, before.SynchronizationState);
            Assert.NotEqual(original.LastWriteTime, before.LastWriteTime);
        }
        else
        {
            Assert.NotEqual(original.LocalBinding, before.LocalBinding);
        }

        await using CloudLocalChangeFeed feed = root.FileSystem.CreateLocalChangeFeed(null, new RecreationSource());
        await feed.StartAsync(token);
        CloudRemoteApplyResult blocked = await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.True(blocked.RequiresRetry);
        Assert.Equal(batch.InitialCursor.ToArray(), blocked.SafeCursor.ToArray());
        Assert.Empty(blocked.ConflictIds);
        CloudLocalChangeRescan stale = feed.BeginFullRescan();
        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(stale, token).AsTask());

        CloudRemoteApplyResult closed = await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token);
        Assert.False(closed.RequiresRetry);
        Assert.Equal(batch.FinalCursor.ToArray(), closed.SafeCursor.ToArray());
        Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, Assert.Single(closed.Entries).Conflict!.Reason);
        Guid conflictId = Assert.Single(closed.ConflictIds);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, (await root.FileSystem.ResolveRemoteConflictAsync(conflictId,
            new(CloudRemoteConflictDecision.KeepRemote), token)).Status);
        Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied, Assert.Single(
            (await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token)).Entries).Status);
        Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied, Assert.Single(
            (await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token)).Entries).Status);
        await using (ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Null(await verify.Checkpoints.GetAsync(name, token));
            CloudStateCheckpoint archived = Assert.IsType<CloudStateCheckpoint>(
                await verify.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledName(change), token));
            Assert.Equal(preparation.Value.ToArray(), archived.Value.ToArray());
            CloudItemState? projection = await verify.Items.GetByItemIdAsync(root.SuccessorId, token);
            Assert.Equal((previousProjection?.RelativePath, previousProjection?.RemoteRevision, previousProjection?.UpdatedAt),
                (projection?.RelativePath, projection?.RemoteRevision, projection?.UpdatedAt));
            Assert.NotNull(await verify.Conflicts.GetAsync(conflictId, token));
            Assert.DoesNotContain(await verify.EchoSuppressions.ListActiveAsync(DateTimeOffset.UtcNow, token),
                ticket => ticket.ItemId == root.SuccessorId && RemoteCreationIntent.IsCreationEcho(ticket));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(stale, token).AsTask());
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangeScan scan = await feed.BeginScanAsync(token);
        Assert.False(scan.RequiresFullRescan);
        CloudLocalChange retained = Assert.Single((await feed.ReadPageAsync(scan, 0, 10, token)).Changes);
        Assert.Equal((observation.OperationId, observation.Sequence), (retained.OperationId, retained.Sequence));
        await feed.AcknowledgeAsync([retained.OperationId], token);

        if (replacement is not null && target is ("shared-item" or "shared-remote"))
        {
            Assert.Equal(CloudRemoteConflictDismissalStatus.Dismissed, await root.FileSystem.DismissRemoteConflictAsync(conflictId, token));
            const string aliasPath = "replacement-alias";
            // Request only the replacement's key that was absent from the original preparation.
            CloudRemoteChangeBatch alias = root.Birth(aliasPath, target == "shared-item" ? Guid.NewGuid() : replacement.ItemId,
                target == "shared-remote" ? "alias-remote" : replacement.RemoteId, "v4", 7, 3, 4, aliasPath);
            CloudRemoteApplyEntryResult rejected = Assert.Single((await root.FileSystem.ApplyRemoteChangesAsync(
                alias, cancellationToken: token)).Entries);
            Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, rejected.Status);
            Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, rejected.Conflict!.Reason);
            Assert.False(Path.Exists(Path.Combine(root.FileSystem.SyncRootPath, aliasPath)));
        }

        CloudItemSnapshot after = await root.Item.InspectAsync(token);
        Assert.Equal((before.Exists, before.LocalBinding), (after.Exists, after.LocalBinding));
        Assert.Equal(before.PlaceholderIdentity.ToArray(), after.PlaceholderIdentity.ToArray());
        Assert.Equal(before.LastWriteTime, after.LastWriteTime);
        if (target == "ordinary") { Assert.Equal(localBytes, await File.ReadAllBytesAsync(path, token)); }
        Assert.Equal(0, root.Reads);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ReconcileLegacyCreationReceiptAfterConflictDismissal(bool moved, bool dismissed)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory: false);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));
        CancellationToken token = deadline.Token;
        CloudRemoteChange original = root.SuccessorBatch.Changes[0];
        CloudRemoteChange change = new(original.ChangeId, original.Kind, original.RemoteId, original.RemoteRevision,
            original.ItemKind, original.RelativePath, original.ItemId, previousRemoteRevision: "missing-revision",
            length: original.Length, metadata: original.Metadata);
        CloudRemoteChangeBatch batch = new("successor", new byte[] { 2 }, [change], new byte[] { 3 });
        CloudRemoteApplyResult processed = await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Guid oldConflict = Assert.Single(processed.ConflictIds);
        root.Factory.Boundary = "projection-after";
        Assert.Same(root.Factory.Error, await Assert.ThrowsAsync<IOException>(() => root.FileSystem.ResolveRemoteConflictAsync(
            oldConflict, new(CloudRemoteConflictDecision.KeepRemote), token).AsTask()));

        string name = RemoteCreationIntent.Name(change);
        byte[] legacy;
        CloudOperationJournalEntry local;
        await using (ICloudStateTransaction seed = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            CloudStateCheckpoint current = Assert.IsType<CloudStateCheckpoint>(await seed.Checkpoints.GetAsync(name, token));
            RemoteCreationIntent intent = RemoteCreationIntent.Decode(current.Value);
            Assert.True(intent.Committed);
            Assert.NotNull(intent.CreatedObject);
            Assert.Equal(oldConflict, intent.ResolutionConflictId);
            legacy = (intent with { NativeCreateStarted = null, ResolutionConflictId = null }).Encode();
            Assert.Equal(4, BitConverter.ToInt32(legacy));
            await seed.Checkpoints.UpsertAsync(new(name, legacy, current.UpdatedAt), token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (dismissed)
            {
                // preview.16 closed the conflict and left its creation receipt active.
                await seed.Checkpoints.UpsertAsync(new("cfsharp/remote-conflict-dismissals/v1/" + oldConflict.ToString("N"), [1], now), token);
                await seed.Conflicts.RemoveAsync(oldConflict, token);
            }
            local = await seed.Operations.EnqueueAsync(new(Guid.NewGuid(), CloudStateOperationKind.Create, null,
                new LocalChangePayload("local-pending.bin", null, false, now).Encode(), now), token);
            await seed.CommitAsync(token);
        }
        string localPath = moved ? "relocated-receipt.bin" : root.Target;
        if (moved)
        {
            File.Move(Path.Combine(root.FileSystem.SyncRootPath, root.Target), Path.Combine(root.FileSystem.SyncRootPath, localPath));
        }
        await root.FileSystem.DisposeAsync();
        await using (SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = root.Database, Pooling = false }.ToString()))
        {
            await connection.OpenAsync(token);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE cfsharp_schema SET version = 10;";
            await command.ExecuteNonQueryAsync(token);
        }
        await root.RestartAsync();

        CloudFile occupant = root.FileSystem.GetFile(localPath);
        CloudItemSnapshot before = await occupant.InspectAsync(token);
        Assert.NotNull(before.LocalBinding);
        await using CloudLocalChangeFeed feed = root.FileSystem.CreateLocalChangeFeed(null, new RecreationSource());
        await feed.StartAsync(token);
        CloudLocalChangeRescan stale = feed.BeginFullRescan();
        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(stale, token).AsTask());
        CloudRemoteApplyResult closed = await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token);
        Assert.Equal(processed.AppliedEntryCount, closed.AppliedEntryCount);
        Assert.Equal(processed.SafeCursor.ToArray(), closed.SafeCursor.ToArray());
        CloudRemoteApplyEntryResult entry = Assert.Single(closed.Entries);
        if (!dismissed)
        {
            Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied, entry.Status);
            await using ICloudStateTransaction retained = await root.Factory.Store!.BeginTransactionAsync(token);
            Assert.Equal(legacy, Assert.IsType<CloudStateCheckpoint>(await retained.Checkpoints.GetAsync(name, token)).Value.ToArray());
            Assert.NotNull(await retained.Conflicts.GetAsync(oldConflict, token));
            return;
        }
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, entry.Status);
        Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, entry.Conflict!.Reason);
        Assert.Single(closed.ConflictIds);
        Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied,
            Assert.Single((await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token)).Entries).Status);
        await using (ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Null(await verify.Checkpoints.GetAsync(name, token));
            CloudStateCheckpoint archived = Assert.IsType<CloudStateCheckpoint>(
                await verify.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledName(change), token));
            Assert.Equal(legacy, archived.Value.ToArray());
            Assert.Null(await verify.Conflicts.GetAsync(oldConflict, token));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(stale, token).AsTask());
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangeScan scan = await feed.BeginScanAsync(token);
        Assert.False(scan.RequiresFullRescan);
        CloudLocalChange retainedLocal = Assert.Single((await feed.ReadPageAsync(scan, 0, 10, token)).Changes);
        Assert.Equal((local.OperationId, local.Sequence), (retainedLocal.OperationId, retainedLocal.Sequence));
        CloudItemSnapshot after = await occupant.InspectAsync(token);
        Assert.Equal(before.LocalBinding, after.LocalBinding);
        Assert.Equal(before.PlaceholderIdentity.ToArray(), after.PlaceholderIdentity.ToArray());
        Assert.Equal(0, root.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacementWithCopiedIdentityCannotInheritAnOriginalCreationReceipt(bool directory)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        root.Factory.Boundary = "projection-before";
        Assert.True((await root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch)).RequiresRetry);
        await Assert.ThrowsAsync<InvalidOperationException>(() => root.FileSystem.ReconcileRemoteCreationAsync(root.SuccessorBatch, 0).AsTask());
        ReplaceNative(root, new(root.SuccessorId, "successor-remote", "v3"));
        await root.RestartAsync();
        CloudRemoteApplyResult replay = await root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch);
        Assert.True(replay.RequiresRetry);
        Assert.Equal(0, replay.AppliedEntryCount);
        Assert.Equal(root.SuccessorId, (await root.InspectNativeIdentityAsync()).ItemId);
        await using ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync();
        Assert.Single(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix));
        Assert.Null(await verify.Items.GetByItemIdAsync(root.SuccessorId));
        Assert.True((await verify.Items.GetByItemIdAsync(root.OriginalId))!.IsTombstone);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalCreationTransactionRejectsAReplacementBeforePrefixPublication(bool directory)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        CloudPlaceholderIdentity foreign = new(Guid.NewGuid(), "foreign", "f1");
        root.Factory.AfterProjection = () => ReplaceNative(root, foreign);
        await Assert.ThrowsAsync<IOException>(() => root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch).AsTask());
        Assert.Equal(foreign.ItemId, (await root.InspectNativeIdentityAsync()).ItemId);
        await root.RestartAsync();
        Assert.True((await root.FileSystem.ApplyRemoteChangesAsync(root.SuccessorBatch)).RequiresRetry);
        Assert.Equal(foreign.ItemId, (await root.InspectNativeIdentityAsync()).ItemId);
        await using ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync();
        Assert.Equal(0, (await verify.RemoteBatches.GetAsync("successor"))!.AppliedEntryCount);
        Assert.True(RemoteCreationIntent.Decode(Assert.Single(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix)).Value).Committed);
    }

    private static void ReplaceNative(RecreationRoot root, CloudPlaceholderIdentity identity)
    {
        string path = Path.Combine(root.FileSystem.SyncRootPath, root.Target);
        if (root.Kind == CloudItemKind.Directory) { Directory.Delete(path); }
        else { File.Delete(path); }
        CreateNativeOccupant(root, identity);
    }

    private static void CreateNativeOccupant(RecreationRoot root, CloudPlaceholderIdentity identity, string? relativePath = null)
    {
        string path = Path.Combine(root.FileSystem.SyncRootPath, relativePath ?? root.Target);
        string name = Path.GetFileName(path);
        CloudPlaceholderSpec spec = root.Kind == CloudItemKind.Directory
            ? CloudDirectoryPlaceholderSpec.CreateBuilder(name, identity).WithInSyncState(true).Build()
            : CloudFilePlaceholderSpec.CreateBuilder(name, identity, 7).WithInSyncState(true).Build();
        CloudPlaceholderNativeBatchResult result = CloudPlaceholderPlatform.CreatePlaceholders(Path.GetDirectoryName(path)!, [spec], true);
        Assert.Equal(0, result.HResult);
        Assert.Equal(1U, result.EntriesProcessed);
        Assert.Equal(0, Assert.Single(result.Entries).HResult);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileUnstartedCreationObstructedByAnOpaquePlaceholder(bool directory)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudRemoteChangeBatch batch = root.SuccessorBatch;
        CloudRemoteChange change = Assert.Single(batch.Changes);
        string preparationName = RemoteCreationIntent.Name(change);
        root.Factory.Boundary = "prepare-after";
        Assert.True((await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token)).RequiresRetry);

        byte[] identity = "provider-specific identity"u8.ToArray();
        CreateOpaqueNativeOccupant(root.Item.FullPath, directory, identity);
        CloudItemSnapshot original = await root.Item.InspectAsync(token);
        Assert.Equal(identity, original.PlaceholderIdentity.ToArray());
        Assert.False(CloudPlaceholderIdentity.TryDecode(original.PlaceholderIdentity.Span, out _));
        Assert.NotNull(original.LocalBinding);
        await root.RestartAsync();

        CloudRemoteApplyResult retry = await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.True(retry.RequiresRetry);
        Assert.Equal(batch.InitialCursor.ToArray(), retry.SafeCursor.ToArray());
        Assert.Empty(retry.ConflictIds);
        Assert.IsType<IOException>(Assert.Single(retry.Entries).Error);
        CloudStateCheckpoint preparation;
        await using (ICloudStateTransaction read = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            preparation = Assert.IsType<CloudStateCheckpoint>(await read.Checkpoints.GetAsync(preparationName, token));
            RemoteCreationIntent intent = RemoteCreationIntent.Decode(preparation.Value);
            Assert.False(intent.NativeCreateStarted);
            Assert.Null(intent.CreatedObject);
        }

        await using CloudLocalChangeFeed feed = root.FileSystem.CreateLocalChangeFeed(null, new RecreationSource());
        await feed.StartAsync(token);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token).AsTask());

        CloudRemoteApplyResult reconciliation = await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token);
        Assert.False(reconciliation.RequiresRetry);
        Assert.Equal(batch.FinalCursor.ToArray(), reconciliation.SafeCursor.ToArray());
        Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, Assert.Single(reconciliation.Entries).Conflict?.Reason);
        Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied, Assert.Single(
            (await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token)).Entries).Status);
        await using (ICloudStateTransaction read = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            Assert.NotNull(await read.Conflicts.GetAsync(Assert.Single(reconciliation.ConflictIds), token));
            Assert.Null(await read.Checkpoints.GetAsync(preparationName, token));
            CloudStateCheckpoint archived = Assert.IsType<CloudStateCheckpoint>(await read.Checkpoints.GetAsync(
                RemoteCreationIntent.ReconciledName(change), token));
            Assert.Equal(preparation.Value.ToArray(), archived.Value.ToArray());
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledItemName(root.SuccessorId), token));
            Assert.NotNull(await read.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledRemoteName(change.RemoteId), token));
            Assert.Null(await read.Items.GetByItemIdAsync(root.SuccessorId, token));
        }
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        Assert.False((await feed.BeginScanAsync(token)).RequiresFullRescan);
        CloudItemSnapshot retained = await root.Item.InspectAsync(token);
        Assert.Equal((original.LocalBinding, original.Kind, original.Length, original.PlaceholderState),
            (retained.LocalBinding, retained.Kind, retained.Length, retained.PlaceholderState));
        Assert.Equal(identity, retained.PlaceholderIdentity.ToArray());
        Assert.Equal(0, root.Reads);
    }

    private static unsafe void CreateOpaqueNativeOccupant(string path, bool directory, byte[] identity)
    {
        string parent = Path.GetDirectoryName(path)!;
        string name = Path.GetFileName(path);
        fixed (char* parentPointer = parent, namePointer = name)
        fixed (byte* identityPointer = identity)
        {
            CfPlaceholderCreateInfo entry = new()
            {
                RelativeFileName = namePointer,
                FsMetadata = new()
                {
                    BasicInfo = new() { FileAttributes = (uint)(directory ? FileAttributes.Directory : FileAttributes.Normal) },
                    FileSize = directory ? 0 : 7,
                },
                FileIdentity = identityPointer,
                FileIdentityLength = (uint)identity.Length,
                Flags = CfPlaceholderCreateFlags.MarkInSync,
            };
            uint processed;
            Assert.Equal(0, CfApi.CfCreatePlaceholders(parentPointer, &entry, 1, CfCreateFlags.StopOnError, &processed));
            Assert.Equal(1u, processed);
            Assert.Equal(0, entry.Result);
        }
    }

    [Theory]
    [InlineData(false, false, false, "native-before")]
    [InlineData(true, true, false, "native-before")]
    [InlineData(false, true, true, "native-before")]
    [InlineData(true, false, true, "native-before")]
    [InlineData(false, false, false, "prepare-after")]
    [InlineData(true, true, false, "prepare-after")]
    [InlineData(false, false, true, "prepare-after")]
    [InlineData(true, true, true, "prepare-after")]
    [InlineData(false, false, false, "occupant-renamed")]
    public async Task DismissingStandaloneCreationWithoutReceiptReleasesLocalJournal(bool directory, bool keepBoth,
        bool dismissedByOlderVersion, string interruption)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));
        CancellationToken token = deadline.Token;
        CloudRemoteChange original = root.SuccessorBatch.Changes[0];
        CloudRemoteChange change = new(original.ChangeId, original.Kind, original.RemoteId, original.RemoteRevision,
            original.ItemKind, original.RelativePath, original.ItemId, previousRemoteRevision: "missing-revision",
            length: original.Length, metadata: original.Metadata);
        CloudRemoteChangeBatch batch = new("successor", new byte[] { 2 }, [change], new byte[] { 3 });
        CloudRemoteApplyResult initial = await root.FileSystem.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Guid conflictId = Assert.Single(initial.ConflictIds);
        Assert.Equal(batch.FinalCursor.ToArray(), initial.SafeCursor.ToArray());
        string actualPath = keepBoth ? "kept-copy" : root.Target;
        CloudRemoteConflictResolution resolution = keepBoth ? new(CloudRemoteConflictDecision.KeepBoth, actualPath) :
            new(CloudRemoteConflictDecision.KeepRemote);
        CloudItem AtPath(string path) => directory ? root.FileSystem.GetDirectory(path) : root.FileSystem.GetFile(path);
        bool unstarted = interruption != "native-before";
        root.Factory.Boundary = unstarted ? "prepare-after" : "native-before";
        Assert.Same(root.Factory.Error, await Assert.ThrowsAsync<IOException>(() =>
            root.FileSystem.ResolveRemoteConflictAsync(conflictId, resolution, token).AsTask()));
        Guid operationId = Guid.NewGuid();
        Guid otherConflictId = Guid.NewGuid();
        CloudPlaceholderIdentity identity;
        long sequence;
        await using (ICloudStateTransaction seed = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            CloudOperationJournalEntry queued = await seed.Operations.EnqueueAsync(new(operationId, CloudStateOperationKind.Create, null,
                new LocalChangePayload("local-pending.bin", null, false, now).Encode(), now), token);
            sequence = queued.Sequence;
            string name = RemoteCreationIntent.Name(change);
            CloudStateCheckpoint checkpoint = Assert.IsType<CloudStateCheckpoint>(await seed.Checkpoints.GetAsync(name, token));
            RemoteCreationIntent intent = RemoteCreationIntent.Decode(checkpoint.Value);
            identity = intent.Identity;
            Assert.Equal(conflictId, intent.ResolutionConflictId);
            Assert.Null(intent.CreatedObject);
            Assert.Equal(!unstarted, intent.NativeCreateStarted);
            if (dismissedByOlderVersion)
            {
                // An older owner could close the conflict while leaving an unscoped creation pending.
                RemoteCreationIntent legacy = intent with
                {
                    ResolutionConflictId = null,
                    NativeCreateStarted = unstarted ? null : intent.NativeCreateStarted,
                };
                await seed.Checkpoints.UpsertAsync(new(name, legacy.Encode(), now), token);
                await seed.Checkpoints.UpsertAsync(new("cfsharp/remote-conflict-dismissals/v1/" + conflictId.ToString("N"), [1], now), token);
                await seed.Conflicts.RemoveAsync(conflictId, token);
            }
            else
            {
                CloudConflictState existing = Assert.IsType<CloudConflictState>(await seed.Conflicts.GetAsync(conflictId, token));
                await seed.Conflicts.UpsertAsync(new(otherConflictId, existing.ItemId, existing.Kind, existing.Payload.Span, now), token);
            }
            await seed.CommitAsync(token);
        }

        CloudPlaceholderIdentity occupantIdentity = (unstarted, keepBoth, dismissedByOlderVersion) switch
        {
            (true, true, _) => new(Guid.NewGuid(), identity.RemoteId, "local-revision"),
            (true, false, true) => new(identity.ItemId, "local-remote", "local-revision"),
            _ => identity,
        };
        if (unstarted)
        {
            Assert.False((await AtPath(actualPath).InspectAsync(token)).Exists);
            CreateNativeOccupant(root, occupantIdentity, actualPath);
        }
        CloudItemSnapshot before = await AtPath(actualPath).InspectAsync(token);
        Assert.True(before.Exists);
        Assert.Equal(occupantIdentity, CloudPlaceholderIdentity.Decode(before.PlaceholderIdentity.Span));
        await root.RestartAsync();
        if (dismissedByOlderVersion && unstarted)
        {
            Assert.True(await root.FileSystem.ConfirmLegacyRemoteCreationNotAppliedAsync(change, token));
        }
        else if (!dismissedByOlderVersion)
        {
            // The unstarted KeepBoth case exercises direct dismissal without a replayed observation.
            if (!unstarted || !keepBoth)
            {
                IOException lost = await Assert.ThrowsAsync<IOException>(() => root.FileSystem.ResolveRemoteConflictAsync(conflictId, resolution, token).AsTask());
                Assert.Contains(nameof(CloudFileSystem.DismissRemoteConflictAsync), lost.Message);
                Assert.Contains(conflictId.ToString(), lost.Message);
            }
            await Assert.ThrowsAsync<IOException>(() => root.FileSystem.ResolveRemoteConflictAsync(otherConflictId, resolution, token).AsTask());
            Assert.Equal(CloudRemoteConflictDismissalStatus.Dismissed, await root.FileSystem.DismissRemoteConflictAsync(otherConflictId, token));
            CloudRemoteApplyResult processed = await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token);
            Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied, Assert.Single(processed.Entries).Status);
        }
        string preservedPath = interruption == "occupant-renamed" ? "renamed-occupant" : actualPath;
        if (preservedPath != actualPath)
        {
            File.Move(Path.Combine(root.FileSystem.SyncRootPath, actualPath), Path.Combine(root.FileSystem.SyncRootPath, preservedPath));
            await root.RestartAsync();
        }
        await using CloudLocalChangeFeed feed = root.FileSystem.CreateLocalChangeFeed();
        await feed.StartAsync(token);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
        CloudLocalChangeRescan stale = feed.BeginFullRescan();
        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(stale, token).AsTask());
        if (dismissedByOlderVersion)
        {
            CloudRemoteApplyResult closed = await root.FileSystem.ReconcileRemoteCreationAsync(batch, 0, token);
            Assert.Equal(batch.FinalCursor.ToArray(), closed.SafeCursor.ToArray());
            CloudRemoteApplyEntryResult entry = Assert.Single(closed.Entries);
            Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, entry.Status);
            Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, entry.Conflict!.Reason);
            Assert.Single(closed.ConflictIds);
        }
        else
        {
            Assert.Equal(CloudRemoteConflictDismissalStatus.Dismissed, await root.FileSystem.DismissRemoteConflictAsync(conflictId, token));
        }
        Assert.Equal(CloudRemoteConflictDismissalStatus.AlreadyDismissed, await root.FileSystem.DismissRemoteConflictAsync(conflictId, token));

        CloudRemoteApplyResult effectiveReplay = await root.FileSystem.ApplyRemoteChangesAsync(
            root.Birth("effective-again", identity.ItemId, identity.RemoteId, "v4", 7, 3, 4, "another-path"), cancellationToken: token);
        CloudRemoteApplyEntryResult rejected = Assert.Single(effectiveReplay.Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, rejected.Status);
        Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, rejected.Conflict!.Reason);
        Assert.False(Path.Exists(Path.Combine(root.FileSystem.SyncRootPath, "another-path")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeFullRescanAsync(stale, token).AsTask());
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChangePage page = await feed.ReadPageAsync(await feed.BeginScanAsync(token), 0, 10, token);
        CloudLocalChange retained = Assert.Single(page.Changes, change => change.OperationId == operationId);
        Assert.Equal(sequence, retained.Sequence);
        CloudItemSnapshot after = await AtPath(preservedPath).InspectAsync(token);
        Assert.Equal(before.LocalBinding, after.LocalBinding);
        Assert.Equal(occupantIdentity, CloudPlaceholderIdentity.Decode(after.PlaceholderIdentity.Span));
        await using (ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync(token))
        {
            Assert.Empty(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix, token));
            RemoteCreationIntent archived = RemoteCreationIntent.Decode(Assert.IsType<CloudStateCheckpoint>(
                await verify.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledName(change), token)).Value);
            Assert.Equal(!unstarted, archived.NativeCreateStarted);
            Assert.NotNull(await verify.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledItemName(identity.ItemId), token));
            Assert.NotNull(await verify.Checkpoints.GetAsync(RemoteCreationIntent.ReconciledRemoteName(identity.RemoteId), token));
            Assert.Null(await verify.Items.GetByItemIdAsync(identity.ItemId, token));
        }

        CloudRemoteChangeBatch originalAgain = new("original-again", new byte[] { 4 }, [change], new byte[] { 5 });
        CloudRemoteApplyResult originalReplay = await root.FileSystem.ApplyRemoteChangesAsync(originalAgain, cancellationToken: token);
        Assert.Equal(CloudRemoteConflictReason.RemoteCreationReconciliationRequired, Assert.Single(originalReplay.Entries).Conflict!.Reason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StandaloneKeepRemoteValidatesCreationBeforeRemovingConflict(bool directory, bool replace)
    {
        await using RecreationRoot root = await RecreationRoot.OpenAsync(directory);
        CloudRemoteChange original = root.SuccessorBatch.Changes[0];
        CloudRemoteChange stale = new(original.ChangeId, original.Kind, original.RemoteId, original.RemoteRevision,
            original.ItemKind, original.RelativePath, original.ItemId, previousRemoteRevision: "missing-revision",
            length: original.Length, metadata: original.Metadata);
        CloudRemoteChangeBatch batch = new("successor", new byte[] { 2 }, [stale], new byte[] { 3 });
        CloudRemoteApplyResult initial = await root.FileSystem.ApplyRemoteChangesAsync(batch);
        Guid conflict = Assert.Single(initial.ConflictIds);
        if (replace)
        {
            CloudPlaceholderIdentity foreign = new(Guid.NewGuid(), "foreign", "f1");
            root.Factory.AfterProjection = () => ReplaceNative(root, foreign);
            await Assert.ThrowsAsync<IOException>(() => root.FileSystem.ResolveRemoteConflictAsync(
                conflict, new(CloudRemoteConflictDecision.KeepRemote)).AsTask());
            Assert.Equal(foreign.ItemId, (await root.InspectNativeIdentityAsync()).ItemId);
        }
        else
        {
            Assert.Equal(CloudRemoteApplyEntryStatus.Applied, (await root.FileSystem.ResolveRemoteConflictAsync(
                conflict, new(CloudRemoteConflictDecision.KeepRemote))).Status);
            await root.AssertGenerationsAsync();
        }
        await using ICloudStateTransaction verify = await root.Factory.Store!.BeginTransactionAsync();
        if (replace)
        {
            Assert.NotNull(await verify.Conflicts.GetAsync(conflict));
            Assert.Single(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix));
        }
        else
        {
            Assert.Null(await verify.Conflicts.GetAsync(conflict));
            Assert.Empty(await verify.Checkpoints.ListAsync(RemoteCreationIntent.Prefix));
        }
    }
}
