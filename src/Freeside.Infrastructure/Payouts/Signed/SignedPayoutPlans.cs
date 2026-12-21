using Freeside.Core.Payments;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>Checkout's payout plans from verified signed configs (P4, #87). Null refuses the sale, with no failover.</summary>
internal sealed class SignedPayoutPlans(IServiceScopeFactory scopes) : IPayoutPlanSource
{
    public async Task<DeveloperRailPlan?> GetAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        using var scope = scopes.CreateScope();
        var verification = await scope.ServiceProvider.GetRequiredService<PayoutConfigs>().VerifyAsync(developerId, cancellationToken).ConfigureAwait(false);
        return verification.Plan;
    }
}
