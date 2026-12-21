using Azure.Core;
using Azure.Identity;
using Freeside.Core.Bitcoin;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Security;

/// <summary>The <c>DataProtection</c> section.</summary>
public sealed class FreesideDataProtectionOptions
{
    public const string SectionName = "DataProtection";

    /// <summary>
    /// The Key Vault key that wraps the key ring, such as <c>https://&lt;vault&gt;.vault.azure.net/keys/data-protection</c>.
    /// Required on every network but regtest (PR 8b creates it).
    /// </summary>
    public string? KeyVaultKeyId { get; set; }

    /// <summary>A user-assigned managed identity's client ID; system-assigned when unset.</summary>
    public string? ManagedIdentityClientId { get; set; }
}

public static class DataProtectionServiceCollectionExtensions
{
    /// <summary>The application name both hosts share, so the worker can read what the web host protects.</summary>
    public const string ApplicationName = "Freeside";

    /// <summary>
    /// Data Protection with its keys in Postgres (<c>data_protection_keys</c>), wrapped with a Key
    /// Vault key when <c>DataProtection:KeyVaultKeyId</c> is set. The host refuses to start without
    /// one on any network but regtest (AGENTS.md §2, invariant 8). Requires <c>AddFreesideDatabase</c>.
    /// </summary>
    public static IServiceCollection AddFreesideDataProtection(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<FreesideDataProtectionOptions>()
            .BindConfiguration(FreesideDataProtectionOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FreesideDataProtectionOptions>, FreesideDataProtectionOptionsValidator>());

        var builder = services.AddDataProtection()
            .SetApplicationName(ApplicationName)
            .PersistKeysToDbContext<FreesideDbContext>();

        var section = configuration.GetSection(FreesideDataProtectionOptions.SectionName);
        if (Uri.TryCreate(section[nameof(FreesideDataProtectionOptions.KeyVaultKeyId)], UriKind.Absolute, out var keyId))
        {
            // ManagedIdentityCredential, not DefaultAzureCredential: no fallback to developer sign-ins.
            var clientId = section[nameof(FreesideDataProtectionOptions.ManagedIdentityClientId)];
            TokenCredential credential = new ManagedIdentityCredential(string.IsNullOrWhiteSpace(clientId)
                ? ManagedIdentityId.SystemAssigned
                : ManagedIdentityId.FromUserAssignedClientId(clientId));
            builder.ProtectKeysWithAzureKeyVault(keyId, credential);
        }

        return services;
    }
}

internal sealed class FreesideDataProtectionOptionsValidator(IOptions<BitcoinOptions> bitcoin) : IValidateOptions<FreesideDataProtectionOptions>
{
    public ValidateOptionsResult Validate(string? name, FreesideDataProtectionOptions options)
    {
        var hasKey = !string.IsNullOrWhiteSpace(options.KeyVaultKeyId);
        if (hasKey && (!Uri.TryCreate(options.KeyVaultKeyId, UriKind.Absolute, out var keyId) || keyId.Scheme != "https"))
        {
            return ValidateOptionsResult.Fail("DataProtection:KeyVaultKeyId must be an https Key Vault key URL.");
        }

        return !hasKey && NetworkGuard.IsNotRegtest(bitcoin)
            ? ValidateOptionsResult.Fail("DataProtection:KeyVaultKeyId is required on every network but regtest: the key ring in Postgres must be wrapped by a Key Vault key.")
            : ValidateOptionsResult.Success;
    }
}
