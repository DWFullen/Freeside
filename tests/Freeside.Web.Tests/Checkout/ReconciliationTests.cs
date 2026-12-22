using System.Diagnostics.Metrics;
using System.Net;
using Freeside.Core.Catalog;
using Freeside.Core.Payments;
using Freeside.Core.Payments.Fakes;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Web.Tests.Checkout;

/// <summary>
/// Reconciliation (#120, #139): a dropped webhook is caught by polling (AGENTS.md §7.2), and the
/// daily comparison reports drift, including a sale paid into a platform account (P1), without
/// changing anything.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class ReconciliationTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> Settings(string? platformStrike = null) => new()
    {
        ["Payments:Strike:Adapter"] = "Fake",
        ["Payments:RateAdapter"] = "Fake",
        ["Payments:PayoutPlanAdapter"] = "Fake",
        ["Reconciliation:MinimumAge"] = "00:00:00",
        ["Reconciliation:Batch"] = "100000",
        ["Platform:Payments:StrikeAccount"] = platformStrike,
    };

    [Fact]
    public async Task A_settlement_whose_webhook_never_came_is_applied_by_the_poll()
    {
        await using var factory = new AuthWebFactory(services, Settings());
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        var invoice = await StartAsync(factory, title);
        factory.Services.GetServices<IPaymentRail>().OfType<FakeStrikeRail>().Single().Settle(invoice);

        // No webhook and no refresh: only reconciliation can notice.
        Assert.Equal("AwaitingPayment", await StateAsync(invoice));
        long caught = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == ReconciliationMetrics.MeterName && instrument.Name == "freeside.reconciliation.caught")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref caught, value));
        listener.Start();

        using var scope = factory.Services.CreateScope();
        var moved = await scope.ServiceProvider.GetRequiredService<PaymentReconciler>().PollAsync(Ct);

        Assert.True(moved >= 1);
        Assert.True(Interlocked.Read(ref caught) >= 1);
        Assert.Equal("Paid", await StateAsync(invoice));
        Assert.Equal("Paid", await CheckoutSeed.LatestOrderStateAsync(services.AppConnectionString, title.DeveloperId));
        Assert.Equal(1L, await PostgresFixture.ScalarAsync<long>(
            services.AppConnectionString,
            $"SELECT count(*) FROM ledger_entries WHERE subject_id = '{invoice.Rail}:{invoice.ExternalId}' AND entry_type = 'payment.state' AND source = 'reconcile' AND next_state = 'Paid'"));
    }

    [Fact]
    public async Task The_daily_report_records_drift_once_and_changes_nothing()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        await using var factory = new AuthWebFactory(services, Settings(platformStrike: $"fake-{title.DeveloperId:N}"));
        var settled = await StartAsync(factory, title);
        factory.Services.GetServices<IPaymentRail>().OfType<FakeStrikeRail>().Single().Settle(settled);
        var tampered = await StartAsync(factory, title);
        await PostgresFixture.ScalarAsync<int>(
            services.Postgres.SuperuserConnectionString,
            $"WITH u AS (UPDATE rail_invoices SET state = 'Confirming' WHERE rail = 'strike' AND external_id = '{tampered.ExternalId}' RETURNING 1) SELECT count(*)::int FROM u");

        using var scope = factory.Services.CreateScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<PaymentReconciler>();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var drift = await reconciler.DriftAsync(today, Ct);

        // The rail says Paid; the row never heard. Reported, not applied (invariant 15).
        Assert.Contains(drift, d => d.ExternalId == settled.ExternalId && d.Kind == DriftKinds.State && d.Detail.StartsWith("AwaitingPayment → Paid", StringComparison.Ordinal));
        Assert.Equal("AwaitingPayment", await StateAsync(settled));

        // A sale into the platform's own Strike account (P1).
        Assert.Contains(drift, d => d.ExternalId == settled.ExternalId && d.Kind == DriftKinds.MisroutedSale);

        // The row was changed behind the ledger's back.
        Assert.Contains(drift, d => d.ExternalId == tampered.ExternalId && d.Kind == DriftKinds.Ledger && d.Detail == "row Confirming, ledger AwaitingPayment");

        // Running again for the same day adds nothing.
        Assert.DoesNotContain(await reconciler.DriftAsync(today, Ct), d => d.ExternalId == settled.ExternalId || d.ExternalId == tampered.ExternalId);
        Assert.Equal(1L, await PostgresFixture.ScalarAsync<long>(
            services.AppConnectionString,
            $"SELECT count(*) FROM reconciliation_drift WHERE external_id = '{settled.ExternalId}' AND kind = 'misrouted-sale'"));
    }

    private async Task<RailInvoiceRef> StartAsync(AuthWebFactory factory, CheckoutSeed.SeededTitle title)
    {
        using var client = factory.CreateClient();
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, title.StartPage);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UsState"] = "ND",
            ["Zip"] = "58501",
            ["__RequestVerificationToken"] = token,
        });
        using var started = await client.PostAsync(title.StartPage, form, Ct);
        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        return await CheckoutSeed.LatestInvoiceAsync(services.AppConnectionString, title.DeveloperId);
    }

    private Task<string> StateAsync(RailInvoiceRef invoice) => PostgresFixture.ScalarAsync<string>(
        services.AppConnectionString,
        $"SELECT state FROM rail_invoices WHERE rail = '{invoice.Rail}' AND external_id = '{invoice.ExternalId}'");
}
