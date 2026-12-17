namespace CfSharp.Tests;

public sealed class CloudHydrationSizeEvidenceTests
{
    [Fact]
    public void OverlappingTransfersProtectSameLengthNoticesUntilReadsAdvance()
    {
        CloudHydrationSizeEvidence evidence = new();
        LocalSizeChange notice = SizeNotice(fileId: 8, length: 32, CloudFileProvenance.NextOrder());
        Assert.False(evidence.MayHaveProduced(notice));

        CloudHydrationSizeEvidence.Window first = evidence.Begin(fileId: 8, length: 32);
        CloudHydrationSizeEvidence.Window second = evidence.Begin(fileId: 8, length: 32);
        Assert.True(evidence.MayHaveProduced(notice));
        Assert.False(evidence.MayHaveProduced(SizeNotice(fileId: 8, length: 33, notice.ReadBoundary)));
        Assert.False(evidence.MayHaveProduced(SizeNotice(fileId: 9, length: 32, notice.ReadBoundary)));

        evidence.Complete(first);
        LocalSizeChange duringSecond = notice with { ReadBoundary = CloudFileProvenance.NextOrder() };
        Assert.True(evidence.MayHaveProduced(duringSecond));
        evidence.Complete(second);
        Assert.True(evidence.MayHaveProduced(duringSecond));
        Assert.False(evidence.MayHaveProduced(notice with { ReadBoundary = CloudFileProvenance.NextOrder() }));
    }

    [Fact]
    public void BoundedHistoryRetainsAnOrderingBoundaryForRetiredTransfers()
    {
        CloudHydrationSizeEvidence evidence = new();
        LocalSizeChange original = SizeNotice(fileId: 1, length: 32, CloudFileProvenance.NextOrder());
        for (int fileId = 1; fileId <= 4097; fileId++)
        {
            evidence.Complete(evidence.Begin(fileId, length: 32));
        }

        Assert.True(evidence.MayHaveProduced(original));
        Assert.False(evidence.MayHaveProduced(original with { ReadBoundary = CloudFileProvenance.NextOrder() }));
    }

    private static LocalSizeChange SizeNotice(ulong fileId, long length, long readBoundary) =>
        new(new(VolumeSerialNumber: 1, RootFileId: Guid.Empty, fileId, ParentFileId: 0, IsDirectory: false),
            length, CloudPlaceholderState.Placeholder, LastWriteTime: 0, ChangeTime: 0, readBoundary);
}
