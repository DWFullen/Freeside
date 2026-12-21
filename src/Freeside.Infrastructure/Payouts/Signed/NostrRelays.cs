using Freeside.Core.Fakes;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>The relays payout commitments are published to and read from (payments.md §6).</summary>
public interface INostrRelays
{
    /// <summary>Publishes to every relay and returns how many answered <c>OK true</c>.</summary>
    Task<int> PublishAsync(NostrEvent commitment, CancellationToken cancellationToken = default);

    /// <summary>Every event of <paramref name="kind"/> by <paramref name="author"/> any relay returns, deduplicated by ID. Unverified.</summary>
    Task<IReadOnlyList<NostrEvent>> QueryAsync(string author, int kind, CancellationToken cancellationToken = default);
}

/// <summary>Regtest stand-in for PLACEHOLDER(nostr-relays): relays held in memory.</summary>
public sealed class FakeNostrRelays : INostrRelays, IFakeService
{
    private readonly List<NostrEvent> _events = [];

    /// <summary>How many of the fake relays answer OK. Below the minimum, configs are refused.</summary>
    public int Accepting { get; set; } = 3;

    public IReadOnlyList<NostrEvent> Published
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    public Task<int> PublishAsync(NostrEvent commitment, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commitment);
        if (Accepting > 0)
        {
            Add(commitment);
        }

        return Task.FromResult(Accepting);
    }

    /// <summary>An event that reached the relays some other way (for example a stolen key).</summary>
    public void Add(NostrEvent commitment)
    {
        lock (_events)
        {
            if (_events.All(e => e.Id != commitment.Id))
            {
                _events.Add(commitment);
            }
        }
    }

    public Task<IReadOnlyList<NostrEvent>> QueryAsync(string author, int kind, CancellationToken cancellationToken = default)
    {
        lock (_events)
        {
            return Task.FromResult<IReadOnlyList<NostrEvent>>([.. _events.Where(e => e.PubKey == author && e.Kind == kind)]);
        }
    }
}
