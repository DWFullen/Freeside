using System.Text.Json;
using Freeside.Core.Fakes;
using Freeside.Core.Uploads;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Uploads;

/// <summary>
/// PLACEHOLDER(quarantine-storage) stand-in, regtest only: the quarantine on local disk under
/// <c>Uploads:FakeRoot</c>. The write grant is <c>/uploads/fake/{token}</c> on the web host, where
/// the token is an encrypted, expiring reference to one blob. Like a write-only SAS it accepts
/// Azure's Put Block (<c>PUT ?comp=block&amp;blockid=</c>) and nothing else, so the same uploader works.
/// </summary>
public sealed class FakeQuarantineStore(IOptions<UploadOptions> options, IDataProtectionProvider dataProtection, TimeProvider time) : IQuarantineStore, IFakeService
{
    public const string PathPrefix = "/uploads/fake/";

    private const string _purpose = "Freeside.Uploads.FakeGrant.v1";

    public string Root => options.Value.FakeRoot ?? Path.Combine(Path.GetTempPath(), "freeside-quarantine");

    public Task<UploadTarget> GrantWriteAsync(string blobName, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        var token = Protector().Protect(JsonSerializer.Serialize(new Token(blobName)), lifetime);
        return Task.FromResult(new UploadTarget(new Uri(PathPrefix + token, UriKind.Relative), time.GetUtcNow() + lifetime));
    }

    /// <summary>The blob a token grants writing to, or null if it's expired or forged.</summary>
    public string? Resolve(string token)
    {
        try
        {
            return JsonSerializer.Deserialize<Token>(Protector().Unprotect(token))?.BlobName;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Stores one block, as Azure's Put Block does.</summary>
    public async Task PutBlockAsync(string blobName, string blockId, Stream content, long maxBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var folder = BlocksFolder(blobName);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, BlockFile(blockId));
        var partial = path + ".part";
        await using (var file = File.Create(partial))
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    throw new InvalidDataException("The block is too large.");
                }

                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }

        File.Move(partial, path, overwrite: true);
    }

    public Task<IReadOnlyDictionary<string, long>> UncommittedBlocksAsync(string blobName, CancellationToken cancellationToken = default)
    {
        var folder = BlocksFolder(blobName);
        IReadOnlyDictionary<string, long> blocks = Directory.Exists(folder)
            ? Directory.GetFiles(folder).Where(f => !f.EndsWith(".part", StringComparison.Ordinal))
                .ToDictionary(f => BlockIdOf(Path.GetFileName(f)), f => new FileInfo(f).Length, StringComparer.Ordinal)
            : new Dictionary<string, long>(StringComparer.Ordinal);
        return Task.FromResult(blocks);
    }

    public async Task<long> CommitAsync(string blobName, IReadOnlyList<string> blockIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(blockIds);
        var folder = BlocksFolder(blobName);
        var target = BlobPath(blobName);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using (var output = File.Create(target))
        {
            foreach (var id in blockIds)
            {
                await using var block = File.OpenRead(Path.Combine(folder, BlockFile(id)));
                await block.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }
        }

        Directory.Delete(folder, recursive: true);
        return new FileInfo(target).Length;
    }

    public async Task WriteAsync(string blobName, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var target = BlobPath(blobName);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        await content.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
    }

    public Task<Stream> OpenReadAsync(string blobName, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream>(File.OpenRead(BlobPath(blobName)));

    public Task DeleteAsync(string blobName, CancellationToken cancellationToken = default)
    {
        File.Delete(BlobPath(blobName));
        var folder = BlocksFolder(blobName);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        return Task.CompletedTask;
    }

    private string BlobPath(string blobName) => Path.Combine(Root, "blobs", Safe(blobName));

    private string BlocksFolder(string blobName) => Path.Combine(Root, "blocks", Safe(blobName));

    // Blob names are uploads/{guid}; block IDs are base64. Hex keeps both inside the folder.
    private static string Safe(string name) => Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(name));

    private static string BlockFile(string blockId) => Convert.ToHexStringLower(Convert.FromBase64String(blockId));

    private static string BlockIdOf(string file) => Convert.ToBase64String(Convert.FromHexString(file));

    private ITimeLimitedDataProtector Protector() => dataProtection.CreateProtector(_purpose).ToTimeLimitedDataProtector();

    private sealed record Token(string BlobName);
}
