using System.Security.Cryptography;
using System.Text;

namespace Freeside.Core.Orders;

public enum HolderKind
{
    /// <summary>A signed-in buyer; <see cref="EntitlementHolder.Id"/> is the account ID.</summary>
    Account = 1,

    /// <summary>
    /// A guest (AGENTS.md §5.1, #98); <see cref="EntitlementHolder.Id"/> is the SHA-256 of the claim
    /// token, never the token itself.
    /// </summary>
    ClaimToken = 2,
}

/// <summary>Who holds an entitlement. Holds no PII (AGENTS.md §2, invariant 10).</summary>
public sealed record EntitlementHolder
{
    private EntitlementHolder(HolderKind kind, string id)
    {
        Kind = kind;
        Id = id;
    }

    public HolderKind Kind { get; }

    public string Id { get; }

    public static EntitlementHolder ForAccount(Guid accountId) =>
        accountId == Guid.Empty
            ? throw new ArgumentException("An account holder needs an account ID.", nameof(accountId))
            : new(HolderKind.Account, accountId.ToString("D"));

    /// <summary>A guest holder from the claim token's hash: 64 lowercase hex characters.</summary>
    public static EntitlementHolder ForClaimTokenHash(string tokenSha256) =>
        tokenSha256 is { Length: 64 } && tokenSha256.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
            ? new(HolderKind.ClaimToken, tokenSha256)
            : throw new ArgumentException("A claim-token holder is the token's SHA-256, in lowercase hex.", nameof(tokenSha256));

    public static EntitlementHolder From(HolderKind kind, string id) => kind switch
    {
        HolderKind.Account when Guid.TryParseExact(id, "D", out var account) => ForAccount(account),
        HolderKind.ClaimToken => ForClaimTokenHash(id),
        _ => throw new ArgumentException($"Not a valid {kind} holder."),
    };

    /// <summary>The "buyer identifier hash" on a receipt (project.md §7): never the raw ID or token hash.</summary>
    public string ReceiptHash() =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"freeside-receipt-holder:{Kind}:{Id}")));

    public override string ToString() => $"{Kind}:{Id}";
}
