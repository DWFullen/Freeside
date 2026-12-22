using System.Text;
using Freeside.Core.Messaging;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Observability;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Payments.Btcpay;
using Freeside.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using C = Freeside.Core.Payments.RailInvoiceConditions;
using S = Freeside.Core.Payments.RailInvoiceState;

namespace Freeside.Infrastructure.Tests.Payments;

/// <summary>
/// Payment state follows the rail one re-fetch at a time, each change a row update and a ledger
/// entry in one transaction (AGENTS.md §2, invariants 2, 7 and 15; §4.6).
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class PaymentServiceTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ScriptedRail _rail = new();

    [Fact]
    public async Task Follows_the_rail_from_created_to_paid_with_one_ledger_entry_per_change()
    {
        var invoice = await CreateAsync();

        foreach (var (state, conditions) in new[] { (S.New, C.PaidPartial), (S.Processing, C.None), (S.Processing, C.None), (S.Settled, C.None), (S.Settled, C.None) })
        {
            _rail.Next = (state, conditions);
            await RefreshAsync(invoice);
        }

        Assert.Equal(("Paid", false, (string?)null), await RowAsync(invoice));
        Assert.Equal(
            ["payment.created: -> AwaitingPayment", "payment.state: AwaitingPayment -> PaymentSeen", "payment.state: PaymentSeen -> Confirming", "payment.state: Confirming -> Paid"],
            await LedgerAsync(invoice));
    }

    [Fact]
    public async Task Emits_created_state_changes_and_payment_to_entitlement_time_per_rail()
    {
        // A rail ID of its own, because the meter is shared with tests running in parallel.
        var rail = new RailId("metrics-" + Guid.NewGuid().ToString("N")[..8]);
        _rail = new ScriptedRail { Id = rail };
        using var metrics = new Observability.MetricCapture();
        var invoice = await CreateAsync();

        foreach (var (state, conditions) in new[] { (S.Processing, C.None), (S.Settled, C.None), (S.Settled, C.None) })
        {
            _rail.Next = (state, conditions);
            await RefreshAsync(invoice);
        }

        Assert.Single(metrics.Of(PaymentMetrics.InvoicesCreatedName, ("rail", rail.Value)));
        Assert.Equal(
            ["Confirming", "Paid"],
            metrics.Of(PaymentMetrics.InvoiceStateName, ("rail", rail.Value)).Select(m => m.Tags["state"]));
        var elapsed = Assert.Single(metrics.Of(PaymentMetrics.PaymentToEntitlementName, ("rail", rail.Value)));
        Assert.InRange(elapsed.Value, 0, 60_000);
        Assert.All(metrics.All.Where(m => m.Tags.TryGetValue("rail", out var r) && r == rail.Value), m =>
            Assert.DoesNotContain(m.Tags.Values, v => v.Contains(invoice.ExternalId, StringComparison.Ordinal) || v.Contains("store-1", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Lightning_style_straight_to_paid_counts_the_change_but_has_no_seen_time()
    {
        var rail = new RailId("metrics-" + Guid.NewGuid().ToString("N")[..8]);
        _rail = new ScriptedRail { Id = rail };
        using var metrics = new Observability.MetricCapture();
        var invoice = await CreateAsync();

        _rail.Next = (S.Settled, C.None);
        await RefreshAsync(invoice);

        Assert.Equal("Paid", Assert.Single(metrics.Of(PaymentMetrics.InvoiceStateName, ("rail", rail.Value))).Tags["state"]);
        Assert.Empty(metrics.Of(PaymentMetrics.PaymentToEntitlementName, ("rail", rail.Value)));
    }

    [Fact]
    public async Task A_backward_move_is_applied_and_frozen_for_review()
    {
        var invoice = await CreateAsync();
        _rail.Next = (S.Settled, C.None);
        await RefreshAsync(invoice);

        _rail.Next = (S.Invalid, C.None);
        var decision = await RefreshAsync(invoice);

        Assert.Equal(ReviewReasons.Invalid, decision!.ReviewReason);
        Assert.Equal(("Invalid", true, ReviewReasons.Invalid), await RowAsync(invoice));
        Assert.Equal("payment.state: Paid -> Invalid (invalid)", (await LedgerAsync(invoice))[^1]);
    }

    [Fact]
    public async Task Settled_again_after_invalid_stays_invalid_in_review()
    {
        var invoice = await CreateAsync();
        foreach (var state in new[] { S.Settled, S.Invalid, S.Settled })
        {
            _rail.Next = (state, C.None);
            await RefreshAsync(invoice);
        }

        // The second move to Paid has the same idempotency key as the first, so it's rolled back.
        Assert.Equal(("Invalid", true, ReviewReasons.Invalid), await RowAsync(invoice));
        Assert.Equal(3, (await LedgerAsync(invoice)).Count);
    }

    [Fact]
    public async Task Settled_under_a_weaker_speed_policy_is_paid_but_frozen_for_review()
    {
        var invoice = await CreateAsync();
        _rail.Next = (S.Settled, C.SettlementPolicyViolated);

        await RefreshAsync(invoice);

        Assert.Equal(("Paid", true, ReviewReasons.SettlementPolicy), await RowAsync(invoice));
    }

    [Fact]
    public async Task An_over_payment_after_settling_is_recorded_once()
    {
        var invoice = await CreateAsync();
        _rail.Next = (S.Settled, C.None);
        await RefreshAsync(invoice);

        _rail.Next = (S.Settled, C.OverPaid);
        await RefreshAsync(invoice);
        await RefreshAsync(invoice);

        Assert.True(await ScalarAsync<bool>("SELECT over_paid FROM rail_invoices WHERE external_id = @id", invoice.ExternalId));
        Assert.Equal("payment.over-paid: Paid -> Paid", (await LedgerAsync(invoice))[^1]);
        Assert.Equal(3, (await LedgerAsync(invoice)).Count);
    }

    [Fact]
    public async Task Concurrent_refreshes_of_one_invoice_apply_the_change_once()
    {
        var invoice = await CreateAsync();
        _rail.Next = (S.Settled, C.None);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => RefreshAsync(invoice), Ct)));

        Assert.Equal(["payment.created: -> AwaitingPayment", "payment.state: AwaitingPayment -> Paid"], await LedgerAsync(invoice));
    }

    [Fact]
    public async Task Our_own_cancel_of_an_unpaid_invoice_ends_cancelled_without_review()
    {
        var invoice = await CreateAsync();

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        await Service(db).CancelAsync(invoice, Ct);

        Assert.Contains(invoice.ExternalId, _rail.Cancelled);
        Assert.Equal(("Cancelled", false, (string?)null), await RowAsync(invoice));
        Assert.Equal(["payment.created: -> AwaitingPayment", "payment.cancel-requested: AwaitingPayment -> AwaitingPayment", "payment.state: AwaitingPayment -> Cancelled"], await LedgerAsync(invoice));
    }

    [Fact]
    public async Task An_invoice_we_did_not_create_is_ignored()
    {
        Assert.Null(await RefreshAsync(new RailInvoiceRef(RailId.BtcpayOnchain, "store-1", "not-ours-" + Guid.NewGuid().ToString("N"))));
        Assert.Equal(0, _rail.Fetches);
    }

    [Fact]
    public async Task The_inbox_handler_refreshes_the_invoice_a_captured_webhook_names()
    {
        // The fixture's store and invoice, as if this platform had created that invoice.
        var body = BtcpayFixtures.Body("paid-07-InvoiceSettled");
        var envelope = BtcpayWebhook.Parse(body)!;
        var invoice = new RailInvoiceRef(RailId.BtcpayOnchain, envelope.StoreId!, envelope.InvoiceId!);
        await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString,
            "DELETE FROM rail_invoices WHERE rail = 'btcpay-onchain' AND external_id = @id", ("id", invoice.ExternalId));
        _rail.NextInvoice = invoice;
        await CreateAsync(invoice.Account);
        _rail.Next = (S.Settled, C.None);

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        await new BtcpayInboxHandler(Service(db)).HandleAsync(
            new WorkItem(1, "InvoiceSettled", Encoding.UTF8.GetString(body), 1, null), Ct);

        Assert.Equal(("Paid", false, (string?)null), await RowAsync(invoice));
        Assert.Contains(envelope.DeliveryId, await ScalarAsync<string>(
            "SELECT string_agg(source_event_id, ',') FROM ledger_entries WHERE subject_id = @id", $"btcpay-onchain:{invoice.ExternalId}"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_inbox_handler_refuses_a_message_that_is_not_an_invoice_event()
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new BtcpayInboxHandler(Service(db)).HandleAsync(
            new WorkItem(1, "X", """{"deliveryId":"d","type":"PayoutCreated"}""", 1, null), Ct));
    }

    [Theory]
    [InlineData("SELECT", true)]
    [InlineData("INSERT", true)]
    [InlineData("UPDATE", true)]
    [InlineData("DELETE", false)]
    [InlineData("TRUNCATE", false)]
    public async Task The_app_role_can_record_but_not_delete_rail_invoices(string privilege, bool expected) =>
        Assert.Equal(expected, await PostgresFixture.ScalarAsync<bool>(postgres.SuperuserConnectionString,
            $"SELECT has_table_privilege('{PostgresFixture.AppLogin}', 'rail_invoices', '{privilege}')"));

    private async Task<RailInvoiceRef> CreateAsync(string account = "store-1")
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var invoice = await Service(db).CreateAsync(new RailRoute(_rail, account), "order-1", new MilliSats(100_000_000), "corr-" + Guid.NewGuid().ToString("N"), Ct);
        return invoice.Ref;
    }

    private async Task<PaymentDecision?> RefreshAsync(RailInvoiceRef invoice)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        return await Service(db).RefreshAsync(invoice, "test", "delivery-1", Ct);
    }

    private PaymentService Service(FreesideDbContext db) =>
        new(db, new EfUnitOfWork(db), new EfLedgerWriter(db), [_rail], [], TimeProvider.System, NullLogger<PaymentService>.Instance);

    private async Task<(string State, bool NeedsReview, string? Reason)> RowAsync(RailInvoiceRef invoice)
    {
        await using var connection = new NpgsqlConnection(postgres.SuperuserConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT state, needs_review, review_reason FROM rail_invoices WHERE rail = @rail AND external_id = @id", connection);
        command.Parameters.AddWithValue("rail", invoice.Rail.Value);
        command.Parameters.AddWithValue("id", invoice.ExternalId);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (reader.GetString(0), reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private async Task<List<string>> LedgerAsync(RailInvoiceRef invoice)
    {
        await using var connection = new NpgsqlConnection(postgres.SuperuserConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT entry_type || ': ' || coalesce(previous_state, '') || ' -> ' || next_state || coalesce(' (' || reason || ')', '')
            FROM ledger_entries WHERE subject_type = 'rail-invoice' AND subject_id = @subject ORDER BY id
            """, connection);
        command.Parameters.AddWithValue("subject", $"{invoice.Rail}:{invoice.ExternalId}");
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0).Replace(":  ->", ": ->", StringComparison.Ordinal));
        }

        return rows;
    }

    private async Task<T> ScalarAsync<T>(string sql, string id)
    {
        await using var connection = new NpgsqlConnection(postgres.SuperuserConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Returns whatever state the test sets, for whichever invoice is asked about.</summary>
    private sealed class ScriptedRail : IPaymentRail
    {
        public (S State, C Conditions) Next { get; set; } = (S.New, C.None);

        public RailInvoiceRef? NextInvoice { get; set; }

        public int Fetches { get; private set; }

        public HashSet<string> Cancelled { get; } = [];

        public RailId Id { get; init; } = RailId.BtcpayOnchain;

        public RailLayer Layer => RailLayer.OnChain;

        public Task<RailInvoice> CreateAsync(PaymentRequestSpec request, CancellationToken cancellationToken = default)
        {
            var reference = NextInvoice ?? new RailInvoiceRef(Id, request.Account, "inv-" + Guid.NewGuid().ToString("N"));
            NextInvoice = null;
            return Task.FromResult(new RailInvoice(reference, StubBtcpay.RegtestAddress, request.Amount, DateTimeOffset.UtcNow.AddMinutes(15)));
        }

        public Task<RailInvoiceSnapshot> GetAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default)
        {
            Fetches++;
            return Task.FromResult(new RailInvoiceSnapshot(invoice, Next.State, Next.Conditions));
        }

        public Task CancelAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default)
        {
            Cancelled.Add(invoice.ExternalId);
            Next = (S.Invalid, C.ManuallyMarked);
            return Task.CompletedTask;
        }
    }
}
