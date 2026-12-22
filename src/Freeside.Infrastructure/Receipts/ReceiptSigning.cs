using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Freeside.Core.Ledger;
using Freeside.Core.Orders;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Receipts;

/// <summary><c>Receipts</c>: how receipts are signed (ADR 0015).</summary>
public sealed class ReceiptOptions
{
    public const string SectionName = "Receipts";
    public const string KeyVaultAdapter = "KeyVault";
    public const string FakeAdapter = "Fake";

    /// <summary><c>KeyVault</c> in deployed environments, <c>Fake</c> on regtest; unset leaves receipts unsigned.</summary>
    public string? Adapter { get; set; }

    /// <summary>The Key Vault EC-HSM P-256 key's URL, with its version. PLACEHOLDER(receipt-signing-key)</summary>
    public string? KeyVaultKeyId { get; set; }

    public string? ManagedIdentityClientId { get; set; }

    /// <summary>How often the worker signs receipts issued since its last pass.</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Every key that has signed a receipt, so receipts stay verifiable after a rotation (§7). Rows are
/// never changed or deleted.
/// </summary>
public sealed class ReceiptKeyRecord
{
    public string KeyId { get; set; } = "";

    public string X { get; set; } = "";

    public string Y { get; set; } = "";

    public DateTimeOffset FirstUsedAt { get; set; }

    public ReceiptPublicKey PublicKey => new(X, Y);
}

internal sealed class ReceiptKeyConfiguration : IEntityTypeConfiguration<ReceiptKeyRecord>
{
    public void Configure(EntityTypeBuilder<ReceiptKeyRecord> entity)
    {
        entity.ToTable("receipt_keys");
        entity.HasKey(k => k.KeyId);
        entity.Property(k => k.KeyId).HasMaxLength(64);
        entity.Property(k => k.X).HasMaxLength(64);
        entity.Property(k => k.Y).HasMaxLength(64);
        entity.Ignore(k => k.PublicKey);
    }
}

/// <summary>
/// Signs receipts (#102; project.md §7; ADR 0015). A receipt's payload is fixed in the payment's
/// transaction; this adds a compact JWS (ES256) over it afterwards. Anyone can check one offline
/// with the key from <c>/.well-known/freeside-receipt-keys.json</c> and any JOSE library.
/// </summary>
public sealed partial class ReceiptSigning(FreesideDbContext db, IUnitOfWork unitOfWork, ILedgerWriter ledger, IReceiptSigner signer, TimeProvider time)
{
    public const string Type = "freeside-receipt+jws";
    public const int Batch = 50;

