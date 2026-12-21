using Freeside.Core.Fakes;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Payouts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Infrastructure.Checkout;

/// <summary>
/// Stands in for signed payout configs (#87) on regtest: the developer's newest watch-only store
/// for on-chain, and the fake Strike rail for Lightning when it's registered. It skips the P4
/// signature and NIP-05 pin checks, so it's a fake: any network but regtest refuses to start with it.
/// </summary>
internal sealed class UnsignedPayoutPlans(IServiceScopeFactory scopes, IEnumerable<IPaymentRail> rails) : IPayoutPlanSource, IFakeService
{
    private readonly bool _strike = rails.Any(r => r.Id == RailId.Strike);

    public async Task<DeveloperRailPlan?> GetAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreesideDbContext>();
        var store = await db.OnchainPayoutStores.AsNoTracking()
            .Where(s => s.DeveloperId == developerId)
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => s.BtcpayStoreId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        // P9: no self-custodial on-chain destination, no sales.
        if (store is null)
        {
            return null;
        }

        var handle = $"fake-{developerId:N}";
        IReadOnlyList<RailChoice> lightning = _strike ? [new RailChoice(RailId.Strike, handle)] : [];
        IReadOnlyList<RailChoice> onChain = [new RailChoice(RailId.BtcpayOnchain, store)];
        return new DeveloperRailPlan(developerId.ToString("D"), onChain, lightning);
    }
}
