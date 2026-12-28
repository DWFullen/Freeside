using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using Freeside.Core.Uploads;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Uploads;

/// <summary>
/// The quarantine container in Azure Blob (#104; project.md §8). The developer's browser gets a
/// SAS for one blob with write permission only (it can put blocks, nothing else), over HTTPS, for
/// minutes. In production the SAS is a user-delegation SAS signed with a key from Entra ID, so no
/// account key exists; on regtest Azurite's well-known key signs a service SAS. The container is
/// private, and nothing mints a read grant for it.
/// </summary>
internal sealed class AzureQuarantineStore : IQuarantineStore
{
    private readonly BlobServiceClient _service;
    private readonly BlobContainerClient _container;
    private readonly bool _sharedKey;
    private readonly TimeProvider _time;

    public AzureQuarantineStore(IOptions<UploadOptions> options, TimeProvider time)
    {
        var azure = options.Value.Azure;
        _time = time;
        if (!string.IsNullOrEmpty(azure.ConnectionString))
        {
            _service = new BlobServiceClient(azure.ConnectionString);
            _sharedKey = true;
        }
        else
        {
            _service = new BlobServiceClient(new Uri(azure.ServiceUri!), new DefaultAzureCredential());
        }

        _container = _service.GetBlobContainerClient(azure.Container);
    }

    public async Task<UploadTarget> GrantWriteAsync(string blobName, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        await _container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: cancellationToken).ConfigureAwait(false);
        var blob = _container.GetBlockBlobClient(blobName);
        var now = _time.GetUtcNow();
        var expires = now + lifetime;
        var sas = new BlobSasBuilder
        {
            BlobContainerName = _container.Name,
            BlobName = blobName,
            Resource = "b",
            StartsOn = now.AddMinutes(-5),
            ExpiresOn = expires,

            // Azurite is plain http; Azure is always HTTPS.
            Protocol = _sharedKey ? SasProtocol.HttpsAndHttp : SasProtocol.Https,
        };
        sas.SetPermissions(BlobSasPermissions.Write);

        Uri url;
        if (_sharedKey)
        {
            url = blob.GenerateSasUri(sas);
        }
        else
        {
            var key = await _service.GetUserDelegationKeyAsync(sas.StartsOn, expires, cancellationToken).ConfigureAwait(false);
            url = new BlobUriBuilder(blob.Uri) { Sas = sas.ToSasQueryParameters(key.Value, _service.AccountName) }.ToUri();
        }

        return new UploadTarget(url, expires);
    }

    public async Task<IReadOnlyDictionary<string, long>> UncommittedBlocksAsync(string blobName, CancellationToken cancellationToken = default)
    {
        try
        {
            var list = await _container.GetBlockBlobClient(blobName).GetBlockListAsync(BlockListTypes.Uncommitted, cancellationToken: cancellationToken).ConfigureAwait(false);
            return list.Value.UncommittedBlocks.ToDictionary(b => b.Name, b => b.SizeLong, StringComparer.Ordinal);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return new Dictionary<string, long>(StringComparer.Ordinal);
        }
    }

    public async Task<long> CommitAsync(string blobName, IReadOnlyList<string> blockIds, CancellationToken cancellationToken = default)
    {
        var blob = _container.GetBlockBlobClient(blobName);
        await blob.CommitBlockListAsync(blockIds, cancellationToken: cancellationToken).ConfigureAwait(false);
        var properties = await blob.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return properties.Value.ContentLength;
    }

    public async Task WriteAsync(string blobName, Stream content, CancellationToken cancellationToken = default)
    {
        await _container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: cancellationToken).ConfigureAwait(false);
        await _container.GetBlobClient(blobName).UploadAsync(content, overwrite: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Stream> OpenReadAsync(string blobName, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _container.GetBlobClient(blobName).OpenReadAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new FileNotFoundException($"No blob {blobName} in quarantine.", blobName, ex);
        }
    }

    public Task DeleteAsync(string blobName, CancellationToken cancellationToken = default) =>
        _container.GetBlobClient(blobName).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken);
}
