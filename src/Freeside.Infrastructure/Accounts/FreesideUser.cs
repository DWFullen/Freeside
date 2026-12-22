using Microsoft.AspNetCore.Identity;

namespace Freeside.Infrastructure.Accounts;

/// <summary>
/// An account: an internal ID with one or more authenticators (project.md §3.3). There are no
/// passwords. Email is stored only when the person signs in with it (AGENTS.md §2, invariant 10).
/// </summary>
public sealed class FreesideUser : IdentityUser<Guid>
{
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// When the account holder confirmed they are an adult (D15, #73): self-attestation, no ID
    /// documents. Null until then; mature store pages are gated on it.
    /// </summary>
    public DateTimeOffset? AgeAttestedAt { get; set; }
}
