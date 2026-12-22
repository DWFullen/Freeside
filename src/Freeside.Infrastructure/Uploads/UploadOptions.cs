using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Uploads;

/// <summary>The <c>Uploads</c> configuration section (#104, #105; project.md §8).</summary>
public sealed class UploadOptions
{
    public const string SectionName = "Uploads";
    public const string AzureAdapter = "Azure";
    public const string FakeAdapter = "Fake";

    /// <summary><c>Azure</c>, <c>Fake</c> (regtest only: blocks on local disk) or unset: uploads are off.</summary>
    public string? Adapter { get; set; }

    /// <summary>How long a write grant lasts. The page asks for a new one as it runs out, so a long upload keeps going.</summary>
    public TimeSpan GrantLifetime { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>The block size the uploader uses. 50,000 blocks of 16 MiB is about 780 GiB.</summary>
    public long BlockSize { get; set; } = 16L * 1024 * 1024;

    /// <summary>The largest file accepted (#105): 50 GB, the most Defender for Storage scans (#106).</summary>
    public long MaxFileBytes { get; set; } = DefenderMaxBytes;

    /// <summary>The most a title version may hold across its OS builds (#105).</summary>
    public long MaxVersionBytes { get; set; } = 3 * DefenderMaxBytes;

    /// <summary>Defender for Storage scans blobs up to 50 GB; larger ones come back "Not scanned".</summary>
    public const long DefenderMaxBytes = 50_000_000_000;

    public const string DefenderScanner = "Defender";

    /// <summary><c>Defender</c> (with <c>Azure</c>) or <c>Fake</c> (regtest only). Required whenever uploads are on: nothing is promoted unscanned.</summary>
    public string? Scanner { get; set; }

    /// <summary>How long after an upload is frozen to wait for a scan result before rejecting it (fail closed).</summary>
    public TimeSpan ScanTimeout { get; set; } = TimeSpan.FromHours(2);

    /// <summary>How long after a clean scan to wait for the developer's signed manifest before rejecting (#107).</summary>
    public TimeSpan ManifestTimeout { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How often the worker moves uploads along.</summary>
    public TimeSpan PipelineEvery { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Rejections in <see cref="ViolationWindow"/> that send a developer's uploads to review (#105).</summary>
    public int ViolationsForReview { get; set; } = 5;

    public TimeSpan ViolationWindow { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Uploads not finished within this are rejected and their blocks deleted.</summary>
    public TimeSpan AbandonAfter { get; set; } = TimeSpan.FromDays(7);

    public AzureSettings Azure { get; set; } = new();

    /// <summary>The origin the uploader sends blocks to when it isn't this site (the blob endpoint), else null.</summary>
    public Uri? QuarantineOrigin =>
        Adapter != AzureAdapter ? null
        : !string.IsNullOrEmpty(Azure.ConnectionString) ? BlobEndpointOf(Azure.ConnectionString)
        : Uri.TryCreate(Azure.ServiceUri, UriKind.Absolute, out var uri) ? uri : null;

    private static Uri? BlobEndpointOf(string connectionString)
    {
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2 && pair[0].Trim().Equals("BlobEndpoint", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(pair[1].Trim(), UriKind.Absolute, out var uri))
            {
                return uri;
            }
        }

        return null;
    }

    /// <summary>The fake store's folder (regtest only).</summary>
    public string? FakeRoot { get; set; }

    public sealed class AzureSettings
    {
        /// <summary>
        /// PLACEHOLDER(quarantine-storage): the quarantine account's blob endpoint,
        /// <c>https://&lt;account&gt;.blob.core.windows.net</c>. Reached with managed identity;
        /// grants are user-delegation SAS, so no account key exists anywhere.
        /// </summary>
        public string? ServiceUri { get; set; }

        public string Container { get; set; } = "quarantine";

        /// <summary>Regtest only: an Azurite connection string (its well-known dev key). Grants are then service SAS.</summary>
        public string? ConnectionString { get; set; }
    }
}

internal sealed class UploadOptionsValidator(IOptions<BitcoinOptions> bitcoin) : IValidateOptions<UploadOptions>
{
    public ValidateOptionsResult Validate(string? name, UploadOptions options)
    {
        var failures = new List<string>();
        if (options.GrantLifetime <= TimeSpan.Zero || options.GrantLifetime > TimeSpan.FromHours(1))
        {
            failures.Add("Uploads:GrantLifetime must be more than 0 and at most 1 hour.");
        }

        if (options.BlockSize is < 1024 * 1024 or > 256L * 1024 * 1024)
        {
            failures.Add("Uploads:BlockSize must be between 1 MiB and 256 MiB.");
        }

        if (options.MaxFileBytes <= 0 || options.MaxFileBytes > options.BlockSize * Core.Uploads.BlockIds.MaxBlocks || options.MaxVersionBytes < options.MaxFileBytes)
        {
            failures.Add("Uploads:MaxFileBytes must fit in 50,000 blocks, and Uploads:MaxVersionBytes must be at least MaxFileBytes.");
        }

        if (options.ViolationsForReview < 1 || options.ViolationWindow <= TimeSpan.Zero || options.AbandonAfter <= TimeSpan.Zero)
        {
            failures.Add("Uploads:ViolationsForReview, ViolationWindow and AbandonAfter must be positive.");
        }

        if (!string.IsNullOrEmpty(options.Adapter))
        {
            switch (options.Scanner)
            {
                case UploadOptions.FakeAdapter:
                    break;
                case UploadOptions.DefenderScanner when options.Adapter == UploadOptions.AzureAdapter:
                    if (options.MaxFileBytes > UploadOptions.DefenderMaxBytes)
                    {
                        failures.Add("Uploads:MaxFileBytes can't exceed 50 GB, the most Defender for Storage scans.");
                    }

                    break;
                default:
                    failures.Add("Uploads:Scanner must be 'Defender' (with the Azure adapter) or 'Fake'. Nothing is promoted unscanned.");
                    break;
            }
        }

        if (options.ScanTimeout <= TimeSpan.Zero || options.PipelineEvery <= TimeSpan.Zero || options.ManifestTimeout <= TimeSpan.Zero)
        {
            failures.Add("Uploads:ScanTimeout, ManifestTimeout and PipelineEvery must be positive.");
        }

        switch (options.Adapter)
        {
            case null or "" or UploadOptions.FakeAdapter:
                break;
            case UploadOptions.AzureAdapter:
                var azure = options.Azure;
                if (!string.IsNullOrEmpty(azure.ConnectionString))
                {
                    if (!IsRegtest())
                    {
                        failures.Add("Uploads:Azure:ConnectionString (an account key) is allowed only on regtest; use ServiceUri with managed identity.");
                    }
                }
                else if (!Uri.TryCreate(azure.ServiceUri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                {
                    failures.Add("Uploads:Azure:ServiceUri must be an https URL.");
                }

                if (string.IsNullOrWhiteSpace(azure.Container))
                {
                    failures.Add("Uploads:Azure:Container is required.");
                }

                break;
            default:
                failures.Add($"Uploads:Adapter must be '{UploadOptions.AzureAdapter}', '{UploadOptions.FakeAdapter}' or unset.");
                break;
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private bool IsRegtest() =>
        BitcoinNetworkParser.TryParse(bitcoin.Value.Network, out var network) && network == BitcoinNetwork.Regtest;
}
