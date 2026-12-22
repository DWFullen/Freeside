using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Fees;

/// <summary>A title that can't be listed yet. The message is safe to show the developer.</summary>
public sealed class ListingRefusedException : Exception
{
    public ListingRefusedException()
    {
    }

    public ListingRefusedException(string message)
        : base(message)
    {
    }

    public ListingRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Submitting a title for sale (#110; project.md §4.4): only once its $100 listing fee is paid.
/// An adult title goes to the holding queue instead of on sale until adult titles open
/// (D5, ADR 0009); a later change makes that a setting.
/// </summary>
public sealed class TitleListing(FreesideDbContext db, IUnitOfWork unitOfWork, ILedgerWriter ledger, PlatformPayments payments, TimeProvider time)
{
    /// <summary>D5: no adult titles at launch. Opening them is its own decision (§0.4).</summary>
    public const bool AdultTitlesOpen = false;

    public async Task<TitleStatus> ListAsync(Guid developerId, Guid titleId, string actor, string correlationId, CancellationToken cancellationToken = default)
    {
        if (!await payments.ListingFeePaidAsync(titleId, cancellationToken).ConfigureAwait(false))
        {
            throw new ListingRefusedException("Pay this title's $100 listing fee first. It's credited to your fee account.");
        }

        TitleStatus status = default;
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var title = await db.Titles.SingleOrDefaultAsync(t => t.Id == titleId && t.DeveloperId == developerId, ct).ConfigureAwait(false)
                    ?? throw new ListingRefusedException("That title isn't yours.");
                if (title.Price is null)
                {
                    throw new ListingRefusedException("Set a price before listing.");
                }

                var before = title.Status;
                var now = time.GetUtcNow();
                title.List(AdultTitlesOpen, now);
                status = title.Status;
                if (status != before)
                {
                    await ledger.AppendAsync(new LedgerEntry
                    {
                        OccurredAt = now,
                        EntryType = "title.status",
                        SubjectType = "title",
                        SubjectId = title.Id.ToString("D"),
                        PreviousState = before.ToString(),
                        NextState = status.ToString(),
                        Source = "developer",
                        Actor = actor,
                        CorrelationId = correlationId,
                    }, ct).ConfigureAwait(false);
                }
            },
            cancellationToken).ConfigureAwait(false);
        return status;
    }
}
