using System.Diagnostics;
using System.Text.Json;

namespace CfSharp.IntegrationTests;

public sealed partial class CloudContentConfirmationTests
{
    [Fact]
    public async Task ProcessExitAfterNativeMarkReplaysTheRetainedProofAndRepairsSqlite()
    {
        await using Fixture fixture = await Fixture.StartAsync();
        byte[] content = "upload"u8.ToArray();
        await File.WriteAllBytesAsync(fixture.File.FullPath, content);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await fixture.File.InspectAsync()).LocalBinding);
        CloudContentConfirmationRequest request = Proof(binding, content, CloudContentPreparation.ConvertRegularFile);
        await ExitDuringConfirmationAsync(fixture, request, afterCommit: false);
        await fixture.RestartAsync();
        CloudItemSnapshot beforeReplay = await fixture.File.InspectAsync();
        Assert.Equal(CloudSynchronizationState.InSync, beforeReplay.SynchronizationState);
        Assert.Null(beforeReplay.RemoteRevision);
        Assert.Equal(binding, beforeReplay.LocalBinding);
        CloudContentConfirmationResult repaired = await fixture.File.ConfirmUploadedContentAsync(request);
        Assert.Equal(CloudContentConfirmationOutcome.AlreadyConfirmed, repaired.Outcome);
        Assert.False(repaired.NativeApplied);
        Assert.True(repaired.NativeConfirmationVerified);
        Assert.True(repaired.DurableProjectionCommitted);
        Assert.Equal(content.Length, repaired.BytesVerified);
        Assert.Equal(request.AcceptedIdentity.RemoteRevision, (await fixture.File.InspectAsync()).RemoteRevision);
        CloudContentConfirmationResult replay = await fixture.File.ConfirmUploadedContentAsync(request);
        Assert.Equal(CloudContentConfirmationOutcome.AlreadyConfirmed, replay.Outcome);
        Assert.False(replay.NativeApplied);
    }

    [Fact]
    public async Task ProcessExitAfterProjectionRequiresFreshReadsForTheRetainedBinding()
    {
        AccessJournalFactory? factory = null;
        await using Fixture fixture = await Fixture.StartAsync(path => factory = new(path));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));
        CancellationToken token = deadline.Token;
        string path = fixture.File.FullPath;
        string relative = fixture.File.RelativePath;
        await File.WriteAllBytesAsync(path, [1], token);
        LocalChangeSourceEvent old = await CaptureContentGrowthAsync(fixture.Root, relative, path, 2, token);
        CloudLocalFileBinding binding = Assert.IsType<CloudLocalFileBinding>((await fixture.File.InspectAsync(token)).LocalBinding);
        CloudContentConfirmationRequest request = Proof(binding, [1, 2], CloudContentPreparation.ConvertRegularFile);
        await ExitDuringConfirmationAsync(fixture, request, afterCommit: true);
        await fixture.RestartAsync();
        Assert.Equal(request.AcceptedIdentity.ItemId, (await fixture.File.InspectAsync(token)).ItemId);

        ControlledMetadataSource source = new();
        await using CloudLocalChangeFeed feed = fixture.System.CreateLocalChangeFeed(null, source);
        await feed.StartAsync(token);
        await File.WriteAllBytesAsync(path, [1], token);
        LocalChangeSourceEvent fresh = await CaptureContentGrowthAsync(fixture.Root, relative, path, 2, token);
        Assert.Equal(old.SizeChange!.Value.Identity, fresh.SizeChange!.Value.Identity);
        await source.EmitAsync(old);
        await source.EmitAsync(fresh);
        await WaitForAccessRowsAsync(factory!, rows => rows.Count == 2);
        IReadOnlyList<CloudOperationJournalEntry> rows = await AccessRowsAsync(factory!);
        Assert.Null(rows[0].ItemId);
        Assert.Equal(request.AcceptedIdentity.ItemId, rows[1].ItemId);
        Assert.True((await feed.BeginScanAsync(token)).RequiresFullRescan);
    }

    private static async Task ExitDuringConfirmationAsync(Fixture fixture, CloudContentConfirmationRequest request, bool afterCommit)
    {
        CloudLocalFileBinding binding = request.ExpectedBinding;
        string database = Path.Combine(Path.GetDirectoryName(fixture.Root)!, "state.db");
        // This retained application proof lives outside the root and the official state database.
        await File.WriteAllTextAsync(database + ".confirmation.json", JsonSerializer.Serialize(new
        {
            Volume = binding.VolumeSerialNumber,
            Root = binding.SyncRootFileId,
            File = binding.LocalFileId,
            Item = request.AcceptedIdentity.ItemId,
            Remote = request.AcceptedIdentity.RemoteId,
            Revision = request.AcceptedIdentity.RemoteRevision,
            Length = request.ExpectedLength,
            Hash = request.ExpectedSha256.ToArray(),
            AfterCommit = afterCommit,
        }));
        await fixture.System.DisposeAsync();
        ProcessStartInfo start = new("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(GetHarnessPath());
        start.ArgumentList.Add(database);
        start.ArgumentList.Add(fixture.Root);
        start.ArgumentList.Add("protected-confirmation");
        using Process child = Process.Start(start)!;
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(afterCommit ? 92 : 91, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
    }
}
