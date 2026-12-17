using System.Buffers.Binary;

using CfSharp.Storage.Sqlite;

namespace CfSharp.IntegrationTests;

public sealed partial class CloudContentConfirmationTests
{
    [Theory]
    [InlineData(false, false, "leaf", "staging")]
    [InlineData(false, true, "leaf", "staging")]
    [InlineData(true, false, "leaf", "staging")]
    [InlineData(true, true, "leaf", "staging")]
    [InlineData(false, true, "parent", "staging")]
    [InlineData(true, false, "parent", "staging")]
    [InlineData(false, true, "replace", "staging")]
    [InlineData(true, true, "replace", "staging")]
    [InlineData(false, true, "case", "staging")]
    [InlineData(false, true, "leaf", "publication-start")]
    [InlineData(true, false, "leaf", "publication-start")]
    [InlineData(false, false, "replace", "publication-commit")]
    [InlineData(false, true, "replace", "publication-commit")]
    [InlineData(true, false, "replace", "publication-commit")]
    [InlineData(true, true, "replace", "publication-commit")]
    [InlineData(false, true, "replace", "publication-committed")]
    [InlineData(true, false, "replace", "publication-committed")]
    [InlineData(false, true, "unchanged", "publication-committed")]
    public async Task AttributeObservationAllowsRenameWhilePersistenceIsPaused(bool directory, bool placeholder,
        string move, string boundary)
    {
        AttributeCommitFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, boundary));
        string parent = Path.Combine(fixture.Root, "parent");
        Directory.CreateDirectory(parent);
        string relative = "parent\\original";
        string path = Path.Combine(fixture.Root, relative);
        string replacement = Path.Combine(Path.GetDirectoryName(fixture.Root)!, "replacement");
        byte[] bytes = "original resident bytes"u8.ToArray();
        if (directory) { Directory.CreateDirectory(path); }
        else { await File.WriteAllBytesAsync(path, bytes); }
        if (!directory && move == "replace")
        {
            // Stage bytes outside the watched root so this attribute test introduces
            // only a namespace replacement while publication is paused.
            await File.WriteAllTextAsync(replacement, "replacement generation");
        }
        CloudItem item = directory ? fixture.System.GetDirectory(relative) : fixture.System.GetFile(relative);
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "concurrent-attribute", "accepted");
        if (placeholder) { await item.ConvertToPlaceholderAsync(identity); }
        CloudItemSnapshot before = await item.InspectAsync();
        if (!placeholder)
        {
            byte[] nativeId = before.LocalBinding!.LocalFileId.ToByteArray();
            await using ICloudStateTransaction seed = await factory!.Inner!.BeginTransactionAsync();
            await seed.Items.UpsertAsync(new(identity.ItemId, identity.RemoteId, relative,
                directory ? CloudItemKind.Directory : CloudItemKind.File, identity.RemoteRevision,
                BinaryPrimitives.ReadInt64LittleEndian(nativeId), false, DateTimeOffset.UtcNow));
            await seed.CommitAsync();
        }
        DateTime lastWrite = File.GetLastWriteTimeUtc(path);
        if (move == "parent")
        {
            string probe = Path.Combine(fixture.Root, "parent-probe");
            Directory.Move(parent, probe);
            Directory.Move(probe, parent);
        }
        factory!.RelativePath = relative;
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed();
        await feed.StartAsync();
        Guid observationId;
        string destination = move == "unchanged" ? path : move == "parent" ? Path.Combine(fixture.Root, "moved-parent", "original")
            : Path.Combine(parent, move == "case" ? "ORIGINAL" : "moved");
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        try
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
            observationId = await factory.Paused.Task.WaitAsync(deadline.Token);
            if (boundary == "publication-committed")
            {
                await using (ICloudStateTransaction raw = await factory.Inner!.BeginTransactionAsync(deadline.Token))
                {
                    CloudOperationJournalEntry tentative = (await raw.Operations.GetAsync(observationId, deadline.Token))!;
                    Assert.Equal(identity.ItemId, tentative.ItemId);
                    factory.PublishedSequence = tentative.Sequence;
                }
                CloudLocalChangeScan pending = await feed.BeginScanAsync(deadline.Token);
                Assert.False(pending.RequiresFullRescan);
                CloudLocalChangePage withheld = await feed.ReadPageAsync(pending, 0, 1000, deadline.Token);
                Assert.DoesNotContain(withheld.Changes, change => change.OperationId == observationId);
                Assert.True(withheld.HasMore);
                Assert.Equal(0, withheld.LastScannedSequence);
                using CancellationTokenSource reading = new();
                Task<CloudLocalChangeBatch> batch = feed.ReadBatchAsync(reading.Token).AsTask();
                try
                {
                    Assert.NotSame(batch, await Task.WhenAny(batch, Task.Delay(100, deadline.Token)));
                    await Assert.ThrowsAsync<InvalidOperationException>(() => feed.AcknowledgeAsync([observationId], deadline.Token).AsTask());
                }
                finally
                {
                    reading.Cancel();
                    await Record.ExceptionAsync(() => batch);
                }
            }
            // No retry: an advisory observation must not make an ordinary user rename fail,
            // even while the exact transaction/publication boundary is deliberately stalled.
            if (move != "unchanged")
            {
                if (move == "parent") { Directory.Move(parent, Path.GetDirectoryName(destination)!); }
                else if (directory) { Directory.Move(path, destination); }
                else { File.Move(path, destination); }
            }
            if (move == "replace")
            {
                if (directory) { Directory.CreateDirectory(path); }
                else { File.Move(replacement, path); }
            }
        }
        finally { factory.Resume.TrySetResult(); }

        IReadOnlyList<CloudOperationJournalEntry> rows;
        do
        {
            await using ICloudStateTransaction read = await factory.Inner!.BeginTransactionAsync(deadline.Token);
            rows = await read.Operations.ListAsync(1000, deadline.Token);
            if (rows.Any(row => row.OperationId == observationId) && (move == "unchanged" || rows.Any(row => row.Kind == CloudStateOperationKind.Move))) { break; }
            await Task.Delay(20, deadline.Token);
        } while (true);
        await feed.DisposeAsync();
        CloudOperationJournalEntry observation = Assert.Single(rows, row => row.OperationId == observationId);
        Assert.Equal(CloudStateOperationKind.MetadataUpdate, observation.Kind);
        Assert.Equal(relative, LocalChangePayload.Decode(observation.Payload).RelativePath);
        if (move is "case" or "unchanged") { Assert.Equal(identity.ItemId, observation.ItemId); }
        else { Assert.Null(observation.ItemId); }
        if (factory.PublishedSequence is long assigned) { Assert.Equal(assigned, observation.Sequence); }
        Assert.DoesNotContain(rows, row => row.Kind == CloudStateOperationKind.ContentUpdate);
        CloudItem movedItem = directory
            ? fixture.System.GetDirectory(Path.GetRelativePath(fixture.Root, destination))
            : fixture.System.GetFile(Path.GetRelativePath(fixture.Root, destination));
        Assert.Equal(before.LocalBinding, (await movedItem.InspectAsync()).LocalBinding);
        Assert.Equal(lastWrite, File.GetLastWriteTimeUtc(destination));
        if (!directory) { Assert.Equal(bytes, await File.ReadAllBytesAsync(destination, deadline.Token)); }
        if (!directory && move == "replace")
        {
            Assert.Equal("replacement generation", await File.ReadAllTextAsync(path, deadline.Token));
        }

        await fixture.RestartAsync();
        await using CloudLocalChangeFeed reopened = fixture.System.CreateLocalChangeFeed();
        await reopened.StartAsync();
        CloudLocalChangeScan scan = await reopened.BeginScanAsync();
        if (move is not ("case" or "unchanged")) { Assert.True(scan.RequiresFullRescan); }
        if (move == "unchanged") { Assert.False(scan.RequiresFullRescan); }
        if (scan.RequiresFullRescan) { await reopened.AcknowledgeFullRescanAsync(); }
        CloudLocalChangePage page = await reopened.ReadPageAsync(await reopened.BeginScanAsync(), 0, 1000);
        CloudLocalChange retained = Assert.Single(page.Changes, change => change.OperationId == observationId);
        Assert.Equal(observation.Sequence, retained.Sequence);
        Assert.Equal(observation.ItemId, retained.ItemId);
        await reopened.AcknowledgeAsync([observationId]);
        Assert.Equal(0, fixture.Provider.Fetches);
        output.WriteLine($"Native attribute observation {observationId}: directory={directory}; placeholder={placeholder}; move={move}; boundary={boundary}; original={before.LocalBinding}; rename succeeded without retry.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttributeObservationRechecksPathAfterReadingTheFinalSnapshot(bool directory)
    {
        const string relative = "original";
        AttributeCommitFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "publication-committed") { RelativePath = relative });
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string path = Path.Combine(fixture.Root, relative);
        string moved = Path.Combine(fixture.Root, "moved");
        if (directory) { Directory.CreateDirectory(path); }
        else { await File.WriteAllBytesAsync(path, [42], token); }
        CloudItem item = directory ? fixture.System.GetDirectory(relative) : fixture.System.GetFile(relative);
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "attribute-final-snapshot", "revision-1");
        await item.ConvertToPlaceholderAsync(identity, cancellationToken: token);
        CloudLocalFileBinding? original = (await item.InspectAsync(token)).LocalBinding;
        Assert.NotNull(original);
        LocalChangeSourceEvent observation = await CaptureNativeModificationAsync(fixture.Root, relative, () =>
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
            return Task.CompletedTask;
        }, token, LocalChangeSourceAction.AttributesModified);

        ControlledMetadataSource source = new();
        CloudSecurityInspection inspect = (handle, fullPath, kind, root) =>
        {
            LocalCloudItemInspection snapshot = CloudItemInspector.Inspect(handle, fullPath, kind, root);
            if (factory!.Resume.Task.IsCompleted)
            {
                // Replace the path after the last snapshot has read the original handle.
                Assert.Equal(original, snapshot.LocalBinding);
                if (directory)
                {
                    Directory.Move(path, moved);
                    Directory.CreateDirectory(path);
                }
                else
                {
                    File.Move(path, moved);
                    File.WriteAllBytes(path, [43]);
                }
            }
            return snapshot;
        };
        await using CloudLocalChangeFeed feed = CloudLocalChangeFeed.CreateForTesting(fixture.Root, factory!.Store!, new(), source, inspect);
        await feed.StartAsync(token);
        Guid operationId;
        try
        {
            await source.EmitAsync(observation);
            operationId = await factory.Paused.Task.WaitAsync(token);
        }
        finally { factory.Resume.TrySetResult(); }

        Assert.True((await feed.ReadBatchAsync(token)).RequiresFullRescan);
        await feed.AcknowledgeFullRescanAsync(feed.BeginFullRescan(), token);
        CloudLocalChange change = Assert.Single((await feed.ReadBatchAsync(token)).Changes);
        Assert.Equal((operationId, factory.PublishedSequence, relative, (Guid?)null),
            (change.OperationId, (long?)change.Sequence, change.RelativePath, change.ItemId));
        Assert.NotEqual(original, (await item.InspectAsync(token)).LocalBinding);
    }

    private sealed class AttributeCommitFactory(string path, string boundary) : ICloudStateStoreFactory
    {
        private readonly string _boundary = boundary;
        private int _paused;
        private Guid? _committed;
        internal string? RelativePath { get; set; }
        internal ICloudStateStore? Inner { get; private set; }
        internal ICloudStateStore? Store { get; private set; }
        internal long? PublishedSequence { get; set; }
        internal TaskCompletionSource<Guid> Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ICloudStateStore> OpenAsync(CloudStateStoreContext context, CancellationToken cancellationToken = default)
        {
            Inner = await new SqliteCloudStateStoreFactory(path).OpenAsync(context, cancellationToken);
            return Store = new AttributeCommitStore(Inner, this);
        }

        private async ValueTask PauseAsync(Guid operationId, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _paused, 1) != 0) { return; }
            Paused.TrySetResult(operationId);
            await Resume.Task.WaitAsync(cancellationToken);
        }

        private sealed class AttributeCommitStore(ICloudStateStore inner, AttributeCommitFactory owner) : ICloudStateStore
        {
            public async ValueTask<ICloudStateTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
            {
                if (owner._boundary == "publication-start" && owner._committed is Guid operationId) { await owner.PauseAsync(operationId, cancellationToken); }
                return new AttributeCommitTransaction(await inner.BeginTransactionAsync(cancellationToken), owner);
            }
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }

        private sealed class AttributeCommitTransaction(ICloudStateTransaction inner, AttributeCommitFactory owner) : ICloudStateTransaction
        {
            public ICloudItemStateRepository Items => inner.Items;
            public ICloudCheckpointRepository Checkpoints => inner.Checkpoints;
            public ICloudOperationJournal Operations => inner.Operations;
            public ICloudConflictRepository Conflicts => inner.Conflicts;
            public ICloudRemoteBatchRepository RemoteBatches => inner.RemoteBatches;
            public ICloudEchoSuppressionRepository EchoSuppressions => inner.EchoSuppressions;
            public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
            {
                IReadOnlyList<CloudStateCheckpoint> receipts = await inner.Checkpoints.ListAsync(CloudLocalChangeFeed.SecurityValidationPrefix, cancellationToken);
                CloudStateCheckpoint? receipt = receipts.FirstOrDefault(value =>
                    LocalChangePayload.Decode(value.Value).RelativePath == owner.RelativePath);
                Guid? operationId = receipt is null ? null : Guid.ParseExact(receipt.Name[CloudLocalChangeFeed.SecurityValidationPrefix.Length..], "N");
                CloudOperationJournalEntry? published = owner._committed is Guid committed
                    ? await inner.Operations.GetAsync(committed, cancellationToken) : null;
                bool publishing = published is not null;
                if (published is not null) { owner.PublishedSequence ??= published.Sequence; }
                if (owner._boundary == "staging" && operationId is Guid staged) { await owner.PauseAsync(staged, cancellationToken); }
                if (owner._boundary == "publication-commit" && publishing) { await owner.PauseAsync(owner._committed!.Value, cancellationToken); }
                await inner.CommitAsync(cancellationToken);
                if (operationId.HasValue) { owner._committed = operationId; }
                if (owner._boundary == "publication-committed" && publishing) { await owner.PauseAsync(owner._committed!.Value, cancellationToken); }
            }
            public ValueTask RollbackAsync(CancellationToken cancellationToken = default) => inner.RollbackAsync(cancellationToken);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
