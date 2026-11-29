namespace CfSharp;

internal sealed class EmptyCheckpointRepository : ICloudCheckpointRepository
{
    internal static EmptyCheckpointRepository Instance { get; } = new();

    public ValueTask<CloudStateCheckpoint?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<CloudStateCheckpoint?>(null);
    }

    public ValueTask<IReadOnlyList<CloudStateCheckpoint>> ListAsync(string namePrefix, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<CloudStateCheckpoint>>([]);
    }

    public ValueTask UpsertAsync(CloudStateCheckpoint checkpoint, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask RemoveAsync(string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
