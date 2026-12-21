using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments.Btcpay;

/// <summary>
/// The <c>Btcpay</c> configuration section (ADR 0013), validated when the host starts. Without a
/// <see cref="BaseUrl"/> the BTCPay rail is off and the host still starts (project.md P8).
/// </summary>
public sealed class BtcpayOptions
{
    public const string SectionName = "Btcpay";

    /// <summary>
    /// PLACEHOLDER(btcpay-base-url): BTCPay's address. Outside regtest, https, or http to a
    /// <c>.onion</c> host reached through <see cref="SocksProxy"/>. Treated as a secret: kept in Key
    /// Vault and never logged, because the onion address alone reaches BTCPay's login page.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// PLACEHOLDER(btcpay-api-key): a Greenfield API key with only the permissions the rail uses:
    /// create and view invoices, manage invoice status (BTCPay 2.4.5+, for cancel) and view store
    /// settings (AGENTS.md §4.6). Not modify invoices or modify store settings.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// PLACEHOLDER(btcpay-provisioning-key): a second Greenfield key, of the same BTCPay user, with
    /// only <c>btcpay.store.canmodifystoresettings</c>, used to create developers' watch-only stores
    /// (#83). It can change any store's xpub, so only the worker holds it: the web host refuses to
    /// start with it set (project.md P4).
    /// </summary>
    public string? ProvisioningApiKey { get; set; }

    /// <summary>The Tor client sidecar's SOCKS5 endpoint, for example <c>socks5://127.0.0.1:9050</c>.</summary>
    public string? SocksProxy { get; set; }

    /// <summary>The stores this deployment receives webhooks for and checks at startup.</summary>
    public List<BtcpayStoreOptions> Stores { get; set; } = [];

    /// <summary>Per request. Generous, because every request crosses Tor.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long startup waits for the network check before starting with the rail held off.</summary>
    public TimeSpan StartupCheckTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the network check runs again after startup.</summary>
    public TimeSpan ProbeInterval { get; set; } = TimeSpan.FromMinutes(1);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl);
}

public sealed class BtcpayStoreOptions
{
    public string? StoreId { get; set; }

    /// <summary>
    /// PLACEHOLDER(btcpay-webhook-secret): the secret of this store's webhook, from Key Vault. A
    /// webhook for a store without one is rejected.
    /// </summary>
    public string? WebhookSecret { get; set; }
}

/// <summary>
/// Checks the settings without ever putting <see cref="BtcpayOptions.BaseUrl"/> or a secret in a
/// message.
/// </summary>
internal sealed class BtcpayOptionsValidator(IOptions<BitcoinOptions> bitcoin) : IValidateOptions<BtcpayOptions>
{
    /// <summary>Webhook secrets BTCPay generates are longer; anything shorter is a mistake.</summary>
    public const int MinimumSecretLength = 16;

    public ValidateOptionsResult Validate(string? name, BtcpayOptions options)
    {
        var failures = new List<string>();
        if (!options.IsConfigured)
        {
            if (options.Stores.Count > 0)
            {
                failures.Add("Btcpay:Stores needs Btcpay:BaseUrl.");
            }

            if (!string.IsNullOrEmpty(options.ProvisioningApiKey))
            {
                failures.Add("Btcpay:ProvisioningApiKey needs Btcpay:BaseUrl.");
            }

            return Result(failures);
        }

        var regtest = NetworkOrNull() is null or BitcoinNetwork.Regtest;
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUrl)
            || baseUrl.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(baseUrl.UserInfo))
        {
            failures.Add("Btcpay:BaseUrl must be an absolute http or https URL without credentials.");
        }
        else
        {
            var onion = BtcpayNetworks.IsOnion(baseUrl);
            if (!regtest && baseUrl.Scheme == "http" && !onion)
            {
                failures.Add("Outside regtest, Btcpay:BaseUrl must use https, or http to a .onion host (ADR 0013).");
            }

            if (onion && string.IsNullOrWhiteSpace(options.SocksProxy))
            {
                failures.Add("An onion Btcpay:BaseUrl needs Btcpay:SocksProxy (the Tor client sidecar).");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.SocksProxy)
            && (!Uri.TryCreate(options.SocksProxy, UriKind.Absolute, out var proxy) || proxy.Scheme != "socks5" || proxy.IsDefaultPort))
        {
            failures.Add("Btcpay:SocksProxy must be socks5://host:port.");
        }

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Btcpay:ApiKey is required when Btcpay:BaseUrl is set.");
        }

        for (var i = 0; i < options.Stores.Count; i++)
        {
            var store = options.Stores[i];
            if (string.IsNullOrWhiteSpace(store.StoreId))
            {
                failures.Add($"Btcpay:Stores:{i}:StoreId is required.");
            }

            if (store.WebhookSecret is null || store.WebhookSecret.Length < MinimumSecretLength)
            {
                failures.Add($"Btcpay:Stores:{i}:WebhookSecret must be at least {MinimumSecretLength} characters.");
            }
        }

        if (options.Stores.Where(s => s.StoreId is not null).GroupBy(s => s.StoreId, StringComparer.Ordinal).Any(g => g.Count() > 1))
        {
            failures.Add("Btcpay:Stores lists a store more than once.");
        }

        if (options.RequestTimeout <= TimeSpan.Zero || options.StartupCheckTimeout <= TimeSpan.Zero || options.ProbeInterval <= TimeSpan.Zero)
        {
            failures.Add("Btcpay:RequestTimeout, StartupCheckTimeout and ProbeInterval must be more than 0.");
        }

        return Result(failures);
    }

    private static ValidateOptionsResult Result(List<string> failures) =>
        failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);

    // A missing or invalid network is reported by the Bitcoin options validator.
    private BitcoinNetwork? NetworkOrNull()
    {
        try
        {
            return BitcoinNetworkParser.TryParse(bitcoin.Value.Network, out var network) ? network : null;
        }
        catch (OptionsValidationException)
        {
            return null;
        }
    }
}
