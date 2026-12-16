using System.Runtime.Versioning;

using CfSharp.Tests.Persistence;

namespace CfSharp.IntegrationTests;

[SupportedOSPlatform("windows10.0.16299")]
public sealed partial class CloudDirectoryMoveTests
{
    [Fact]
    public async Task BoundedUtf8HistoryPreservesLegacyManagedDirectoryConversionAndMove()
    {
        await using DirectoryMoveTestRoot root = await DirectoryMoveTestRoot.OpenAsync();
        CloudDirectoryMoveProof original = await root.FileSystem.GetDirectory("Docs").PrepareMoveAsync(root.FileSystem.Root, "Other");
        CloudDirectory source = root.FileSystem.GetDirectory("Ordinary");
        string suffix = string.Join('\\', Enumerable.Repeat(new string('文', 250), 45));
        Guid deletedId = Guid.NewGuid();
        DateTimeOffset deletedAt = DateTimeOffset.UtcNow;
        await using (ICloudStateTransaction seed = await root.Store.BeginTransactionAsync())
        {
            // Official historical rows can retain paths outside the bounded recovery format,
            // independently of the current machine's native long-path support.
            await seed.Items.UpsertAsync(new(deletedId, "deleted", Path.Combine("Ordinary", suffix),
                CloudItemKind.File, "deleted-revision", 42, true, deletedAt));
            await seed.CommitAsync();
        }

        CloudPlaceholderIdentity identity = CloudPlaceholderIdentity.Create("ordinary-directory");
        await source.ConvertToPlaceholderAsync(identity);
        await Assert.ThrowsAsync<CloudDirectoryEvidenceUnavailableException>(() => source.PrepareMoveAsync(root.FileSystem.Root, "Moved").AsTask());
        CloudItemMoveResult moved = await source.MoveToAsync(root.FileSystem.Root, "Moved");
        Assert.Null(moved.DirectoryReconciliation);
        Assert.Equal(identity.ItemId, moved.Snapshot.ItemId);
        Assert.False(Directory.Exists(source.FullPath));
        Assert.True(Directory.Exists(Path.Combine(root.RootPath, "Moved")));
        await using ICloudStateTransaction verify = await root.Store.BeginTransactionAsync();
        Assert.Equal("Moved", (await verify.Items.GetByItemIdAsync(identity.ItemId))!.RelativePath);
        CloudItemState deleted = (await verify.Items.GetByItemIdAsync(deletedId))!;
        Assert.Equal(Path.Combine("Moved", suffix), deleted.RelativePath);
        Assert.True(deleted.IsTombstone);
        Assert.Equal("deleted-revision", deleted.RemoteRevision);
        Assert.Equal(42, deleted.LocalFileId);
        Assert.True(deleted.UpdatedAt >= deletedAt);
        Assert.Null(await verify.Checkpoints.GetAsync(CloudDirectoryProvenance.BindingName(identity.ItemId)));
        Assert.Null(await verify.Checkpoints.GetAsync(CloudDirectoryProvenance.MembersName(identity.ItemId)));
        Assert.Equal(original.Encode(), (await verify.Checkpoints.GetAsync(CloudDirectoryMoveEvidence.ProofName(original.ProofId)))!.Value.ToArray());
    }

