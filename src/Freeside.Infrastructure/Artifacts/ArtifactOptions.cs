using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Artifacts;

/// <summary>The <c>Artifacts</c> configuration section (#101, ADR 0004).</summary>
public sealed class ArtifactOptions
{
    public const string SectionName = "Artifacts";
    public const string FakeAdapter = "Fake";
    public const string R2Adapter = "R2";

    /// <summary><c>R2</c>, <c>Fake</c> (regtest only: files on local disk), or unset: downloads are off.</summary>
    public string? Adapter { get; set; }

    /// <summary>How long a download URL works. Minutes, not hours (AGENTS.md §5.2).</summary>
    public TimeSpan UrlLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Download URLs one entitlement may get per hour, a ceiling against a leaked claim code or account being used as a mirror.</summary>
    public int DownloadsPerHour { get; set; } = 30;

    public R2Settings R2 { get; set; } = new();

    /// <summary>The origin download URLs point at when it isn't this site (R2's endpoint), else null.</summary>
    public Uri? DownloadOrigin =>
        Adapter == R2Adapter && Uri.TryCreate(R2.Endpoint, UriKind.Absolute, out var endpoint) ? endpoint : null;

    /// <summary>The fake store's folder (regtest only).</summary>
    public string? FakeRoot { get; set; }

    public sealed class R2Settings
    {
        /// <summary>The account's S3 endpoint, <c>https://&lt;account-id&gt;.r2.cloudflarestorage.com</c>.</summary>
        public string? Endpoint { get; set; }

        public string? Bucket { get; set; }

        /// <summary>PLACEHOLDER(r2-s3-credentials): Key Vault <c>r2-access-key-id</c>.</summary>
        public string? AccessKeyId { get; set; }

        /// <summary>Key Vault <c>r2-secret-access-key</c>. A read-only token is enough: the app only presigns GETs.</summary>
        public string? SecretAccessKey { get; set; }

        /// <summary>
        /// PLACEHOLDER(r2-s3-write-credentials): Key Vault <c>r2-write-access-key-id</c>. The worker's
        /// token, scoped to object read and write on this bucket, for promotion (#108). The web
        /// tier never gets it. Unset: the worker promotes nothing.
        /// </summary>
        public string? WriteAccessKeyId { get; set; }

        /// <summary>Key Vault <c>r2-write-secret-access-key</c>.</summary>
        public string? WriteSecretAccessKey { get; set; }

        /// <summary>Regtest only: allow an http endpoint, for MinIO in tests.</summary>
        public bool AllowHttp { get; set; }
    }
}

internal sealed class ArtifactOptionsValidator(IOptions<BitcoinOptions> bitcoin) : IValidateOptions<ArtifactOptions>
{
    public ValidateOptionsResult Validate(string? name, ArtifactOptions options)
    {
        var failures = new List<string>();
        if (options.UrlLifetime <= TimeSpan.Zero || options.UrlLifetime > TimeSpan.FromMinutes(15))
        {
            failures.Add("Artifacts:UrlLifetime must be more than 0 and at most 15 minutes.");
        }

        if (options.DownloadsPerHour is < 1 or > 1_000)
        {
            failures.Add("Artifacts:DownloadsPerHour must be between 1 and 1,000.");
        }

        switch (options.Adapter)
        {
            case null or "":
            case ArtifactOptions.FakeAdapter:
                break;
            case ArtifactOptions.R2Adapter:
                var r2 = options.R2;
                if (!Uri.TryCreate(r2.Endpoint, UriKind.Absolute, out var endpoint)
                    || !(endpoint.Scheme == Uri.UriSchemeHttps || (r2.AllowHttp && endpoint.Scheme == Uri.UriSchemeHttp)))
                {
                    failures.Add("Artifacts:R2:Endpoint must be an https URL.");
                }

                if (string.IsNullOrWhiteSpace(r2.Bucket) || string.IsNullOrWhiteSpace(r2.AccessKeyId) || string.IsNullOrWhiteSpace(r2.SecretAccessKey))
                {
                    failures.Add("Artifacts:R2:Bucket, AccessKeyId and SecretAccessKey are required.");
                }

                if (string.IsNullOrWhiteSpace(r2.WriteAccessKeyId) != string.IsNullOrWhiteSpace(r2.WriteSecretAccessKey))
                {
                    failures.Add("Artifacts:R2:WriteAccessKeyId and WriteSecretAccessKey go together.");
                }

                if (r2.AllowHttp && !IsRegtest())
                {
                    failures.Add("Artifacts:R2:AllowHttp is allowed only on regtest.");
                }

                break;
            default:
                failures.Add($"Artifacts:Adapter must be '{ArtifactOptions.R2Adapter}', '{ArtifactOptions.FakeAdapter}' or unset.");
                break;
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private bool IsRegtest() =>
        BitcoinNetworkParser.TryParse(bitcoin.Value.Network, out var network) && network == BitcoinNetwork.Regtest;
}
