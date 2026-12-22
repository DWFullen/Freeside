using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Freeside.Core.Fakes;
using Freeside.Core.Uploads;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Uploads;

/// <summary>
/// Defender for Storage's on-upload scan, read from the blob index tags it writes (#106). The
/// developer's write-only grant can't set tags, and nothing is read before the last grant has
/// expired, so the tags describe the final bytes. A blob Defender found malicious is soft-deleted,
/// so a missing blob counts as malicious. Any value this code doesn't know fails closed.
/// </summary>
internal sealed class DefenderScanResults : IMalwareScanResults
{
    public const string ResultTag = "Malware Scanning scan result";
    public const string TimeTag = "Malware Scanning scan time UTC";

    private readonly BlobContainerClient _container;

    public DefenderScanResults(IOptions<UploadOptions> options)
    {
        var azure = options.Value.Azure;
        var service = !string.IsNullOrEmpty(azure.ConnectionString)
            ? new BlobServiceClient(azure.ConnectionString)
            : new BlobServiceClient(new Uri(azure.ServiceUri!), new DefaultAzureCredential());
        _container = service.GetBlobContainerClient(azure.Container);
    }

    public async Task<ScanVerdict> GetAsync(string blobName, CancellationToken cancellationToken = default)
    {
        IDictionary<string, string> tags;
        try
        {
            tags = (await _container.GetBlobClient(blobName).GetTagsAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value.Tags;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return new ScanVerdict(ScanOutcome.Malicious, "the blob is gone from quarantine (Defender soft-deletes malicious blobs)");
        }

        return Interpret(tags);
    }

    internal static ScanVerdict Interpret(IDictionary<string, string> tags)
    {
        if (!tags.TryGetValue(ResultTag, out var result))
        {
            return new ScanVerdict(ScanOutcome.Pending, "no scan result yet");
        }

        DateTimeOffset? at = tags.TryGetValue(TimeTag, out var time)
            && DateTimeOffset.TryParse(time, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
        return result switch
        {
            "No threats found" => new ScanVerdict(ScanOutcome.Clean, result, at),
            "Malicious" => new ScanVerdict(ScanOutcome.Malicious, result, at),
            _ => new ScanVerdict(ScanOutcome.Failed, $"scan result '{result}'", at),
        };
    }
}

/// <summary>
/// The regtest stand-in for the scanner: reads the blob and calls it malicious if it contains the
/// EICAR test string, clean otherwise. Tests can set any verdict for a blob.
/// </summary>
public sealed class FakeMalwareScanResults(IQuarantineStore store) : IMalwareScanResults, IFakeService
{
    /// <summary>The industry-standard harmless test string every scanner flags.</summary>
    public const string Eicar = @"X5O!P%@AP[4\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ScanVerdict> _set = new(StringComparer.Ordinal);

    public void Set(string blobName, ScanVerdict verdict) => _set[blobName] = verdict;

    public async Task<ScanVerdict> GetAsync(string blobName, CancellationToken cancellationToken = default)
    {
        if (_set.TryGetValue(blobName, out var verdict))
        {
            return verdict;
        }

        Stream stream;
        try
        {
            stream = await store.OpenReadAsync(blobName, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return new ScanVerdict(ScanOutcome.Malicious, "the blob is gone from quarantine");
        }

        await using (stream.ConfigureAwait(false))
        {
            var marker = System.Text.Encoding.ASCII.GetBytes(Eicar);
            var buffer = new byte[1024 * 1024 + marker.Length];
            var kept = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(kept, buffer.Length - kept), cancellationToken).ConfigureAwait(false)) > 0)
            {
                var filled = kept + read;
                if (buffer.AsSpan(0, filled).IndexOf(marker) >= 0)
                {
                    return new ScanVerdict(ScanOutcome.Malicious, "EICAR test file", DateTimeOffset.UtcNow);
                }

                // Keep the end, in case the marker spans two reads.
                kept = Math.Min(filled, marker.Length - 1);
                buffer.AsSpan(filled - kept, kept).CopyTo(buffer);
            }
        }

        return new ScanVerdict(ScanOutcome.Clean, "No threats found (fake)", DateTimeOffset.UtcNow);
    }
}
