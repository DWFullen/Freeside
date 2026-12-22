using System.Security.Cryptography;
using BTCPayServer.Lightning;
using Freeside.Core.Bitcoin;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Freeside.Core.Orders;
using Freeside.Core.Persistence;
using Freeside.Core.Refunds;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Payments.Btcpay;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NBitcoin;

namespace Freeside.Infrastructure.Refunds;

/// <summary>
/// Carrying out a refund (#118; project.md §4.7, AGENTS.md §4.8). The developer sends it from their
/// own wallet and records the proof; Freeside checks the proof pays the buyer's destination and
/// never moves money itself (P1, P2). The entitlement is frozen when the developer approves and
/// revoked before the case closes; the platform fee is credited back then. Every step is a ledger row.
/// </summary>
public sealed partial class RefundExecution(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    FeeAccounts fees,
    IOptions<BitcoinOptions> bitcoin,
    TimeProvider time,
    ILogger<RefundExecution> logger)
{
    public Task ApproveAsync(Guid accountId, Guid requestId, CancellationToken cancellationToken = default) =>
        AsDeveloperAsync(accountId, requestId, async (request, actor, now, ct) =>
        {
            request.Approve(now);
            var entitlement = await db.Entitlements.SingleAsync(e => e.Id == request.EntitlementId, ct).ConfigureAwait(false);
            var before = entitlement.Status;
            await AppendAsync(Entry(request, "refund.approved", RefundStatus.Requested, actor, null, now), ct).ConfigureAwait(false);
            if (entitlement.Freeze(now))
            {
                await AppendAsync(EntitlementEntry(request, entitlement, "entitlement.frozen", before, actor, "refund approved", now), ct).ConfigureAwait(false);
            }
        }, cancellationToken);

    public Task DeclineAsync(Guid accountId, Guid requestId, string? reason, CancellationToken cancellationToken = default) =>
        AsDeveloperAsync(accountId, requestId, async (request, actor, now, ct) =>
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                throw new RefundRefusedException("Give the buyer a reason.");
            }

            request.Decline(reason, now);
            await AppendAsync(Entry(request, "refund.declined", RefundStatus.Requested, actor, reason, now), ct).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Records the refund payment. On-chain: the signed transaction in hex, which must pay the buyer's
    /// address at least the refund. Lightning invoice: the preimage, which must match the buyer's
    /// invoice; that settles it at once. Lightning Address: the invoice paid and its preimage.
    /// </summary>
    public Task RecordSentAsync(Guid accountId, Guid requestId, string? proof, string? paidInvoice, CancellationToken cancellationToken = default) =>
        AsDeveloperAsync(accountId, requestId, async (request, actor, now, ct) =>
        {
            var (kind, value, invoice, settled) = Verify(request, proof?.Trim() ?? "", paidInvoice?.Trim(), now);
            if (await db.RefundRequests.AnyAsync(r => r.Id != request.Id && r.Proof == value, ct).ConfigureAwait(false))
            {
                throw new RefundRefusedException("That payment is already recorded for another refund.");
            }

            request.RecordSent(kind, value, invoice, settled, now);
            await AppendAsync(Entry(request, "refund.sent", RefundStatus.Approved, actor, $"{kind} {value}", now), ct).ConfigureAwait(false);
            if (settled)
            {
                await CompleteAsync(request, actor, "the preimage proves the buyer's invoice was paid", now, ct).ConfigureAwait(false);
            }
        }, cancellationToken);

    /// <summary>The buyer says the refund arrived.</summary>
    public Task ConfirmReceivedAsync(IReadOnlyCollection<EntitlementHolder> holders, Guid requestId, CancellationToken cancellationToken = default) =>
        AsBuyerAsync(holders, requestId, (request, now, ct) => CompleteAsync(request, "buyer", "the buyer confirmed it arrived", now, ct), cancellationToken);

    /// <summary>The buyer says a sent refund hasn't arrived. Automatic confirmation stops; an operator reviews it.</summary>
    public Task DisputeAsync(IReadOnlyCollection<EntitlementHolder> holders, Guid requestId, CancellationToken cancellationToken = default) =>
        AsBuyerAsync(holders, requestId, async (request, now, ct) =>
        {
            request.Dispute(now);
            await AppendAsync(Entry(request, "refund.disputed", RefundStatus.Sent, "buyer", "the buyer says it hasn't arrived", now), ct).ConfigureAwait(false);
            LogDisputed(request.Id);
        }, cancellationToken);

    /// <summary>Completes sent refunds the buyer hasn't disputed within <see cref="RefundRequest.ConfirmationWindow"/>.</summary>
    /// <returns>How many were completed.</returns>
    public async Task<int> ConfirmDueAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var due = await db.RefundRequests.AsNoTracking()
            .Where(r => r.Status == RefundStatus.Sent && !r.Disputed && r.ConfirmBy != null && r.ConfirmBy <= now)
            .OrderBy(r => r.ConfirmBy).Select(r => r.Id).Take(100)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var completed = 0;
        foreach (var id in due)
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    var request = await db.RefundRequests.SingleAsync(r => r.Id == id, ct).ConfigureAwait(false);
                    if (request.Status == RefundStatus.Sent && !request.Disputed)
                    {
                        await CompleteAsync(request, "system", "no dispute within the confirmation window", time.GetUtcNow(), ct).ConfigureAwait(false);
                        completed++;
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }

        return completed;
    }

    // Revoke, then credit the fee, then close: the order §4.7 and the issue require.
    private async Task CompleteAsync(RefundRequest request, string actor, string reason, DateTimeOffset now, CancellationToken ct)
    {
        var entitlement = await db.Entitlements.SingleAsync(e => e.Id == request.EntitlementId, ct).ConfigureAwait(false);
        var before = entitlement.Status;
        if (entitlement.Revoke(now))
        {
            await AppendAsync(EntitlementEntry(request, entitlement, "entitlement.revoked", before, actor, "refunded", now), ct).ConfigureAwait(false);
        }

        if (request.FeeMinor > 0)
        {
            await fees.CreditBackAsync(request.DeveloperId, request.OrderId, new Core.Monetary.Money(request.FeeMinor, Currency.Usd), actor, $"refund {request.Id:D}", request.Id.ToString("N"), ct).ConfigureAwait(false);
        }

        request.Complete(now);
        await AppendAsync(Entry(request, "refund.completed", RefundStatus.Sent, actor, reason, now), ct).ConfigureAwait(false);
    }

    private (RefundProofKind Kind, string Proof, string? Invoice, bool Settled) Verify(RefundRequest request, string proof, string? paidInvoice, DateTimeOffset now)
    {
        var network = bitcoin.Value.GetNetwork();
        switch (request.DestinationKind)
        {
            case RefundDestinationKind.OnchainAddress:
                return (RefundProofKind.OnchainTransaction, OnchainTxid(request, proof, network), null, false);
            case RefundDestinationKind.LightningInvoice:
                RequirePreimage(Invoice(request.Destination, network), proof);
                return (RefundProofKind.LightningPreimage, proof.ToLowerInvariant(), null, true);
            default:
                var text = paidInvoice?.StartsWith("lightning:", StringComparison.OrdinalIgnoreCase) == true ? paidInvoice["lightning:".Length..] : paidInvoice;
                if (string.IsNullOrEmpty(text))
                {
                    throw new RefundRefusedException("Paste the Lightning invoice your wallet paid, with its preimage.");
                }

                var invoice = Invoice(text, network);
                if (invoice.MinimumAmount is not { } amount || amount.MilliSatoshi < request.AmountMsat)
                {
                    throw new RefundRefusedException("That invoice is for less than the refund.");
                }

                RequirePreimage(invoice, proof);
                return (RefundProofKind.LightningPreimage, proof.ToLowerInvariant(), text.ToLowerInvariant(), false);
        }
    }

    private static string OnchainTxid(RefundRequest request, string hex, BitcoinNetwork network)
    {
        var nbitcoin = BtcpayNetworks.ToNBitcoin(network);
        Transaction tx;
        try
        {
            tx = Transaction.Parse(hex, nbitcoin);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or EndOfStreamException)
        {
            throw new RefundRefusedException("Paste the signed transaction in hex (your wallet can export it), not just the txid.");
        }

        var script = BitcoinAddress.Create(request.Destination, nbitcoin).ScriptPubKey;
        var sats = request.AmountMsat / MilliSats.PerSat;
        return tx.Outputs.Any(o => o.ScriptPubKey == script && o.Value.Satoshi >= sats)
            ? tx.GetHash().ToString()
            : throw new RefundRefusedException($"That transaction doesn't pay at least {sats} sats to the buyer's address.");
    }

    private static BOLT11PaymentRequest Invoice(string text, BitcoinNetwork network)
    {
        try
        {
            var invoice = BOLT11PaymentRequest.Parse(text, BtcpayNetworks.ToNBitcoin(network));
            return invoice.VerifySignature() && invoice.PaymentHash is not null
                ? invoice
                : throw new RefundRefusedException("That Lightning invoice's signature doesn't check out.");
        }
        catch (FormatException)
        {
            throw new RefundRefusedException($"That isn't a Lightning invoice for {network}.");
        }
    }

    private static void RequirePreimage(BOLT11PaymentRequest invoice, string preimageHex)
    {
        byte[] preimage;
        try
        {
            preimage = Convert.FromHexString(preimageHex);
        }
        catch (FormatException)
        {
            throw new RefundRefusedException("The preimage is 64 hex characters; your wallet shows it for the payment.");
        }

        var expected = invoice.PaymentHash!.ToBytes(false);
        if (preimage.Length != 32 || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(preimage), expected))
        {
            throw new RefundRefusedException("That preimage doesn't match the invoice, so it doesn't prove the refund was paid.");
        }
    }

    private Task AsDeveloperAsync(Guid accountId, Guid requestId, Func<RefundRequest, string, DateTimeOffset, CancellationToken, Task> work, CancellationToken cancellationToken) =>
        RunAsync(
            db.RefundRequests.Where(r => r.Id == requestId && db.Developers.Any(d => d.Id == r.DeveloperId && d.AccountId == accountId)),
            (request, now, ct) => work(request, $"account:{accountId:D}", now, ct),
            cancellationToken);

    private Task AsBuyerAsync(IReadOnlyCollection<EntitlementHolder> holders, Guid requestId, Func<RefundRequest, DateTimeOffset, CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holders);
        var accounts = holders.Where(h => h.Kind == HolderKind.Account).Select(h => h.Id).ToList();
        var tokens = holders.Where(h => h.Kind == HolderKind.ClaimToken).Select(h => h.Id).ToList();
        return RunAsync(
            db.RefundRequests.Where(r => r.Id == requestId
                && ((r.HolderKind == HolderKind.Account && accounts.Contains(r.HolderId)) || (r.HolderKind == HolderKind.ClaimToken && tokens.Contains(r.HolderId)))),
            work,
            cancellationToken);
    }

    private Task RunAsync(IQueryable<RefundRequest> query, Func<RefundRequest, DateTimeOffset, CancellationToken, Task> work, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(
            async ct =>
            {
                var request = await query.SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? throw new RefundNotFoundException();
                try
                {
                    await work(request, time.GetUtcNow(), ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    throw new RefundRefusedException(ex.Message, ex);
                }
            },
            cancellationToken);

    private Task<LedgerEntry> AppendAsync(LedgerEntry entry, CancellationToken ct) => ledger.AppendAsync(entry, ct);

    private static LedgerEntry Entry(RefundRequest request, string type, RefundStatus previous, string actor, string? reason, DateTimeOffset now) => new()
    {
        OccurredAt = now,
        EntryType = type,
        SubjectType = "refund",
        SubjectId = request.Id.ToString("D"),
        PreviousState = previous.ToString(),
        NextState = request.Status.ToString(),
        Amount = new MilliSats(request.AmountMsat),
        Source = actor == "buyer" ? "buyer" : actor == "system" ? "system" : "developer",
        Actor = actor,
        Reason = reason is { Length: > LedgerEntry.MaxReasonLength } ? reason[..LedgerEntry.MaxReasonLength] : reason,
        IdempotencyKey = $"refund:{request.Id:N}:{type}",
        CorrelationId = request.Id.ToString("N"),
    };

    private static LedgerEntry EntitlementEntry(RefundRequest request, Entitlement entitlement, string type, EntitlementStatus previous, string actor, string reason, DateTimeOffset now) => new()
    {
        OccurredAt = now,
        EntryType = type,
        SubjectType = "entitlement",
        SubjectId = entitlement.Id.ToString("D"),
        PreviousState = previous.ToString(),
        NextState = entitlement.Status.ToString(),
        Source = "refund",
        Actor = actor,
        Reason = $"{reason} (refund {request.Id:D})",
        CorrelationId = request.Id.ToString("N"),
    };

    [LoggerMessage(Level = LogLevel.Error, Message = "Refund {RefundId}: the buyer says the refund hasn't arrived. Needs an operator.")]
    private partial void LogDisputed(Guid refundId);
}

/// <summary>No such refund for this developer or buyer.</summary>
public sealed class RefundNotFoundException : Exception
{
    public RefundNotFoundException()
        : base("No such refund.")
    {
    }

    public RefundNotFoundException(string message)
        : base(message)
    {
    }

    public RefundNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
