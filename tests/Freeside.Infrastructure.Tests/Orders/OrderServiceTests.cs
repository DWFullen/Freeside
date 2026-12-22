using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Freeside.Core.Orders;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Orders;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using C = Freeside.Core.Payments.RailInvoiceConditions;
using S = Freeside.Core.Payments.RailInvoiceState;

namespace Freeside.Infrastructure.Tests.Orders;

/// <summary>
/// Orders follow their rail invoices inside the payment's transaction: settlement grants the
/// entitlements, records the fee, writes the ledger and issues the receipt together, or not at
/// all (project.md §4.5 step 4; AGENTS.md §2 invariants 2, 3, 7 and 15).
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class OrderServiceTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly ExchangeRate _rate = new("100000", Currency.Usd, "test", _now);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ScriptedRail _rail = new();

    [Fact]
    public async Task Settlement_grants_records_the_fee_and_issues_a_receipt_once()
    {
        var (order, invoice) = await CheckoutAsync(lines: 2);

        foreach (var state in new[] { S.Processing, S.Settled, S.Settled })
        {
            _rail.Set(invoice, state);
            await RefreshAsync(invoice);
        }

        var row = await OrderAsync(order.Id);
        Assert.Equal((OrderState.Paid, true, false), (row.State, row.EntitlementsGranted, row.NeedsReview));
        Assert.Equal($"{invoice.Rail}:{invoice.ExternalId}", row.PaidByInvoice);
        Assert.Equal([EntitlementStatus.Active, EntitlementStatus.Active], await EntitlementStatusesAsync(order.Id));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM receipts WHERE order_id = @id", order.Id));
        Assert.Equal(
            ["order.created", "order.state:Confirming", "order.state:Paid", "receipt.issued"],
            await LedgerAsync(OrderService.OrderSubject, order.Id.ToString("D")));
        Assert.Equal(2L, await CountAsync("SELECT count(*) FROM ledger_entries WHERE entry_type = 'entitlement.granted' AND correlation_id = (SELECT correlation_id FROM orders WHERE id = @id)", order.Id));

        // 12% of $15.00, against the developer's fee account.
        Assert.Equal(180L, await CountAsync("SELECT fiat_amount_minor FROM ledger_entries WHERE entry_type = 'fee.accrued' AND reason = 'order ' || @id::text", order.Id));
    }

    [Fact]
    public async Task A_failure_midway_leaves_no_partial_grant()
    {
        var (order, invoice) = await CheckoutAsync();
        _rail.Set(invoice, S.Settled);

        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            var failing = new FailingLedger(new EfLedgerWriter(db), "receipt.issued");
            await Assert.ThrowsAsync<InvalidOperationException>(() => Service(db, failing).RefreshAsync(invoice, "test", "d-1", Ct));
        }

        Assert.Equal((OrderState.AwaitingPayment, false), ((await OrderAsync(order.Id)).State, (await OrderAsync(order.Id)).EntitlementsGranted));
        Assert.Empty(await EntitlementStatusesAsync(order.Id));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM receipts WHERE order_id = @id", order.Id));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM ledger_entries WHERE entry_type = 'fee.accrued' AND reason = 'order ' || @id::text", order.Id));
        Assert.Equal("AwaitingPayment", await ScalarAsync<string>("SELECT state FROM rail_invoices WHERE order_ref = @ref", order.Ref));

        // The retry succeeds and grants once.
        await RefreshAsync(invoice);
        Assert.Equal([EntitlementStatus.Active], await EntitlementStatusesAsync(order.Id));
    }

    [Fact]
    public async Task A_backward_move_freezes_the_entitlements_for_review()
    {
        var (order, invoice) = await CheckoutAsync();
        _rail.Set(invoice, S.Settled);
        await RefreshAsync(invoice);

        _rail.Set(invoice, S.Invalid);
        await RefreshAsync(invoice);

        var row = await OrderAsync(order.Id);
        Assert.Equal((OrderState.Invalid, true, ReviewReasons.Invalid), (row.State, row.NeedsReview, row.ReviewReason));
        Assert.Equal([EntitlementStatus.Frozen], await EntitlementStatusesAsync(order.Id));
    }

    [Fact]
    public async Task A_manual_mark_is_not_fulfilled_until_an_operator_accepts_it()
    {
        var (order, invoice) = await CheckoutAsync();
        _rail.Set(invoice, S.Settled, C.ManuallyMarked);
        await RefreshAsync(invoice);

        Assert.Equal((OrderState.Paid, true, false), ((await OrderAsync(order.Id)).State, (await OrderAsync(order.Id)).NeedsReview, (await OrderAsync(order.Id)).EntitlementsGranted));
        Assert.Empty(await EntitlementStatusesAsync(order.Id));

        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Orders(db).ResolveReviewAsync(order.Id, ReviewResolution.Accept, "ops@example", " ", Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => Orders(db).ResolveReviewAsync(order.Id, ReviewResolution.Accept, "system", "because", Ct));
            await Orders(db).ResolveReviewAsync(order.Id, ReviewResolution.Accept, "ops@example", "Payment checked against the node", Ct);
        }

        Assert.Equal((false, true), ((await OrderAsync(order.Id)).NeedsReview, (await OrderAsync(order.Id)).EntitlementsGranted));
        Assert.Equal([EntitlementStatus.Active], await EntitlementStatusesAsync(order.Id));
        Assert.Equal("ops@example|Payment checked against the node", await ScalarAsync<string>(
            "SELECT actor || '|' || reason FROM ledger_entries WHERE entry_type = 'order.review-accepted' AND subject_id = @ref", order.Id.ToString("D")));
    }

    [Fact]
    public async Task An_operator_cannot_accept_an_order_the_rail_does_not_report_paid()
    {
        var (order, invoice) = await CheckoutAsync();
        _rail.Set(invoice, S.Invalid);
        await RefreshAsync(invoice);

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Orders(db).ResolveReviewAsync(order.Id, ReviewResolution.Accept, "ops@example", "looks fine", Ct));
    }

    [Fact]
    public async Task An_operator_can_revoke_frozen_entitlements()
    {
        var (order, invoice) = await CheckoutAsync();
        _rail.Set(invoice, S.Settled);
        await RefreshAsync(invoice);
        _rail.Set(invoice, S.Invalid);
        await RefreshAsync(invoice);

        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            await Orders(db).ResolveReviewAsync(order.Id, ReviewResolution.Revoke, "ops@example", "Double spend after a reorg", Ct);
        }

        Assert.Equal([EntitlementStatus.Revoked], await EntitlementStatusesAsync(order.Id));
        Assert.False((await OrderAsync(order.Id)).NeedsReview);
    }

    [Fact]
    public async Task An_expired_order_releases_its_fee_reservation()
    {
        var (order, invoice) = await CheckoutAsync(reserveFee: true);
        _rail.Set(invoice, S.Expired);
        await RefreshAsync(invoice);

        Assert.Equal(FeeReservation.Released, (await OrderAsync(order.Id)).FeeReservation);
        Assert.Equal(
            ["fee.reserved", "fee.reservation-released"],
            (await LedgerAsync(OrderService.FeeAccountSubject, order.DeveloperId.ToString("D"))).ToArray());
    }

    [Fact]
    public async Task A_second_invoice_paid_for_a_paid_order_flags_it_overpaid_and_its_expiry_is_ignored()
    {
        var (order, first) = await CheckoutAsync();
        var second = await InvoiceAsync(order);
        _rail.Set(first, S.Settled);
        await RefreshAsync(first);

        _rail.Set(second, S.Expired);
        await RefreshAsync(second);
        Assert.Equal((OrderState.Paid, false), ((await OrderAsync(order.Id)).State, (await OrderAsync(order.Id)).OverPaid));

        _rail.Set(second, S.Settled);
        await RefreshAsync(second);
        Assert.Equal((OrderState.Paid, true), ((await OrderAsync(order.Id)).State, (await OrderAsync(order.Id)).OverPaid));
        Assert.Equal([EntitlementStatus.Active], await EntitlementStatusesAsync(order.Id));
    }

    [Fact]
    public async Task When_one_rail_pays_a_dual_rail_order_the_other_request_is_cancelled()
    {
        var (order, first) = await CheckoutAsync();
        var second = await InvoiceAsync(order);
        var outbox = new CapturingOutbox();

        _rail.Set(second, S.Settled);
        await RefreshAsync(second, outbox);
        var message = Assert.Single(outbox.Messages);
        Assert.Equal(DualRailObserver.MessageType, message.Type);

        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            await new DualRailCancelHandler(db, Service(db), NullLogger<DualRailCancelHandler>.Instance).HandleAsync(message, Ct);
        }

        Assert.Equal([first.ExternalId], _rail.Cancelled);
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM rail_invoices WHERE order_ref = (SELECT replace(id::text, '-', '') FROM orders WHERE id = @id) AND cancel_requested", order.Id));
        var row = await OrderAsync(order.Id);
        Assert.Equal((OrderState.Paid, false), (row.State, row.OverPaid));
        Assert.Equal([EntitlementStatus.Active], await EntitlementStatusesAsync(order.Id));

        // Running the message again (a redelivery) cancels nothing more.
        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            await new DualRailCancelHandler(db, Service(db), NullLogger<DualRailCancelHandler>.Instance).HandleAsync(message, Ct);
        }

        Assert.Single(_rail.Cancelled);
    }

    [Fact]
    public async Task An_order_with_one_request_queues_no_cancel()
    {
        var (_, invoice) = await CheckoutAsync();
        var outbox = new CapturingOutbox();

        _rail.Set(invoice, S.Settled);
        await RefreshAsync(invoice, outbox);

        Assert.Empty(outbox.Messages);
    }

    [Fact]
    public async Task Both_rails_settling_at_once_grant_once_charge_one_fee_and_flag_the_order_overpaid()
    {
        var (order, first) = await CheckoutAsync();
        var second = await InvoiceAsync(order);
        _rail.Set(first, S.Settled);
        _rail.Set(second, S.Settled);

        await Task.WhenAll(RefreshAsync(first), RefreshAsync(second));

        var row = await OrderAsync(order.Id);
        Assert.Equal((OrderState.Paid, true), (row.State, row.OverPaid));
        Assert.Equal([EntitlementStatus.Active], await EntitlementStatusesAsync(order.Id));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM ledger_entries WHERE entry_type = 'fee.accrued' AND reason = 'order ' || @id::text", order.Id));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM receipts WHERE order_id = @id", order.Id));
    }

    [Fact]
    public async Task Refusing_checkout_closes_the_order()
    {
        var (order, _) = await CheckoutAsync(withInvoice: false);
        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            await Orders(db).RefuseCheckoutAsync(order.Id, "payout-config-unverified", Ct);
        }

        Assert.Equal(OrderState.CheckoutRefused, (await OrderAsync(order.Id)).State);
    }

    [Fact]
    public async Task Invoices_that_are_not_for_an_order_are_left_alone()
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var invoice = await Service(db).CreateAsync(new RailRoute(_rail, "store-1"), "topup-1", new MilliSats(1_000_000), "corr-" + Guid.NewGuid().ToString("N"), Ct);
        _rail.Set(invoice.Ref, S.Settled);

        Assert.Equal(PaymentState.Paid, (await Service(db).RefreshAsync(invoice.Ref, "test", null, Ct))!.Target);
    }

    [Theory]
    [InlineData("entitlements", "DELETE", false)]
    [InlineData("entitlements", "UPDATE", true)]
    [InlineData("orders", "DELETE", false)]
    [InlineData("order_lines", "UPDATE", false)]
    [InlineData("order_lines", "DELETE", false)]
    [InlineData("receipts", "UPDATE", false)]
    [InlineData("receipts", "DELETE", false)]
    [InlineData("receipts", "INSERT", true)]
    public async Task The_app_role_never_deletes_an_entitlement_or_changes_a_receipt(string table, string privilege, bool expected) =>
        Assert.Equal(expected, await PostgresFixture.ScalarAsync<bool>(postgres.SuperuserConnectionString,
            $"SELECT has_table_privilege('{PostgresFixture.AppLogin}', '{table}', '{privilege}')"));

    [Fact]
    public async Task Order_lines_and_receipts_are_insert_only_even_for_the_owner()
    {
        var (order, invoice) = await CheckoutAsync();
        _rail.Set(invoice, S.Settled);
        await RefreshAsync(invoice);

        foreach (var sql in new[] { "UPDATE order_lines SET usd_minor = 1 WHERE order_id = @id", "DELETE FROM receipts WHERE order_id = @id" })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => PostgresFixture.ExecuteAsync(postgres.MigratorConnectionString, sql, ("id", order.Id)));
            Assert.Equal(PostgresErrorCodes.RestrictViolation, ex.SqlState);
        }
    }

    private async Task<(Order Order, RailInvoiceRef Invoice)> CheckoutAsync(int lines = 1, bool reserveFee = false, bool withInvoice = true)
    {
        var (developerId, titleIds) = await SeedCatalogAsync(lines);
        var quotes = titleIds.Select((id, i) => (id, PricingRules.Quote(TitlePrice.Fixed(PriceAmount.Usd(500 * (i + 1))), null, _rate))).ToList();
        var holder = EntitlementHolder.ForClaimTokenHash(Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        var (order, orderLines) = Order.Create(Guid.NewGuid(), developerId, holder, quotes, 1200, reserveFee, "TX", "78701", "corr-" + Guid.NewGuid().ToString("N"), _now);

        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            await Orders(db).CreateAsync(order, orderLines, cancellationToken: Ct);
        }

        return (order, withInvoice ? await InvoiceAsync(order) : null!);
    }

    private async Task<RailInvoiceRef> InvoiceAsync(Order order)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var invoice = await Service(db).CreateAsync(new RailRoute(_rail, "store-1"), order.Ref, order.Amount, order.CorrelationId, Ct);
        return invoice.Ref;
    }

    private async Task RefreshAsync(RailInvoiceRef invoice, Core.Messaging.IOutbox? outbox = null)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        await Service(db, outbox: outbox).RefreshAsync(invoice, "test", "delivery-" + Guid.NewGuid().ToString("N"), Ct);
    }

    private PaymentService Service(FreesideDbContext db, ILedgerWriter? ledger = null, Core.Messaging.IOutbox? outbox = null)
    {
        ledger ??= new EfLedgerWriter(db);
        var orders = new OrderService(db, new EfUnitOfWork(db), ledger, TimeProvider.System, NullLogger<OrderService>.Instance);
        IPaymentObserver[] observers = outbox is null ? [orders] : [orders, new DualRailObserver(db, outbox)];
        return new PaymentService(db, new EfUnitOfWork(db), ledger, [_rail], observers, TimeProvider.System, NullLogger<PaymentService>.Instance);
    }

    private static OrderService Orders(FreesideDbContext db) =>
        new(db, new EfUnitOfWork(db), new EfLedgerWriter(db), TimeProvider.System, NullLogger<OrderService>.Instance);

    private async Task<(Guid DeveloperId, List<Guid> TitleIds)> SeedCatalogAsync(int count)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = _now };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", _now);
        db.Users.Add(user);
        db.Developers.Add(developer);
        var titles = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var title = new Title(Guid.NewGuid(), developer.Id, $"title-{i}", $"Title {i}", _now);
            title.SetPrice(TitlePrice.Fixed(PriceAmount.Usd(500)), _now);
            title.List(adultTitlesOpen: false, _now);
            db.Titles.Add(title);
            titles.Add(title.Id);
        }

        await db.SaveChangesAsync(Ct);
        return (developer.Id, titles);
    }

    private async Task<Order> OrderAsync(Guid id)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        return await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
    }

    private async Task<List<EntitlementStatus>> EntitlementStatusesAsync(Guid orderId)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        return await db.Entitlements.AsNoTracking().Where(e => e.OrderId == orderId).Select(e => e.Status).ToListAsync(Ct);
    }

    private async Task<List<string>> LedgerAsync(string subjectType, string subjectId)
    {
        await using var connection = new NpgsqlConnection(postgres.SuperuserConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT entry_type || CASE WHEN entry_type = 'order.state' THEN ':' || next_state ELSE '' END
            FROM ledger_entries WHERE subject_type = @type AND subject_id = @id ORDER BY id
            """, connection);
        command.Parameters.AddWithValue("type", subjectType);
        command.Parameters.AddWithValue("id", subjectId);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private async Task<long> CountAsync(string sql, Guid id) => await ScalarAsync<long>(sql, id);

    private async Task<T> ScalarAsync<T>(string sql, object id)
    {
        await using var connection = new NpgsqlConnection(postgres.SuperuserConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("ref", id);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Fails when asked to write one entry type, after the others in the transaction were written.</summary>
    private sealed class FailingLedger(ILedgerWriter inner, string failOn) : ILedgerWriter
    {
        public Task<LedgerEntry> AppendAsync(LedgerEntry entry, CancellationToken cancellationToken = default) =>
            entry.EntryType == failOn
                ? throw new InvalidOperationException($"Injected failure writing {failOn}.")
                : inner.AppendAsync(entry, cancellationToken);
    }

    /// <summary>Returns the state each test sets per invoice.</summary>
    private sealed class ScriptedRail : IPaymentRail
    {
        private readonly Dictionary<string, (S, C)> _states = [];

        public RailId Id => RailId.BtcpayOnchain;

        public RailLayer Layer => RailLayer.OnChain;

        public void Set(RailInvoiceRef invoice, S state, C conditions = C.None) => _states[invoice.ExternalId] = (state, conditions);

        public Task<RailInvoice> CreateAsync(PaymentRequestSpec request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RailInvoice(new RailInvoiceRef(Id, request.Account, "inv-" + Guid.NewGuid().ToString("N")), "bcrt1qexample", request.Amount, DateTimeOffset.UtcNow.AddMinutes(15)));

        public Task<RailInvoiceSnapshot> GetAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default)
        {
            var (state, conditions) = _states.GetValueOrDefault(invoice.ExternalId, (S.New, C.None));
            return Task.FromResult(new RailInvoiceSnapshot(invoice, state, conditions));
        }

        public List<string> Cancelled { get; } = [];

        public Task CancelAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default)
        {
            Cancelled.Add(invoice.ExternalId);
            _states[invoice.ExternalId] = (S.Expired, C.None);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingOutbox : Core.Messaging.IOutbox
    {
        public List<Core.Messaging.WorkItem> Messages { get; } = [];

        public void Add(string messageType, string payloadJson, string? correlationId = null) =>
            Messages.Add(new Core.Messaging.WorkItem(Messages.Count + 1, messageType, payloadJson, 1, correlationId));
    }
}
