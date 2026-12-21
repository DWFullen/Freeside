using System.Globalization;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>
/// The public commitment to a payout config (payments.md §3.2, ADR 0010): a regular Nostr event
/// of kind <see cref="Kind"/>, signed by the developer, carrying the payload's salted hash and
/// repeating the fields the platform enforces. Never the payload itself.
/// </summary>
public static class PayoutCommitment
{
    /// <summary>
    /// A regular kind (1000–9999) that isn't in the Nostr registry of kinds or a NIP-90 range,
    /// checked 2026-12-21 (ADR 0010). Regular, not addressable, so relays keep every version.
    /// </summary>
    public const int Kind = 8811;

    public const string Alt = "Freeside payout config commitment";

    /// <summary>The tags a commitment to <paramref name="payload"/> carries, in order.</summary>
    public static IReadOnlyList<IReadOnlyList<string>> Tags(PayoutPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var tags = new List<IReadOnlyList<string>>
        {
            new[] { "alt", Alt },
            new[] { "payload", payload.Sha256 },
            new[] { "host", payload.Host },
            new[] { "network", payload.Network },
            new[] { "developer", payload.Developer },
            new[] { "seq", payload.Seq.ToString(CultureInfo.InvariantCulture) },
            new[] { "not_before", payload.NotBefore.ToString(CultureInfo.InvariantCulture) },
            new[] { "nip05", payload.Nip05 },
        };
        if (payload.Prev.Length > 0)
        {
            tags.Add(new[] { "e", payload.Prev });
        }

        return tags;
    }

    /// <summary>
    /// Why <paramref name="commitment"/> isn't a valid, signed commitment to <paramref name="payload"/>,
    /// or null when it is: the event verifies, its key is the payload's, and every repeated tag matches.
    /// </summary>
    public static string? Problem(NostrEvent commitment, PayoutPayload payload)
    {
        ArgumentNullException.ThrowIfNull(commitment);
        ArgumentNullException.ThrowIfNull(payload);
        if (commitment.Kind != Kind || commitment.Content.Length != 0)
        {
            return "wrong-kind";
        }

        if (!commitment.Verify())
        {
            return "bad-signature";
        }

        if (!string.Equals(commitment.PubKey, payload.PubKey, StringComparison.Ordinal))
        {
            return "key-mismatch";
        }

        if (!string.Equals(commitment.Tag("payload"), payload.Sha256, StringComparison.Ordinal))
        {
            return "hash-mismatch";
        }

        var expected = Tags(payload).Where(t => t[0] is not ("alt" or "payload")).ToList();
        foreach (var tag in expected)
        {
            if (commitment.Tags.Count(t => t.Count >= 1 && t[0] == tag[0]) != 1 || !string.Equals(commitment.Tag(tag[0]), tag[1], StringComparison.Ordinal))
            {
                return "tag-mismatch";
            }
        }

        if (payload.Prev.Length == 0 && commitment.Tags.Any(t => t.Count >= 1 && t[0] == "e"))
        {
            return "tag-mismatch";
        }

        return null;
    }
}
