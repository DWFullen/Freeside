using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Observability;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;

namespace Freeside.Web.Tests.Checkout;

/// <summary>
/// Rate limits on starting checkouts (#99; AGENTS.md §4.9): per client IP for everyone, per account
/// for signed-in buyers, each rejection counted.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class CheckoutRateLimitTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> Fakes(params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Payments:Strike:Adapter"] = "Fake",
            ["Payments:RateAdapter"] = "Fake",
            ["Payments:PayoutPlanAdapter"] = "Fake",
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return settings;
    }

    [Fact]
    public async Task Checkouts_per_IP_trip_at_the_limit_and_are_counted_while_pages_still_load()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, Fakes(("RateLimits:Checkout:PermitLimit", "2")));
        using var client = factory.CreateClient();
        using var rejections = new Rejections();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var response = await StartAsync(client, title);
            statuses.Add(response.StatusCode);
        }

        using var page = await client.GetAsync(title.StartPage, Ct);

        Assert.Equal([HttpStatusCode.Redirect, HttpStatusCode.Redirect, HttpStatusCode.TooManyRequests], statuses);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("checkout", rejections.Limits);
    }

    [Fact]
    public async Task A_signed_in_buyer_is_held_to_the_per_account_limit()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, Fakes(("Payments:CheckoutsPerAccountPerHour", "1")));
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        using var rejections = new Rejections();

        using var first = await StartAsync(client, title);
        using var second = await StartAsync(client, title);

        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Contains("a lot of checkouts", await second.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Contains("checkouts-per-account", rejections.Limits);
    }

    private static async Task<HttpResponseMessage> StartAsync(HttpClient client, CheckoutSeed.SeededTitle title)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, title.StartPage);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UsState"] = "TX",
            ["Zip"] = "78701",
            ["__RequestVerificationToken"] = token,
        });
        return await client.PostAsync(title.StartPage, form, Ct);
    }

    /// <summary>Collects the limit tags of rejections recorded while it lives.</summary>
    private sealed class Rejections : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentBag<string> _limits = [];

        public Rejections()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == RateLimitMetrics.MeterName && instrument.Name == RateLimitMetrics.RejectedName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == "limit" && tag.Value is string limit)
                    {
                        _limits.Add(limit);
                    }
                }
            });
            _listener.Start();
        }

        public IReadOnlyCollection<string> Limits => _limits;

        public void Dispose() => _listener.Dispose();
    }
}
