using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Orders;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Checkout;

/// <param name="Claimed">False when the holder already had it: claiming is idempotent.</param>
/// <param name="ClaimToken">For a guest: the code that opens their library. Shown once.</param>
public sealed record FreeClaimResult(Guid EntitlementId, bool Claimed, string? ClaimToken);

/// <summary>
/// Claims a free title (#90; project.md §4.3, D10): an entitlement with no order, no payment and
/// no fee, so nothing reaches a rail or the fee account. It's still a ledger row. An account may
/// claim <see cref="PaymentOptions.FreeClaimsPerDay"/> titles a day; guests are held to the web
/// host's per-IP limit and get a claim code, as at checkout.
/// </summary>
public sealed class FreeClaimService(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IOptionsMonitor<PaymentOptions> options,
    TimeProvider time)
{
    public async Task<FreeClaimResult> ClaimAsync(string developerSlug, string titleSlug, Guid? accountId, CancellationToken cancellationToken = default)
    {
        var item = await (
                from developer in db.Developers.AsNoTracking()
                join title in db.Titles.AsNoTracking() on developer.Id equals title.DeveloperId
                where developer.Slug == developerSlug && title.Slug == titleSlug
                select new { Developer = developer, Title = title })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (item is null || !item.Title.IsOnSale || item.Developer.Status != DeveloperStatus.Active || item.Title.Price?.Kind != PriceKind.Free)
        {
            throw new CheckoutRefusedException("This title isn't free to claim right now.");
        }

        string? claimToken = null;
        EntitlementHolder holder;
        var now = time.GetUtcNow();
        if (accountId is { } id)
        {
            holder = EntitlementHolder.ForAccount(id);
            var existing = await FindAsync(holder, item.Title.Id, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return new FreeClaimResult(existing.Value, Claimed: false, null);
            }

            var since = now - TimeSpan.FromDays(1);
            var today = await db.Entitlements.AsNoTracking()
                .CountAsync(e => e.OrderId == null && e.HolderKind == HolderKind.Account && e.HolderId == holder.Id && e.CreatedAt >= since, cancellationToken)
                .ConfigureAwait(false);
            if (today >= options.CurrentValue.FreeClaimsPerDay)
            {
                Observability.RateLimitMetrics.Rejected("free-claims-per-account");
                throw new CheckoutRefusedException("You've claimed a lot of free titles today. Try again tomorrow.");
            }
        }
        else
        {
            claimToken = ClaimTokens.New();
            holder = EntitlementHolder.ForClaimTokenHash(ClaimTokens.Hash(claimToken));
        }

        var entitlement = Entitlement.ClaimFree(item.Title.Id, holder, now);
        try
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    db.Entitlements.Add(entitlement);
                    await ledger.AppendAsync(
                        new LedgerEntry
                        {
                            OccurredAt = now,
                            EntryType = "entitlement.granted",
                            SubjectType = OrderService.EntitlementSubject,
                            SubjectId = entitlement.Id.ToString("D"),
                            NextState = entitlement.Status.ToString(),
                            Source = "free-claim",
                            Actor = OrderService.SystemActor,
                            Reason = $"free title {item.Title.Id:D}",
                            CorrelationId = "claim-" + entitlement.Id.ToString("N"),
                            IdempotencyKey = $"entitlement:free:{entitlement.Id:N}:granted",
                        },
                        ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException) when (accountId is not null)
        {
            // Two claims at once: the unique index kept one.
            db.ChangeTracker.Clear();
            var existing = await FindAsync(holder, item.Title.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The free claim failed and no earlier claim exists.");
            return new FreeClaimResult(existing, Claimed: false, null);
        }

        return new FreeClaimResult(entitlement.Id, Claimed: true, claimToken);
    }

    private async Task<Guid?> FindAsync(EntitlementHolder holder, Guid titleId, CancellationToken cancellationToken) =>
        await db.Entitlements.AsNoTracking()
            .Where(e => e.OrderId == null && e.HolderKind == holder.Kind && e.HolderId == holder.Id && e.TitleId == titleId)
            .Select(e => (Guid?)e.Id)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
}
