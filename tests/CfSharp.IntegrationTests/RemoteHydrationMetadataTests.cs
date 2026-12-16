namespace CfSharp.IntegrationTests;

public sealed partial class CloudContentConfirmationTests
{
    [Theory]
    [InlineData(false, false, false, null)]
    [InlineData(true, false, false, null)]
    [InlineData(true, true, false, null)]
    [InlineData(true, false, true, null)]
    [InlineData(true, false, false, 500)]
    [InlineData(true, false, true, 0)]
    public async Task RemoteUpsertConvergesAfterOrdinaryRead(bool hydrate, bool readRanges, bool useRootAlias, int? validationDelayMilliseconds)
    {
        byte[] initial = Enumerable.Repeat((byte)0x42, 65_537).ToArray();
        byte[] replacement = Enumerable.Repeat((byte)0x39, 91_017).ToArray();
        AccessJournalFactory? factory = null;
        int validations = 0;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), hydrationContent: initial,
            hydrationPolicy: readRanges ? CloudHydrationPolicy.Partial : CloudHydrationPolicy.Progressive,
            useRootAlias: useRootAlias, validation: validationDelayMilliseconds is null ? null : AcceptAfterDelayAsync);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        CancellationToken token = deadline.Token;
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed();
        await feed.StartAsync(token);
        Guid itemId = Guid.NewGuid();
        string path = fixture.File.RelativePath;
        DateTimeOffset originalTime = new(2026, 11, 25, 1, 0, 0, TimeSpan.Zero);
        const string remoteId = "resident-remote-update";
        Assert.Empty(await ReadJournalAsync());
        CloudRemoteChange birth = new("birth", CloudRemoteChangeKind.FileUpsert, remoteId, "v1", CloudItemKind.File,
            path, itemId, length: initial.Length,
            metadata: CloudPlaceholderMetadata.CreateFileBuilder().WithLastWriteTime(originalTime).Build());
        CloudRemoteApplyResult born = await fixture.System.ApplyRemoteChangesAsync(new("resident-birth", ReadOnlyMemory<byte>.Empty, [birth], new byte[] { 1 }),
            cancellationToken: token);
        Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(born.Entries).Status);
        await Task.Delay(TimeSpan.FromSeconds(2), token);
        CloudItemSnapshot before = await fixture.File.InspectAsync(token);
        Assert.Equal(CloudContentAvailability.OnlineOnly, before.ContentAvailability);
        Assert.Empty(await ReadJournalAsync());

        if (hydrate)
        {
            if (readRanges)
            {
                await fixture.File.HydrateAsync(new(0, Environment.SystemPageSize), token);
                Assert.Equal(CloudContentAvailability.PartiallyAvailable, (await fixture.File.InspectAsync(token)).ContentAvailability);
            }
            Assert.Equal(initial, await File.ReadAllBytesAsync(fixture.File.FullPath, token));
            Assert.True(fixture.Provider.Fetches > 0);
            if (validationDelayMilliseconds is not null) { Assert.True(Volatile.Read(ref validations) > 0); }
            int fetches = fixture.Provider.Fetches;
            Assert.Equal(initial, await File.ReadAllBytesAsync(fixture.File.FullPath, token));
            Assert.Equal(fetches, fixture.Provider.Fetches);
        }
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        CloudItemSnapshot after = await fixture.File.InspectAsync(token);
        Assert.Equal(CloudSynchronizationState.InSync, after.SynchronizationState);
        Assert.Equal(hydrate ? CloudContentAvailability.FullyAvailable : CloudContentAvailability.OnlineOnly, after.ContentAvailability);
        Assert.Equal((before.LocalBinding, before.ItemId, before.RemoteRevision), (after.LocalBinding, after.ItemId, after.RemoteRevision));
        IReadOnlyList<CloudOperationJournalEntry> afterRead = await ReadJournalAsync();
        Assert.True(afterRead.Count == 0, $"Attributes {before.Attributes:X} -> {after.Attributes:X}. " +
            $"States {before.PlaceholderState} -> {after.PlaceholderState}. Operations: {string.Join(", ", afterRead.Select(row => row.Kind))}.");
        fixture.Provider.ReplaceContent(replacement);
        CloudRemoteChange update = new("update", CloudRemoteChangeKind.FileUpsert, remoteId, "v2", CloudItemKind.File,
            path, itemId, previousRemoteRevision: "v1", length: replacement.Length,
            metadata: CloudPlaceholderMetadata.CreateFileBuilder().WithLastWriteTime(originalTime.AddHours(1)).Build());
        CloudRemoteChangeBatch batch = new("resident-update", new byte[] { 1 }, [update], new byte[] { 2 });
        CloudRemoteApplyResult applied = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        CloudRemoteApplyEntryResult outcome = Assert.Single(applied.Entries);
        Assert.True(outcome.Status == CloudRemoteApplyEntryStatus.Applied, $"Outcome {outcome.Status}/{outcome.Conflict?.Reason}: {outcome.Error}");
        Assert.Empty(applied.ConflictIds);
        Assert.Equal(batch.FinalCursor.ToArray(), applied.SafeCursor.ToArray());
        Assert.Equal(replacement, await File.ReadAllBytesAsync(fixture.File.FullPath, token));
        await feed.DisposeAsync();
        IReadOnlyList<CloudOperationJournalEntry> afterUpdate = await ReadJournalAsync();
        Assert.DoesNotContain(afterUpdate, row => row.Kind == CloudStateOperationKind.ContentUpdate);
        await fixture.RestartAsync();
        CloudItemSnapshot reopened = await fixture.File.InspectAsync(token);
        Assert.Equal((before.LocalBinding, itemId, "v2"), (reopened.LocalBinding, reopened.ItemId, reopened.RemoteRevision));
        CloudRemoteApplyResult replay = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.Equal(CloudRemoteApplyEntryStatus.AlreadyApplied, Assert.Single(replay.Entries).Status);
        Assert.Equal(batch.FinalCursor.ToArray(), replay.SafeCursor.ToArray());
        int finalFetches = fixture.Provider.Fetches;
        Assert.Equal(replacement, await File.ReadAllBytesAsync(fixture.File.FullPath, token));
        Assert.Equal(finalFetches, fixture.Provider.Fetches);
        Assert.Equal(afterUpdate.Select(row => (row.OperationId, row.Sequence, row.Kind)),
            (await ReadJournalAsync()).Select(row => (row.OperationId, row.Sequence, row.Kind)));

        if (readRanges)
        {
            CloudRemoteApplyOptions authorized = CloudRemoteApplyOptions.Default with { PreserveUnsynchronizedLocalContent = false };
            const string movedPath = "resident-moved.bin";
            CloudRemoteChange move = new("move", CloudRemoteChangeKind.Move, remoteId, "v3", CloudItemKind.File,
                movedPath, itemId, previousRemoteRevision: "v2", previousRelativePath: path);
            CloudRemoteApplyResult moved = await fixture.System.ApplyRemoteChangesAsync(new("resident-move", new byte[] { 2 },
                [move], new byte[] { 3 }), authorized, token);
            Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(moved.Entries).Status);
            Assert.False(File.Exists(fixture.File.FullPath));
            CloudFile movedFile = fixture.System.GetFile(movedPath);
            Assert.Equal(before.LocalBinding, (await movedFile.InspectAsync(token)).LocalBinding);
            Assert.Equal(replacement, await File.ReadAllBytesAsync(movedFile.FullPath, token));

            CloudRemoteChange delete = new("delete", CloudRemoteChangeKind.Delete, remoteId, "v4", CloudItemKind.File,
                movedPath, itemId, previousRemoteRevision: "v3");
            CloudRemoteApplyResult deleted = await fixture.System.ApplyRemoteChangesAsync(new("resident-delete", new byte[] { 3 },
                [delete], new byte[] { 4 }), authorized, token);
            Assert.Equal(CloudRemoteApplyEntryStatus.Applied, Assert.Single(deleted.Entries).Status);
            Assert.Equal(new byte[] { 4 }, deleted.SafeCursor.ToArray());
            Assert.False(File.Exists(movedFile.FullPath));
        }

        async Task<IReadOnlyList<CloudOperationJournalEntry>> ReadJournalAsync()
        {
            await using ICloudStateTransaction read = await factory!.Store!.BeginTransactionAsync(token);
            return await read.Operations.ListByItemIdAsync(itemId, 64, token);
        }

        async ValueTask<CloudProviderValidationResult> AcceptAfterDelayAsync(CloudProviderValidateDataRequest request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(validationDelayMilliseconds!.Value, cancellationToken);
            Interlocked.Increment(ref validations);
            return CloudProviderValidationResult.Accepted();
        }
    }

    [Fact]
    public async Task RejectedHydrationValidationPreservesALocalAttributeEdit()
    {
        byte[] content = Enumerable.Repeat((byte)0x42, 65_537).ToArray();
        AccessJournalFactory? factory = null;
        TaskCompletionSource validationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishValidation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), hydrationContent: content,
            validation: RejectAsync);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "rejected-hydration", "v1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(file.RelativePath, identity, content.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();

        ControlledMetadataSource source = new();
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source))
        {
            await feed.StartAsync(token);
            Task<byte[]> read = File.ReadAllBytesAsync(file.FullPath, token);
            LocalChangeSourceEvent edit;
            try
            {
                await validationStarted.Task.WaitAsync(token);
                edit = await CaptureNativeModificationAsync(fixture.Root, file.RelativePath, () =>
                {
                    File.SetAttributes(file.FullPath, File.GetAttributes(file.FullPath) | FileAttributes.Hidden);
                    return Task.CompletedTask;
                }, token, LocalChangeSourceAction.AttributesModified, HasHiddenAttribute);
            }
            finally { finishValidation.TrySetResult(); }

            await Assert.ThrowsAnyAsync<IOException>(() => read.WaitAsync(token));
            await source.EmitAsync(edit);
        }

        CloudOperationJournalEntry row = Assert.Single(await AccessRowsAsync(factory!));
        Assert.Equal((CloudStateOperationKind.MetadataUpdate, identity.ItemId), (row.Kind, row.ItemId));
        Assert.Equal(file.RelativePath, LocalChangePayload.Decode(row.Payload).RelativePath);
        CloudItemSnapshot current = await file.InspectAsync(token);
        Assert.True(current.Attributes!.Value.HasFlag(FileAttributes.Hidden));
        Assert.True(current.ValidatedDataSize < content.Length);

        async ValueTask<CloudProviderValidationResult> RejectAsync(CloudProviderValidateDataRequest request,
            CancellationToken cancellationToken)
        {
            validationStarted.TrySetResult();
            await finishValidation.Task.WaitAsync(cancellationToken);
            return CloudProviderValidationResult.Rejected();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HydrationEvidenceDoesNotConsumeALocalAttributeEdit(bool deliverHydrationFirst)
    {
        byte[] content = Enumerable.Repeat((byte)0x42, 65_537).ToArray();
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), hydrationContent: content);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        string relativePath = fixture.File.RelativePath;
        ControlledMetadataSource source = new();
        Guid itemId = Guid.NewGuid();
        Guid peerId = Guid.NewGuid();
        const string peerPath = "peer.bin";
        Guid[] earlierOperations = [];
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source))
        {
            await feed.StartAsync(token);
            CloudRemoteApplyResult birth = await fixture.System.ApplyRemoteChangesAsync(new("birth", ReadOnlyMemory<byte>.Empty,
                [Upsert("birth-file", relativePath, itemId, "v1"), Upsert("birth-peer", peerPath, peerId, "v1")], new byte[] { 1 }),
                cancellationToken: token);
            Assert.All(birth.Entries, entry => Assert.Equal(CloudRemoteApplyEntryStatus.Applied, entry.Status));
            LocalChangeSourceEvent hydration = await CaptureNativeModificationAsync(fixture.Root, relativePath,
                async () => Assert.Equal(content, await File.ReadAllBytesAsync(fixture.File.FullPath, token)),
                token, LocalChangeSourceAction.AttributesModified, IsCleanResidentAttribute);

            if (deliverHydrationFirst)
            {
                await source.EmitAsync(hydration);
                const string fence = "after-hydration";
                Directory.CreateDirectory(Path.Combine(fixture.Root, fence));
                await source.EmitAsync(new(LocalChangeSourceAction.Created, fence));
                await WaitForAccessRowsAsync(factory!, rows => rows.Any(row => LocalChangePayload.Decode(row.Payload).RelativePath == fence));
                // A platform that could not match the hydration notification exactly retains
                // it. In either case the later edit must add a distinct durable operation.
                earlierOperations = (await AccessRowsAsync(factory!)).Where(row => row.ItemId == itemId)
                    .Select(row => row.OperationId).ToArray();
                Assert.InRange(earlierOperations.Length, 0, 1);
            }

            LocalChangeSourceEvent edit = await CaptureNativeModificationAsync(fixture.Root, relativePath, () =>
            {
                File.SetAttributes(fixture.File.FullPath, File.GetAttributes(fixture.File.FullPath) | FileAttributes.Hidden);
                return Task.CompletedTask;
            }, token, LocalChangeSourceAction.AttributesModified, HasHiddenAttribute);
            if (!deliverHydrationFirst) { await source.EmitAsync(hydration); }
            await source.EmitAsync(edit);
        }

        CloudOperationJournalEntry[] beforeRestart = (await AccessRowsAsync(factory!)).Where(row => row.ItemId == itemId).ToArray();
        Assert.Equal(deliverHydrationFirst ? earlierOperations.Length + 1 : 2, beforeRestart.Length);
        Assert.Equal(earlierOperations, beforeRestart.Take(earlierOperations.Length).Select(row => row.OperationId));
        Assert.All(beforeRestart, row => Assert.Equal(CloudStateOperationKind.MetadataUpdate, row.Kind));
        CloudLocalFileBinding? binding = (await fixture.File.InspectAsync(token)).LocalBinding;
        await fixture.RestartAsync();
        Assert.Equal(beforeRestart.Select(row => (row.OperationId, row.Sequence)),
            (await AccessRowsAsync(factory!)).Where(row => row.ItemId == itemId).Select(row => (row.OperationId, row.Sequence)));
        CloudRemoteChangeBatch batch = new("update", new byte[] { 1 },
            [Upsert("update-file", relativePath, itemId, "v2", "v1"), Upsert("update-peer", peerPath, peerId, "v2", "v1")], new byte[] { 2 });
        CloudRemoteApplyResult result = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        Assert.Collection(result.Entries,
            entry =>
            {
                Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, entry.Status);
                Assert.Equal(CloudRemoteConflictReason.Metadata, entry.Conflict!.Reason);
            },
            entry => Assert.Equal(CloudRemoteApplyEntryStatus.Applied, entry.Status));
        CloudItemSnapshot retained = await fixture.File.InspectAsync(token);
        Assert.Equal((binding, itemId, "v1"), (retained.LocalBinding, retained.ItemId, retained.RemoteRevision));
        Assert.True(retained.Attributes!.Value.HasFlag(FileAttributes.Hidden));
        Assert.Equal(content, await File.ReadAllBytesAsync(fixture.File.FullPath, token));
        Assert.Equal(batch.FinalCursor.ToArray(), result.SafeCursor.ToArray());
        Assert.Equal(beforeRestart.Select(row => (row.OperationId, row.Sequence)),
            (await AccessRowsAsync(factory!)).Where(row => row.ItemId == itemId).Select(row => (row.OperationId, row.Sequence)));

        CloudRemoteChange Upsert(string changeId, string path, Guid id, string revision, string? previous = null) =>
            new(changeId, CloudRemoteChangeKind.FileUpsert, path, revision, CloudItemKind.File, path, id,
                previousRemoteRevision: previous, length: content.Length, metadata: CloudPlaceholderMetadata.CreateFileBuilder().Build());
    }

    [Fact]
    public async Task AttributeEditDuringHydrationVerificationPreservesBothObservations()
    {
        byte[] bytes = Enumerable.Repeat((byte)0x42, 65_537).ToArray();
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), hydrationContent: bytes);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "concurrent-hydration-metadata", "v1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(file.RelativePath, identity, bytes.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();

        ControlledMetadataSource source = new();
        CloudHydrationAttributeEvidence evidence = new();
        int inspections = 0;
        await using (CloudLocalChangeFeed feed = new(fixture.Root, factory!.Store!, new(), source,
            securityInspection: (handle, path, kind, root) =>
            {
                if (Interlocked.Increment(ref inspections) == 2)
                { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden); }
                return CloudItemInspector.Inspect(handle, path, kind, root);
            }, hydrationAttributes: evidence))
        {
            await feed.StartAsync(token);
            LocalCloudItemInspection before = CloudItemInspector.Inspect(file.FullPath, CloudItemKind.File, fixture.Root);
            CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>(before.LocalBinding);
            CloudHydrationAttributeEvidence.Probe probe = Assert.IsType<CloudHydrationAttributeEvidence.Probe>(evidence.Begin(binding));
            LocalChangeSourceEvent hydration = await CaptureNativeModificationAsync(fixture.Root, file.RelativePath,
                async () => Assert.Equal(bytes, await File.ReadAllBytesAsync(file.FullPath, token)), token,
                LocalChangeSourceAction.AttributesModified, IsCleanResidentAttribute);
            LocalCloudItemInspection after = CloudItemInspector.Inspect(file.FullPath, CloudItemKind.File, fixture.Root);
            evidence.Complete(binding, probe, file.FullPath, before, after);
            Assert.True(await probe.Completion.Task is not null,
                $"Attributes {before.Attributes:X} -> {after.Attributes:X}. States {before.PlaceholderState} -> {after.PlaceholderState}. " +
                $"Times {before.CreationTime:O}/{before.LastWriteTime:O}/{before.ChangeTime} -> " +
                $"{after.CreationTime:O}/{after.LastWriteTime:O}/{after.ChangeTime}. " +
                $"Validated/modified data {before.ValidatedDataSize}/{before.ModifiedDataSize} -> {after.ValidatedDataSize}/{after.ModifiedDataSize}.");

            LocalChangeSourceEvent edit = await CaptureNativeModificationAsync(fixture.Root, file.RelativePath,
                () => source.EmitAsync(hydration).AsTask(), token, LocalChangeSourceAction.AttributesModified, HasHiddenAttribute);
            Assert.True(edit.AttributeChange!.Value.Attributes.HasFlag(FileAttributes.Hidden));
            await source.EmitAsync(edit);
        }

        IReadOnlyList<CloudOperationJournalEntry> rows = await AccessRowsAsync(factory!);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal((CloudStateOperationKind.MetadataUpdate, identity.ItemId), (row.Kind, row.ItemId)));
        Assert.NotEqual(rows[0].OperationId, rows[1].OperationId);
        Assert.True(File.GetAttributes(file.FullPath).HasFlag(FileAttributes.Hidden));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public async Task RemoteFileUpsertProtectsContentBeforeTheContentNoticeArrives(bool afterPreparation, bool requiresReconciliation,
        bool duringResolution)
    {
        byte[] initial = "seed"u8.ToArray();
        byte[] local = "edit"u8.ToArray();
        MetadataFaultFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path, "preparation-paused-after"),
            hydrationContent: initial);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "metadata-then-content", "v1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(file.RelativePath, identity, initial.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        Assert.Equal(initial, await File.ReadAllBytesAsync(file.FullPath, token));

        if (!afterPreparation) { await WriteLocalChangesAsync(); }
        CloudRemoteChange upsert = new("update", CloudRemoteChangeKind.FileUpsert, identity.RemoteId, "v2", CloudItemKind.File,
            file.RelativePath, identity.ItemId, previousRemoteRevision: "v1", length: 0,
            metadata: CloudPlaceholderMetadata.CreateFileBuilder().Build());
        CloudRemoteChangeBatch batch = new("metadata-then-content", new byte[] { 1 }, [upsert], new byte[] { 2 });
        MetadataOnlyResolver resolver = new(duringResolution ? WriteLocalContentAsync : null);
        factory!.Armed = afterPreparation;
        Task<CloudRemoteApplyResult> apply = fixture.System.ApplyRemoteChangesAsync(batch,
            new() { SuppressLocalEcho = false, ConflictResolver = resolver }, token).AsTask();
        if (afterPreparation)
        {
            try
            {
                await factory.OutcomePaused.Task.WaitAsync(token);
                await WriteLocalChangesAsync();
            }
            finally { factory.ResumeOutcome.TrySetResult(); }
        }

        CloudRemoteApplyResult result = await apply.WaitAsync(token);
        Assert.Equal(duringResolution ? CloudRemoteConflictReason.Metadata : CloudRemoteConflictReason.Content, resolver.Reason);
        CloudRemoteApplyEntryResult outcome = Assert.Single(result.Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, outcome.Status);
        Assert.Equal(CloudRemoteConflictReason.Content, outcome.Conflict!.Reason);
        Assert.Single(result.ConflictIds);
        Assert.Equal(batch.FinalCursor.ToArray(), result.SafeCursor.ToArray());
        Assert.Equal(local, await File.ReadAllBytesAsync(file.FullPath, token));
        Assert.Equal("v1", (await file.InspectAsync(token)).RemoteRevision);
        await using ICloudStateTransaction read = await factory.Store!.BeginTransactionAsync(token);
        Assert.Equal(CloudStateOperationKind.MetadataUpdate, Assert.Single(await read.Operations.ListAsync(10, token)).Kind);

        async Task WriteLocalChangesAsync()
        {
            File.SetAttributes(file.FullPath, File.GetAttributes(file.FullPath) | FileAttributes.Hidden);
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            await using (ICloudStateTransaction state = await factory!.Store!.BeginTransactionAsync(token))
            {
                LocalChangePayload payload = new(file.RelativePath, null, false, observedAt);
                await state.Operations.EnqueueAsync(new(Guid.NewGuid(), CloudStateOperationKind.MetadataUpdate,
                    requiresReconciliation ? null : identity.ItemId, payload.Encode(), observedAt), token);
                if (requiresReconciliation)
                {
                    RemoteMetadataIntent pending = RemoteMetadataIntent.Decode(Assert.Single(await state.Checkpoints
                        .ListAsync(RemoteMetadataIntent.ItemPrefix(identity.ItemId), token)));
                    await (pending with { RequiresReconciliation = true }).PersistAsync(state.Checkpoints, observedAt, token);
                }
                await state.CommitAsync(token);
            }
            if (!duringResolution) { await WriteLocalContentAsync(); }
        }

        async Task WriteLocalContentAsync()
        {
            await using (FileStream writer = new(file.FullPath, FileMode.Open, FileAccess.Write, FileShare.Read))
            { await writer.WriteAsync(local, token); }
            LocalCloudItemInspection dirty = CloudItemInspector.Inspect(file.FullPath, CloudItemKind.File, fixture.Root);
            Assert.Equal(CloudSynchronizationState.NotInSync, dirty.SynchronizationState);
            Assert.True(dirty.ModifiedDataSize > 0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredMetadataConflictKeepRemoteRequiresCleanFileContent(bool editAfterConflict)
    {
        byte[] initial = "seed"u8.ToArray();
        byte[] local = "edit"u8.ToArray();
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path), hydrationContent: initial);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        CloudFile file = fixture.File;
        CloudPlaceholderIdentity identity = new(Guid.NewGuid(), "deferred-metadata-conflict", "v1");
        (await fixture.System.Root.CreatePlaceholdersAsync([
            CloudFilePlaceholderSpec.CreateBuilder(file.RelativePath, identity, initial.Length).WithInSyncState(true).Build(),
        ], cancellationToken: token)).ThrowIfAnyFailed();
        Assert.Equal(initial, await File.ReadAllBytesAsync(file.FullPath, token));

        ControlledMetadataSource source = new();
        await using (CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source))
        {
            await feed.StartAsync(token);
            await source.EmitAsync(await CaptureNativeModificationAsync(fixture.Root, file.RelativePath, () =>
            {
                File.SetAttributes(file.FullPath, File.GetAttributes(file.FullPath) | FileAttributes.Hidden);
                return Task.CompletedTask;
            }, token, LocalChangeSourceAction.AttributesModified, HasHiddenAttribute));
            CloudLocalChange original = Assert.Single((await feed.ReadBatchAsync(token)).Changes);
            Assert.Equal((CloudLocalChangeKind.MetadataUpdate, identity.ItemId), (original.Kind, original.ItemId));
        }

        CloudItemSnapshot before = await file.InspectAsync(token);
        CloudRemoteChange upsert = new("truncate", CloudRemoteChangeKind.FileUpsert, identity.RemoteId, "v2", CloudItemKind.File,
            file.RelativePath, identity.ItemId, previousRemoteRevision: "v1", length: 0,
            metadata: CloudPlaceholderMetadata.CreateFileBuilder().Build());
        CloudRemoteChangeBatch batch = new("deferred-metadata-conflict", new byte[] { 1 }, [upsert], new byte[] { 2 });
        CloudRemoteApplyResult result = await fixture.System.ApplyRemoteChangesAsync(batch, cancellationToken: token);
        CloudRemoteApplyEntryResult blocked = Assert.Single(result.Entries);
        Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, blocked.Status);
        Assert.Equal(CloudRemoteConflictReason.Metadata, blocked.Conflict!.Reason);
        Assert.Equal(batch.FinalCursor.ToArray(), result.SafeCursor.ToArray());
        Guid conflictId = Assert.Single(result.ConflictIds);
        IReadOnlyList<CloudOperationJournalEntry> originalRows = await AccessRowsAsync(factory!);
        Assert.Single(originalRows);

        if (editAfterConflict)
        {
            await WriteAccessTestContentAsync(file.FullPath, local);
            CloudItemSnapshot dirty = await file.InspectAsync(token);
            Assert.Equal(CloudSynchronizationState.NotInSync, dirty.SynchronizationState);
            Assert.True(dirty.ModifiedDataSize > 0);
        }
        await fixture.RestartAsync();
        AssertOriginalAccessRows(originalRows, await AccessRowsAsync(factory!));
        CloudRemoteConflictRecord stored = Assert.Single(await fixture.System.ListRemoteConflictsAsync(token));
        Assert.Equal((conflictId, CloudRemoteConflictReason.Metadata), (stored.ConflictId, stored.Conflict.Reason));

        CloudRemoteApplyEntryResult resolved = await fixture.System.ResolveRemoteConflictAsync(conflictId,
            new(CloudRemoteConflictDecision.KeepRemote), token);
        CloudItemSnapshot after = await fixture.File.InspectAsync(token);
        Assert.Equal((before.LocalBinding, identity.ItemId), (after.LocalBinding, after.ItemId));
        if (editAfterConflict)
        {
            Assert.Equal(CloudRemoteApplyEntryStatus.Conflict, resolved.Status);
            Assert.Equal(CloudRemoteConflictReason.Content, resolved.Conflict!.Reason);
            Assert.Equal("v1", after.RemoteRevision);
            Assert.Equal(local, await File.ReadAllBytesAsync(file.FullPath, token));
            Assert.Equal(conflictId, Assert.Single(await fixture.System.ListRemoteConflictsAsync(token)).ConflictId);
            AssertOriginalAccessRows(originalRows, await AccessRowsAsync(factory!));
        }
        else
        {
            Assert.Equal(CloudRemoteApplyEntryStatus.Applied, resolved.Status);
            Assert.Equal("v2", after.RemoteRevision);
            Assert.Empty(await File.ReadAllBytesAsync(file.FullPath, token));
            Assert.Empty(await fixture.System.ListRemoteConflictsAsync(token));
        }
    }

    private sealed class MetadataOnlyResolver(Func<Task>? beforeKeepRemote) : ICloudRemoteConflictResolver
    {
        internal CloudRemoteConflictReason? Reason { get; private set; }

        public async ValueTask<CloudRemoteConflictResolution> ResolveAsync(CloudRemoteConflict conflict, CancellationToken cancellationToken)
        {
            Reason = conflict.Reason;
            if (conflict.Reason != CloudRemoteConflictReason.Metadata) { return new(CloudRemoteConflictDecision.Defer); }
            if (beforeKeepRemote is not null) { await beforeKeepRemote(); }
            return new(CloudRemoteConflictDecision.KeepRemote);
        }
    }

    private static bool IsCleanResidentAttribute(LocalChangeSourceEvent change) =>
        change.AttributeChange is { PlaceholderState: CloudPlaceholderState.Placeholder | CloudPlaceholderState.InSync };

    private static bool HasHiddenAttribute(LocalChangeSourceEvent change) =>
        change.AttributeChange is { } observation && observation.Attributes.HasFlag(FileAttributes.Hidden);
}
