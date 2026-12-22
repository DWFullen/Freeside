using System.Security.Cryptography;
using Freeside.Core.Bitcoin;
using Freeside.Core.Fees;
using Freeside.Core.Orders;
using Freeside.Core.Refunds;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Refunds;
using Freeside.Infrastructure.Tests.Payments.Lnurl;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NBitcoin;

namespace Freeside.Infrastructure.Tests.Refunds;

/// <summary>Refund execution (#118): approve and freeze, verify the developer's proof, revoke, credit the fee back.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class RefundExecutionTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset _start = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task On_chain_freeze_on_approval_then_revoke_and_credit_back_once_nobody_disputes()
    {
        var clock = new TestClock(_start);
        var buyerKey = new Key();
        var address = buyerKey.PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.RegTest).ToString();
        var (purchase, request) = await RequestAsync(clock, address);

        await Run(clock, e => e.ApproveAsync(purchase.DeveloperAccountId, request.Id, Ct));
        Assert.Equal(EntitlementStatus.Frozen, await EntitlementStatusAsync(purchase.EntitlementId));

        var wrong = await Assert.ThrowsAsync<RefundRefusedException>(() => Run(clock, e => e.RecordSentAsync(purchase.DeveloperAccountId, request.Id, PayTo(new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.RegTest), 5_000), null, Ct)));
        Assert.Contains("doesn't pay", wrong.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<RefundRefusedException>(() => Run(clock, e => e.RecordSentAsync(purchase.DeveloperAccountId, request.Id, PayTo(BitcoinAddress.Create(address, Network.RegTest), 4_999), null, Ct)));

        var tx = PayTo(BitcoinAddress.Create(address, Network.RegTest), 5_000);
        await Run(clock, e => e.RecordSentAsync(purchase.DeveloperAccountId, request.Id, tx, null, Ct));
        var sent = await RowAsync(request.Id);
        Assert.Equal((RefundStatus.Sent, RefundProofKind.OnchainTransaction, Transaction.Parse(tx, Network.RegTest).GetHash().ToString()), (sent.Status, sent.ProofKind, sent.Proof));
        Assert.Equal(EntitlementStatus.Frozen, await EntitlementStatusAsync(purchase.EntitlementId));

        clock.Advance(RefundRequest.ConfirmationWindow - TimeSpan.FromMinutes(1));
        await Run(clock, e => e.ConfirmDueAsync(Ct));
        Assert.Equal(RefundStatus.Sent, (await RowAsync(request.Id)).Status);
        clock.Advance(TimeSpan.FromMinutes(2));

        // Other tests share the database, so count this refund among whatever else is due.
        Assert.True(await Run(clock, e => e.ConfirmDueAsync(Ct)) >= 1);

        Assert.Equal(RefundStatus.Completed, (await RowAsync(request.Id)).Status);
        Assert.Equal(EntitlementStatus.Revoked, await EntitlementStatusAsync(purchase.EntitlementId));
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        var rows = db.LedgerEntries.Where(e => e.CorrelationId == request.Id.ToString("N")).OrderBy(e => e.Id).Select(e => e.EntryType).ToList();
        Assert.Equal(["refund.approved", "entitlement.frozen", "refund.sent", "entitlement.revoked", FeeEntries.CreditedBack, "refund.completed"], rows);
        var credit = db.LedgerEntries.Single(e => e.CorrelationId == request.Id.ToString("N") && e.EntryType == FeeEntries.CreditedBack);
        Assert.Equal(60, credit.FiatAmount!.MinorUnits);
        Assert.Equal(purchase.DeveloperId.ToString("D"), credit.SubjectId);
    }

    [Fact]
    public async Task A_preimage_for_the_buyers_invoice_completes_at_once_and_a_wrong_one_is_rejected()
    {
        var clock = new TestClock(_start);
        var preimage = RandomNumberGenerator.GetBytes(32);
        var invoice = Bolt11.Encode(new Key(), "lnbcrt", 5_000_000, SHA256.HashData(preimage), SHA256.HashData("refund"u8), _start, (int)TimeSpan.FromDays(10).TotalSeconds);
        var (purchase, request) = await RequestAsync(clock, invoice);
        await Run(clock, e => e.ApproveAsync(purchase.DeveloperAccountId, request.Id, Ct));

        var wrong = await Assert.ThrowsAsync<RefundRefusedException>(() => Run(clock, e => e.RecordSentAsync(purchase.DeveloperAccountId, request.Id, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), null, Ct)));
        Assert.Contains("doesn't match", wrong.Message, StringComparison.Ordinal);

        await Run(clock, e => e.RecordSentAsync(purchase.DeveloperAccountId, request.Id, Convert.ToHexString(preimage), null, Ct));

        Assert.Equal(RefundStatus.Completed, (await RowAsync(request.Id)).Status);
        Assert.Equal(EntitlementStatus.Revoked, await EntitlementStatusAsync(purchase.EntitlementId));
    }

    [Fact]
    public async Task A_lightning_address_refund_needs_a_paid_invoice_for_the_amount_and_waits_for_the_buyer()
    {
        var clock = new TestClock(_start);
        var (purchase, request) = await RequestAsync(clock, "buyer@wallet.example");
        await Run(clock, e => e.ApproveAsync(purchase.DeveloperAccountId, request.Id, Ct));
        var preimage = RandomNumberGenerator.GetBytes(32);
        var small = Bolt11.Encode(new Key(), "lnbcrt", 4_000_000, SHA256.HashData(preimage), SHA256.HashData("x"u8), _start, 600);
        var paid = Bolt11.Encode(new Key(), "lnbcrt", 5_000_000, SHA256.HashData(preimage), SHA256.HashData("x"u8), _start, 600);

        await Assert.ThrowsAsync<RefundRefusedException>(() => Run(clock, e => e.RecordSentAsync(purchase.DeveloperAccountId, request.Id, Convert.ToHexString(preimage), null, Ct)));
        await Assert.ThrowsAsync<RefundRefusedException>(() => Run(clock, e => e.RecordSentAsync(purchase.DeveloperAccountId, request.Id, Convert.ToHexString(preimage), small, Ct)));
        await Run(clock, e => e.RecordSentAsync(purchase.DeveloperAccountId, request.Id, Convert.ToHexString(preimage), paid, Ct));
        Assert.Equal(RefundStatus.Sent, (await RowAsync(request.Id)).Status);

        await Run(clock, e => e.ConfirmReceivedAsync([purchase.Holder], request.Id, Ct));
        Assert.Equal(RefundStatus.Completed, (await RowAsync(request.Id)).Status);
    }

    [Fact]
    public async Task A_disputed_refund_is_not_confirmed_automatically()
    {
        var clock = new TestClock(_start);
        var (purchase, request) = await RequestAsync(clock, "buyer@wallet.example");
        await Run(clock, e => e.ApproveAsync(purchase.DeveloperAccountId, request.Id, Ct));
        var preimage = RandomNumberGenerator.GetBytes(32);
        var paid = Bolt11.Encode(new Key(), "lnbcrt", 5_000_000, SHA256.HashData(preimage), SHA256.HashData("x"u8), _start, 600);
        await Run(clock, e => e.RecordSentAsync(purchase.DeveloperAccountId, request.Id, Convert.ToHexString(preimage), paid, Ct));

        await Run(clock, e => e.DisputeAsync([purchase.Holder], request.Id, Ct));
        clock.Advance(TimeSpan.FromDays(30));
        await Run(clock, e => e.ConfirmDueAsync(Ct));

        var row = await RowAsync(request.Id);
        Assert.Equal((RefundStatus.Sent, true), (row.Status, row.Disputed));
        Assert.Equal(EntitlementStatus.Frozen, await EntitlementStatusAsync(purchase.EntitlementId));
    }

    [Fact]
    public async Task Owed_refunds_cant_be_declined_and_other_developers_cant_touch_them()
    {
        var clock = new TestClock(_start);
        var (purchase, request) = await RequestAsync(clock, "buyer@wallet.example");

        await Assert.ThrowsAsync<RefundRefusedException>(() => Run(clock, e => e.DeclineAsync(purchase.DeveloperAccountId, request.Id, "no", Ct)));
        await Assert.ThrowsAsync<RefundNotFoundException>(() => Run(clock, e => e.ApproveAsync(Guid.NewGuid(), request.Id, Ct)));
        await Assert.ThrowsAsync<RefundRefusedException>(() => Run(clock, e => e.RecordSentAsync(purchase.DeveloperAccountId, request.Id, "00", null, Ct)));
        Assert.Equal(RefundStatus.Requested, (await RowAsync(request.Id)).Status);
    }

    private async Task<(RefundSeed.Purchase Purchase, RefundRequest Request)> RequestAsync(TestClock clock, string destination)
    {
        var purchase = await RefundSeed.PurchaseAsync(postgres.AppConnectionString, EntitlementHolder.ForAccount(Guid.NewGuid()), _start.AddDays(-2));
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var requests = new RefundRequests(db, new EfUnitOfWork(db), new EfLedgerWriter(db), Bitcoin(), clock);
        return (purchase, await requests.RequestAsync([purchase.Holder], purchase.EntitlementId, destination, null, Ct));
    }

    private async Task Run(TestClock clock, Func<RefundExecution, Task> act) => await Run<int>(clock, async e => { await act(e); return 0; });

    private async Task<T> Run<T>(TestClock clock, Func<RefundExecution, Task<T>> act)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var ledger = new EfLedgerWriter(db);
        var execution = new RefundExecution(db, new EfUnitOfWork(db), ledger, new FeeAccounts(db, ledger, clock), Bitcoin(), clock, NullLogger<RefundExecution>.Instance);
        return await act(execution);
    }

    private static IOptions<BitcoinOptions> Bitcoin() => Options.Create(new BitcoinOptions { Network = "regtest" });

    private static string PayTo(BitcoinAddress address, long sats)
    {
        var tx = Network.RegTest.CreateTransaction();
        tx.Inputs.Add(new OutPoint(new uint256(RandomNumberGenerator.GetBytes(32)), 0));
        tx.Outputs.Add(new TxOut(NBitcoin.Money.Satoshis(sats), address));
        tx.Outputs.Add(new TxOut(NBitcoin.Money.Satoshis(10_000), new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.RegTest)));
        return tx.ToHex();
    }

    private async Task<RefundRequest> RowAsync(Guid id)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        return await db.RefundRequests.AsNoTracking().SingleAsync(r => r.Id == id, Ct);
    }

    private async Task<EntitlementStatus> EntitlementStatusAsync(Guid id)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        return await db.Entitlements.Where(e => e.Id == id).Select(e => e.Status).SingleAsync(Ct);
    }
}