    /// <summary>Signs up to <see cref="Batch"/> unsigned receipts. Returns how many it signed.</summary>
    public async Task<int> SignPendingAsync(CancellationToken cancellationToken = default)
    {
        var key = await signer.PublicKeyAsync(cancellationToken).ConfigureAwait(false);
        var kid = key.Thumbprint;
        var signed = 0;
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var pending = await db.Receipts
                    .FromSql($"SELECT * FROM receipts WHERE jws IS NULL ORDER BY issued_at LIMIT {Batch} FOR UPDATE SKIP LOCKED")
                    .ToListAsync(ct).ConfigureAwait(false);
                if (pending.Count == 0)
                {
                    return;
                }

                var now = time.GetUtcNow();
                if (!await db.Set<ReceiptKeyRecord>().AnyAsync(k => k.KeyId == kid, ct).ConfigureAwait(false))
                {
                    db.Add(new ReceiptKeyRecord { KeyId = kid, X = key.X, Y = key.Y, FirstUsedAt = now });
                }

                foreach (var receipt in pending)
                {
                    receipt.Sign(await JwsAsync(receipt.Payload, kid, ct).ConfigureAwait(false), kid, now);
                    await ledger.AppendAsync(new LedgerEntry
                    {
                        OccurredAt = now,
                        EntryType = "receipt.signed",
                        SubjectType = "order",
                        SubjectId = receipt.OrderId.ToString("D"),
                        Source = "receipts",
                        Actor = "system",
                        Reason = "key " + kid,
                        CorrelationId = "receipt-" + receipt.Id.ToString("N"),
                        IdempotencyKey = $"receipt:{receipt.Id}:signed",
                    }, ct).ConfigureAwait(false);
                    signed++;
                }
            },
            cancellationToken).ConfigureAwait(false);
        return signed;
    }

    private async Task<string> JwsAsync(string payload, string kid, CancellationToken ct)
    {
        var header = Base64Url.Encode(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["alg"] = "ES256", ["kid"] = kid, ["typ"] = Type }));
        var signingInput = header + "." + Base64Url.Encode(Encoding.UTF8.GetBytes(payload));
        var signature = await signer.SignDigestAsync(SHA256.HashData(Encoding.ASCII.GetBytes(signingInput)), ct).ConfigureAwait(false);
        if (signature.Length != 64)
        {
            throw new CryptographicException("ES256 signatures are 64 bytes (r‖s).");
        }

        return signingInput + "." + Base64Url.Encode(signature);
    }

    /// <summary>
    /// Checks a receipt JWS against a key and returns its payload, or null. What a buyer's own tools
    /// do offline; here for tests and for anyone using this library.
    /// </summary>
    public static string? Verify(string jws, ReceiptPublicKey key)
    {
        ArgumentNullException.ThrowIfNull(jws);
        ArgumentNullException.ThrowIfNull(key);
        var parts = jws.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        try
        {
            using var header = JsonDocument.Parse(Base64Url.Decode(parts[0]));
            if (header.RootElement.GetProperty("alg").GetString() != "ES256" || header.RootElement.GetProperty("kid").GetString() != key.Thumbprint)
            {
                return null;
            }

            using var ecdsa = key.ToECDsa();
            return ecdsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url.Decode(parts[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                ? Encoding.UTF8.GetString(Base64Url.Decode(parts[1]))
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or CryptographicException or InvalidOperationException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Signed {Count} receipts.")]
    internal static partial void LogSigned(ILogger logger, int count);
}

/// <summary>Signs new receipts in the worker every <see cref="ReceiptOptions.SweepInterval"/>.</summary>
internal sealed partial class ReceiptSigningService(IServiceScopeFactory scopes, IOptions<ReceiptOptions> options, TimeProvider time, ILogger<ReceiptSigningService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var signing = scope.ServiceProvider.GetRequiredService<ReceiptSigning>();
                int count;
                do
                {
                    count = await signing.SignPendingAsync(stoppingToken).ConfigureAwait(false);
                    if (count > 0)
                    {
                        ReceiptSigning.LogSigned(logger, count);
                    }
                }
                while (count == ReceiptSigning.Batch);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Receipts wait, unsigned, for the next pass; nothing a buyer owns depends on it.
                LogFailed(logger, ex);
            }

            await Task.Delay(options.Value.SweepInterval, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Signing receipts failed; they stay unsigned until the next pass.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

public static class ReceiptServiceCollectionExtensions
{
    /// <summary>The receipt signer from <c>Receipts:Adapter</c>; with <paramref name="worker"/>, the signing pass.</summary>
    public static IServiceCollection AddFreesideReceipts(this IServiceCollection services, IConfiguration configuration, bool worker = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<ReceiptOptions>().BindConfiguration(ReceiptOptions.SectionName)
            .Validate(
                o => o.Adapter != ReceiptOptions.KeyVaultAdapter || (Uri.TryCreate(o.KeyVaultKeyId, UriKind.Absolute, out var uri) && uri.Scheme == "https"),
                "Receipts:KeyVaultKeyId must be an https Key Vault key URL when Receipts:Adapter is KeyVault.")
            .Validate(o => o.SweepInterval > TimeSpan.Zero, "Receipts:SweepInterval must be positive.")
            .ValidateOnStart();
        switch (configuration[$"{ReceiptOptions.SectionName}:{nameof(ReceiptOptions.Adapter)}"])
        {
            case ReceiptOptions.KeyVaultAdapter:
                services.TryAddSingleton<IReceiptSigner>(provider => new KeyVaultReceiptSigner(provider.GetRequiredService<IOptions<ReceiptOptions>>().Value));
                break;
            case ReceiptOptions.FakeAdapter:
                Core.Fakes.FakeServiceCollectionExtensions.AddFake<IReceiptSigner, LocalReceiptSigner>(services);
                break;
            default:
                return services;
        }

        services.TryAddScoped<ReceiptSigning>();
        if (worker)
        {
            services.AddHostedService<ReceiptSigningService>();
        }

        return services;
    }
}