    [Fact]
    public async Task RemoteDirectoryMoveWithUnencodableEvidenceRecordsDurableConflict()
    {
        await using DirectoryMoveTestRoot root = await DirectoryMoveTestRoot.OpenAsync();
        CloudDirectory source = root.FileSystem.GetDirectory("Docs");
        await source.SetInSyncAsync(true);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await source.InspectAsync()).LocalBinding);
        Guid historicalId = Guid.NewGuid();
        string suffix = string.Join('\\', Enumerable.Repeat(new string('文', 250), 45));
        await using (ICloudStateTransaction seed = await root.Store.BeginTransactionAsync())
        {
            await seed.Items.UpsertAsync(new(historicalId, "history", Path.Combine("Docs", suffix),
                CloudItemKind.File, "retired", null, true, DateTimeOffset.UtcNow));
            await seed.CommitAsync();
        }

        CloudRemoteChange move = new("move", CloudRemoteChangeKind.Move, root.DirectoryIdentity.RemoteId, "revision-2",
            CloudItemKind.Directory, "Moved", root.DirectoryIdentity.ItemId, previousRelativePath: "Docs", cursorAfter: new byte[] { 8 });
        CloudRemoteChange next = new("next", CloudRemoteChangeKind.DirectoryUpsert, "next-directory", "revision-1",
            CloudItemKind.Directory, "Next", metadata: CloudPlaceholderMetadata.CreateDirectoryBuilder().Build());
        CloudRemoteChangeBatch batch = new("remote-directory-evidence-limit", new byte[] { 7 }, [move, next], new byte[] { 9 });
        CloudRemoteApplyResult result = await root.FileSystem.ApplyRemoteChangesAsync(batch);
        Assert.True(result.Entries[0].Status == CloudRemoteApplyEntryStatus.Conflict, result.Entries[0].Error?.ToString());
        Assert.Equal(CloudRemoteConflictReason.DirectoryMoveRecoveryUnavailable, result.Entries[0].Conflict!.Reason);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, result.Entries[1].Status);
        Assert.False(result.RequiresRetry);
        Assert.Equal(new byte[] { 9 }, result.SafeCursor.ToArray());
        Assert.Equal(binding, (await source.InspectAsync()).LocalBinding);
        Assert.False(Directory.Exists(Path.Combine(root.RootPath, "Moved")));
        Guid conflictId = Assert.Single(result.ConflictIds);
        await root.RestartAsync();
        await using (ICloudStateTransaction read = await root.Store.BeginTransactionAsync())
        {
            Assert.NotNull(await read.Conflicts.GetAsync(conflictId));
            Assert.Null(await read.Checkpoints.GetAsync(RemoteMoveIntent.DirectoryName(batch.BatchId, 0)));
            Assert.NotNull(await read.Items.GetByItemIdAsync(historicalId));
        }
        CloudRemoteApplyResult replay = await root.FileSystem.ApplyRemoteChangesAsync(batch);
        Assert.All(replay.Entries, entry => Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied, entry.Status));
        Assert.Equal(new byte[] { 9 }, replay.SafeCursor.ToArray());

        CloudRemoteApplyEntryResult force = await root.FileSystem.ResolveRemoteConflictAsync(conflictId,
            new(CloudRemoteConflictDecision.KeepRemote));
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, force.Status);
        Assert.Equal(CloudRemoteConflictReason.DirectoryMoveRecoveryUnavailable, force.Conflict!.Reason);
        Assert.False(Directory.Exists(Path.Combine(root.RootPath, "Moved")));
        Assert.Equal(binding, (await root.FileSystem.GetDirectory("Docs").InspectAsync()).LocalBinding);
        Assert.Equal(CloudRemoteConflictDismissalStatus.Dismissed, await root.FileSystem.DismissRemoteConflictAsync(conflictId));
        await using ICloudStateTransaction dismissed = await root.Store.BeginTransactionAsync();
        Assert.Null(await dismissed.Conflicts.GetAsync(conflictId));
    }

    [Fact]
    public async Task RemoteDirectoryMoveRetainsPreparationWhenEvidenceErrorFollowsCommit()
    {
        await using DirectoryMoveTestRoot root = await DirectoryMoveTestRoot.OpenAsync();
        CloudDirectory source = root.FileSystem.GetDirectory("Docs");
        await source.SetInSyncAsync(true);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await source.InspectAsync()).LocalBinding);
        CloudRemoteChange move = new("move", CloudRemoteChangeKind.Move, root.DirectoryIdentity.RemoteId, "revision-2",
            CloudItemKind.Directory, "Moved", root.DirectoryIdentity.ItemId, previousRelativePath: "Docs");
        CloudRemoteChangeBatch batch = new("remote-directory-evidence-commit", new byte[] { 7 }, [move], new byte[] { 8 });
        string preparationName = RemoteMoveIntent.DirectoryName(batch.BatchId, 0);
        bool preparationWritten = false;
        root.Faults.CheckpointWritten = name => preparationWritten |= name == preparationName;
        root.Faults.AfterCommit = () =>
        {
            if (!preparationWritten) { return; }
            preparationWritten = false;
            throw new CloudDirectoryEvidenceUnavailableException("Injected error after directory preparation commit.");
        };

        CloudRemoteApplyResult interrupted = await root.FileSystem.ApplyRemoteChangesAsync(batch);
        Assert.Equal(CloudRemoteApplyEntryStatus.Failed, Assert.Single(interrupted.Entries).Status);
        Assert.True(interrupted.RequiresRetry);
        Assert.Equal(new byte[] { 7 }, interrupted.SafeCursor.ToArray());
        Assert.Empty(interrupted.ConflictIds);
        Assert.False(Path.Exists(Path.Combine(root.RootPath, "Moved")));
        await using (ICloudStateTransaction read = await root.Store.BeginTransactionAsync())
        {
            CloudStateCheckpoint retained = Assert.IsType<CloudStateCheckpoint>(await read.Checkpoints.GetAsync(preparationName));
            Assert.Equal(binding, RemoteDirectoryMoveIntent.Decode(retained.Value.Span).Proof.ExpectedBinding);
        }

        await root.RestartAsync();
        CloudRemoteApplyResult replay = await root.FileSystem.ApplyRemoteChangesAsync(batch);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(replay.Entries).Status);
        Assert.Equal(new byte[] { 8 }, replay.SafeCursor.ToArray());
        Assert.Equal(binding, (await root.FileSystem.GetDirectory("Moved").InspectAsync()).LocalBinding);
    }

    [Fact]
    public async Task PublishedPreviewThreeStateSurvivesDirectoryFeedProjectionProofReplayAndRuntimeRestart()
    {
        await using DirectoryMoveTestRoot root = await DirectoryMoveTestRoot.OpenAsync(legacyState: true);
        await using (ICloudStateTransaction before = await root.Store.BeginTransactionAsync())
        {
            await PreviewThreeStateFixture.AssertRetainedAsync(before);
        }

        CloudDirectory source = root.FileSystem.GetDirectory("Docs");
        CloudDirectoryMoveProof proof = await source.PrepareMoveAsync(root.FileSystem.Root, "Moved");
        Directory.Move(source.FullPath, Path.Combine(root.RootPath, "Moved"));
        await ProcessRenameAsync(root, "Docs", "Moved");
        Assert.Equal(CloudDirectoryMoveReconciliationOutcome.AlreadyProjected, (await source.ReconcileMoveAsync(proof)).Outcome);
        await root.RestartAsync();
        CloudItemMoveResult replay = await root.FileSystem.GetDirectory("Docs").MoveToAsync(root.FileSystem.Root, "Moved", new CloudMoveOptions(proof));
        Assert.Equal(CloudDirectoryMoveReconciliationOutcome.AlreadyProjected, replay.DirectoryReconciliation!.Outcome);
        Assert.False(replay.DirectoryReconciliation.RequiresFullRescan);
        await using (ICloudStateTransaction after = await root.Store.BeginTransactionAsync())
        {
            await PreviewThreeStateFixture.AssertRetainedAsync(after, "Moved");
            Assert.NotNull(await after.Items.GetByRelativePathAsync("Moved\\child.txt"));
        }

        await using CloudLocalChangeFeed feed = CloudLocalChangeFeed.CreateForTesting(root.RootPath, root.Store, new(), new FeedSource());
        await feed.StartAsync();
        CloudLocalChangeScan scan = await feed.BeginScanAsync();
        Assert.False(scan.RequiresFullRescan);
        CloudLocalChangeJournalException foreign = await Assert.ThrowsAsync<CloudLocalChangeJournalException>(() => feed.ReadPageAsync(scan, 0, 1).AsTask());
        Assert.Equal(PreviewThreeStateFixture.OperationId, foreign.OperationId);
        CloudLocalChange move = Assert.Single((await feed.ReadPageAsync(scan, 1, 1)).Changes);
        Assert.Equal(CloudLocalChangeKind.Move, move.Kind);
        Assert.Equal("Docs", move.PreviousRelativePath);
        Assert.Equal("Moved", move.RelativePath);
        await using ICloudStateTransaction retained = await root.Store.BeginTransactionAsync();
        Assert.NotNull(await retained.Operations.GetAsync(PreviewThreeStateFixture.OperationId));
        Assert.NotNull(await retained.Operations.GetAsync(move.OperationId));
    }
}
