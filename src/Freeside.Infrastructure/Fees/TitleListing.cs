using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Catalog;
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

    /// <summary>
    /// Lists the title once its fee is paid, its store page passes curation (#78) and the developer
    /// attests they own it or have the rights to sell it. A name too close to another developer's
    /// title waits for an operator instead.
    /// </summary>
    public async Task<TitleStatus> ListAsync(Guid developerId, Guid titleId, string actor, string correlationId, bool ownershipAttested, CancellationToken cancellationToken = default)
    {
        if (await db.Set<Dmca.DmcaNotice>().AnyAsync(n => n.TitleId == titleId && (n.Status == Dmca.DmcaStatus.Upheld || n.Status == Dmca.DmcaStatus.CounterNoticed || n.Status == Dmca.DmcaStatus.CourtAction), cancellationToken).ConfigureAwait(false))
        {
            throw new ListingRefusedException("A DMCA notice holds this title off sale. See your developer dashboard to send a counter-notice.");
        }

        if (await Operations.Takedowns.HeldAsync(db, titleId, cancellationToken).ConfigureAwait(false))
        {
            throw new ListingRefusedException("Freeside has this title off sale while it reviews a problem, and emailed you about it. It can be listed again once the review ends.");
        }

        if (!await payments.ListingFeePaidAsync(titleId, cancellationToken).ConfigureAwait(false))
        {
            throw new ListingRefusedException("Pay this title's $100 listing fee first. It's credited to your fee account.");
        }

        var draft = await db.Titles.AsNoTracking().SingleOrDefaultAsync(t => t.Id == titleId && t.DeveloperId == developerId, cancellationToken).ConfigureAwait(false)
            ?? throw new ListingRefusedException("That title isn't yours.");
        var curation = await TitleCuration.CheckAsync(db, draft, cancellationToken).ConfigureAwait(false);
        if (!curation.Complete)
        {
            throw new ListingRefusedException("Add " + string.Join(", ", curation.Missing) + " before listing.");
        }

        if (!ownershipAttested)
        {
            throw new ListingRefusedException("Confirm that you own this title or have the rights to sell it.");
        }

        if (curation.CollidesWith is { } other && curation.Review != TitleCuration.Cleared)
        {
            if (curation.Review == TitleCuration.Rejected)
            {
                throw new ListingRefusedException($"Freeside reviewed this name and can't list it as it is: {curation.ReviewReason} Rename the title to try again.");
            }

            if (curation.Review is null)
            {
                await unitOfWork.ExecuteAsync(
                    ct => ledger.AppendAsync(TitleCuration.Entry(draft, TitleCuration.Flagged, TitleCuration.Normalize(draft.Name), "system", $"name close to \"{other}\"", correlationId, time.GetUtcNow()), ct),
                    cancellationToken).ConfigureAwait(false);
            }

            throw new ListingRefusedException($"This title's name is close to \"{other}\" by another developer, so Freeside checks it by hand first, usually within two working days. Try listing again after that.");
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
                await ledger.AppendAsync(TitleCuration.Entry(title, TitleCuration.Attested, Onboarding.DeveloperAgreement.CurrentVersion, actor, "owns the title or has the rights to sell it", correlationId, now), ct).ConfigureAwait(false);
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
