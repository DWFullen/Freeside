using System.Security.Cryptography;
using System.Text;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;

namespace Freeside.Infrastructure.Receipts;

/// <summary>A P-256 public key as JWK coordinates (base64url), and its RFC 7638 thumbprint.</summary>
public sealed record ReceiptPublicKey(string X, string Y)
{
    /// <summary>RFC 7638: SHA-256 over the required members in lexicographic order, base64url.</summary>
    public string Thumbprint => Base64Url.Encode(SHA256.HashData(Encoding.UTF8.GetBytes($$"""{"crv":"P-256","kty":"EC","x":"{{X}}","y":"{{Y}}"}""")));

    public ECDsa ToECDsa() => ECDsa.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = Base64Url.Decode(X), Y = Base64Url.Decode(Y) },
    });
}

/// <summary>
/// The platform's receipt key (ADR 0015): ECDSA P-256, signing SHA-256 digests (ES256). The
/// private half never reaches the app in production: Key Vault signs.
/// </summary>
public interface IReceiptSigner
{
    Task<ReceiptPublicKey> PublicKeyAsync(CancellationToken cancellationToken = default);

    /// <summary>An ES256 signature, IEEE P1363 (r‖s, 64 bytes), over a SHA-256 digest.</summary>
    Task<byte[]> SignDigestAsync(byte[] digest, CancellationToken cancellationToken = default);
}

/// <summary>Production: an EC-HSM P-256 key in Key Vault, reached with the app's managed identity.</summary>
internal sealed class KeyVaultReceiptSigner : IReceiptSigner
{
    private readonly KeyClient _keys;
    private readonly string _name;
    private readonly string? _version;
    private readonly CryptographyClient _crypto;
    private ReceiptPublicKey? _public;

    public KeyVaultReceiptSigner(ReceiptOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var id = new KeyVaultKeyIdentifier(new Uri(options.KeyVaultKeyId!));
        TokenCredential credential = new ManagedIdentityCredential(string.IsNullOrWhiteSpace(options.ManagedIdentityClientId)
            ? ManagedIdentityId.SystemAssigned
            : ManagedIdentityId.FromUserAssignedClientId(options.ManagedIdentityClientId));
        _keys = new KeyClient(id.VaultUri, credential);
        _name = id.Name;
        _version = id.Version;
        _crypto = new CryptographyClient(id.SourceId, credential);
    }

    public async Task<ReceiptPublicKey> PublicKeyAsync(CancellationToken cancellationToken = default)
    {
        if (_public is null)
        {
            var key = (await _keys.GetKeyAsync(_name, _version, cancellationToken).ConfigureAwait(false)).Value.Key;
            if (key.KeyType != KeyType.Ec && key.KeyType != KeyType.EcHsm || key.CurveName != KeyCurveName.P256)
            {
                throw new InvalidOperationException("Receipts:KeyVaultKeyId must name a P-256 EC key (ADR 0015).");
            }

            _public = new ReceiptPublicKey(Base64Url.Encode(key.X), Base64Url.Encode(key.Y));
        }

        return _public;
    }

    public async Task<byte[]> SignDigestAsync(byte[] digest, CancellationToken cancellationToken = default) =>
        (await _crypto.SignAsync(SignatureAlgorithm.ES256, digest, cancellationToken).ConfigureAwait(false)).Signature;
}

/// <summary>Regtest and tests: a P-256 key made at startup and held in memory.</summary>
public sealed class LocalReceiptSigner : IReceiptSigner, Core.Fakes.IFakeService, IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public Task<ReceiptPublicKey> PublicKeyAsync(CancellationToken cancellationToken = default)
    {
        var parameters = _key.ExportParameters(false);
        return Task.FromResult(new ReceiptPublicKey(Base64Url.Encode(parameters.Q.X!), Base64Url.Encode(parameters.Q.Y!)));
    }

    public Task<byte[]> SignDigestAsync(byte[] digest, CancellationToken cancellationToken = default) =>
        Task.FromResult(_key.SignHash(digest, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    public void Dispose() => _key.Dispose();
}

internal static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);

    public static byte[] Decode(string text) => System.Buffers.Text.Base64Url.DecodeFromChars(text);
}
