namespace Freeside.Core.Uploads;

/// <summary>Where and how the developer's browser sends blocks: a URL for one blob, good only for writing, until <paramref name="ExpiresAt"/>.</summary>
public sealed record UploadTarget(Uri BlobUrl, DateTimeOffset ExpiresAt);

/// <summary>
/// The quarantine store for uploaded builds (#104; project.md §8): Azure Blob in production,
/// Azurite on regtest. Developers write blocks straight to it with a short-lived, write-only,
/// single-blob grant; only the server reads, commits and deletes. Buyers never get a URL for
/// anything in it.
/// </summary>
public interface IQuarantineStore
{
    /// <summary>A write-only grant for one blob. Block IDs come from <see cref="BlockIds.For"/>.</summary>
    Task<UploadTarget> GrantWriteAsync(string blobName, TimeSpan lifetime, CancellationToken cancellationToken = default);

    /// <summary>The blocks uploaded but not yet committed, with their sizes, so a client can resume.</summary>
    Task<IReadOnlyDictionary<string, long>> UncommittedBlocksAsync(string blobName, CancellationToken cancellationToken = default);

    /// <summary>Commits the blocks in order and returns the blob's size.</summary>
    Task<long> CommitAsync(string blobName, IReadOnlyList<string> blockIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a whole blob from the server, never over an existing one: title media (#205), which
    /// are small enough to pass through the web tier. Lands in the same quarantine and scan.
    /// </summary>
    Task WriteAsync(string blobName, Stream content, CancellationToken cancellationToken = default);

    /// <summary>Reads the committed blob (server side only).</summary>
    /// <exception cref="FileNotFoundException">The blob isn't there.</exception>
    Task<Stream> OpenReadAsync(string blobName, CancellationToken cancellationToken = default);

    /// <summary>Deletes the blob and any uncommitted blocks. Deleting a missing blob is not an error.</summary>
    Task DeleteAsync(string blobName, CancellationToken cancellationToken = default);
}

/// <summary>Block IDs: base64 of <c>blk-000000</c>, all the same length as Azure requires.</summary>
public static class BlockIds
{
    public const int MaxBlocks = 50_000;

    public static string For(int index) =>
        index is >= 0 and < MaxBlocks
            ? Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"blk-{index:D6}"))
            : throw new ArgumentOutOfRangeException(nameof(index), index, $"A blob has at most {MaxBlocks} blocks.");

    /// <summary>The blocks for a file of <paramref name="size"/> bytes in blocks of <paramref name="blockSize"/>.</summary>
    public static int CountFor(long size, long blockSize) => checked((int)((size + blockSize - 1) / blockSize));
}
