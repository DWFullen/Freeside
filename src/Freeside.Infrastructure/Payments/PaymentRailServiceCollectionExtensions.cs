using Freeside.Core.Fakes;
using System.Net;
using Freeside.Core.Messaging;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Orders;
using Freeside.Infrastructure.Payments.Btcpay;
using Freeside.Infrastructure.Payments.Lnurl;
using Freeside.Infrastructure.Payouts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments;

public static class PaymentRailServiceCollectionExtensions
{
    /// <summary>The read-only BTCPay connection check (#38), for <c>Freeside.Worker check-btcpay</c>. Requires <c>AddBitcoinNetwork</c>.</summary>
    public static IServiceCollection AddBtcpayConnectionCheck(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddBtcpayClient();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(provider => new BtcpayConnectionCheck(
            provider.GetRequiredService<BtcpayClientFactory>(),
            provider.GetRequiredService<IOptions<BtcpayOptions>>(),
            provider.GetRequiredService<IOptions<Freeside.Core.Bitcoin.BitcoinOptions>>(),
            provider.GetRequiredService<TimeProvider>()));
        return services;
    }

    /// <summary>
    /// The <c>Btcpay</c> options and the Greenfield client factory on its own HTTP client: through
    /// the Tor sidecar when <c>Btcpay:SocksProxy</c> is set, with request logging off. Used by the
    /// rails and by the connection check (#38).
    /// </summary>
    public static IServiceCollection AddBtcpayClient(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<BtcpayOptions>()
            .BindConfiguration(BtcpayOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<BtcpayOptions>, BtcpayOptionsValidator>());

        services.AddHttpClient(BtcpayClientFactory.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(provider =>
            {
                var proxy = provider.GetRequiredService<IOptions<BtcpayOptions>>().Value.SocksProxy;
                return new SocketsHttpHandler
                {
                    // .NET passes the host name to the SOCKS5 proxy, which resolves it: Tor does
                    // that for .onion addresses (ADR 0013).
                    Proxy = string.IsNullOrWhiteSpace(proxy) ? null : new WebProxy(new Uri(proxy)),
                    UseProxy = !string.IsNullOrWhiteSpace(proxy),
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                };
            })
            .ConfigureHttpClient((provider, client) =>
                client.Timeout = provider.GetRequiredService<IOptions<BtcpayOptions>>().Value.RequestTimeout)

            // The default HTTP logging writes request URLs, and BTCPay's is a secret (ADR 0013).
            .RemoveAllLoggers();

        services.TryAddSingleton<BtcpayClientFactory>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="PaymentService"/>, <see cref="OrderService"/> (as its payment observer) and the BTCPay rail: its options, HTTP client, webhook
    /// inbox handler and network check. Without <c>Btcpay:BaseUrl</c> the rail is registered but held
    /// off, so the selector skips it (project.md P8, ADR 0013). Requires <c>AddBitcoinNetwork</c>,
    /// <c>AddFreesidePayments</c>, <c>AddFreesideDatabase</c> and <c>AddFreesideMessaging</c>.
    /// </summary>
    public static IServiceCollection AddFreesidePaymentRails(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddBtcpayClient();
        services.TryAddScoped<PaymentService>();
        services.TryAddScoped<CheckoutRails>();
        services.TryAddScoped<SharedRailHealth>();
        services.AddHostedService<RailHealthRecorder>();

        // Orders follow their payments inside the payment's transaction (project.md §4.5).
        services.TryAddScoped<OrderService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPaymentObserver, OrderService>(provider => provider.GetRequiredService<OrderService>()));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPaymentObserver, Fees.PlatformPaymentObserver>());

        // After OrderService: when one rail pays a dual-rail order, cancel the other request (#96).
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPaymentObserver, DualRailObserver>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, DualRailCancelHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IInboxHandler, BtcpayInboxHandler>());
        services.TryAddSingleton<BtcpayOnchainRail>();
        services.AddSingleton<IPaymentRail>(provider => provider.GetRequiredService<BtcpayOnchainRail>());
        services.AddHostedService<BtcpayNetworkGuard>();

        services.AddLnurlRail();

        // On-chain payout key intake (#83). The web host only parses and queues.
        services.TryAddScoped<OnchainPayoutIntake>();
        return services;
    }

    /// <summary>
    /// Worker only: creates developers' BTCPay stores with <c>Btcpay:ProvisioningApiKey</c> (#83).
    /// Requires <see cref="AddFreesidePaymentRails"/> and Data Protection.
    /// </summary>
    public static IServiceCollection AddFreesideStoreProvisioning(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<BtcpayStoreProvisioner>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobHandler, ProvisionOnchainStoreJob>());
        return services;
    }

    /// <summary>Worker only: polls open LUD-21 invoices (#93).</summary>
    public static IServiceCollection AddFreesideLnurlPolling(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<LnurlVerifyPoller>();
        services.AddHostedService(provider => provider.GetRequiredService<LnurlVerifyPoller>());
        return services;
    }

    /// <summary>
    /// The web host's half of the rule that only the worker holds the provisioning key (project.md
    /// P4): fails at startup when <c>Btcpay:ProvisioningApiKey</c> is set.
    /// </summary>
    public static IServiceCollection RefuseStoreProvisioningKey(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<BtcpayOptions>().Validate(
            options => string.IsNullOrEmpty(options.ProvisioningApiKey),
            "Btcpay:ProvisioningApiKey must not be set on the web host: only the worker creates stores (project.md P4).");
        return services;
    }

    /// <summary>
    /// Checkout (#91): <see cref="Checkout.CheckoutService"/>, and on regtest the unsigned payout
    /// plans when <c>Payments:PayoutPlanAdapter</c> is <c>Fake</c>. Requires
    /// <see cref="AddFreesidePaymentRails"/>.
    /// </summary>
    public static IServiceCollection AddFreesideCheckout(this IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddScoped<Checkout.CheckoutService>();
        Fees.FeeServiceCollectionExtensions.AddFreesideFeeAccounts(services);
        services.AddOptions<Fees.PlatformPaymentOptions>().BindConfiguration(Fees.PlatformPaymentOptions.SectionName);
        services.TryAddScoped<Fees.PlatformPayments>();
        services.TryAddScoped<Fees.TitleListing>();
        services.TryAddScoped<Catalog.TitleManagement>();
        services.TryAddScoped<Catalog.Storefronts>();
        services.TryAddScoped<Catalog.ProductPages>();
        services.TryAddScoped<Catalog.CatalogFeed>();
        services.TryAddScoped<Catalog.CatalogSearch>();
        services.TryAddScoped<Catalog.DeveloperDashboard>();
        services.TryAddScoped<Catalog.BuildRetention>();
        Tax.TaxServiceCollectionExtensions.AddFreesideSalesTaxReport(services);
        services.AddFreesideReconciliation();
        Operations.OperationsServiceCollectionExtensions.AddFreesideReviewQueue(services);
        Dmca.DmcaServiceCollectionExtensions.AddFreesideDmca(services);
        services.TryAddScoped<Refunds.RefundRequests>();
        services.TryAddScoped<Refunds.RefundExecution>();
        services.TryAddScoped<Refunds.RefundSla>();
        services.TryAddScoped<Checkout.FreeClaimService>();
        services.TryAddScoped<Library.LibraryService>();
        services.TryAddScoped<Library.ClaimCodes>();
        if (configuration[$"{PaymentOptions.SectionName}:PayoutPlanAdapter"] == StrikeOptions.FakeAdapter)
        {
            services.AddFake<IPayoutPlanSource, Checkout.UnsignedPayoutPlans>();
        }

        if (configuration[$"{PaymentOptions.SectionName}:RateAdapter"] == PaymentOptions.ExchangeRateAdapter)
        {
            services.AddExchangeRates();
        }

        return services;
    }

    /// <summary>The BTC/USD rate from exchange tickers (#14, #90).</summary>
    internal static IServiceCollection AddExchangeRates(this IServiceCollection services)
    {
        services.AddOptions<Rates.RateOptions>()
            .BindConfiguration(Rates.RateOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<Rates.RateOptions>, Rates.RateOptionsValidator>());
        services.AddHttpClient(Rates.ExchangeRateSource.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            .ConfigureHttpClient(client =>
            {
                // Coinbase refuses requests without one. Generic: it names no merchant.
                client.DefaultRequestHeaders.UserAgent.ParseAdd("rates-client/1.0");
                client.Timeout = Timeout.InfiniteTimeSpan;
            });
        services.TryAddSingleton<IRateSource, Rates.ExchangeRateSource>();
        return services;
    }

    /// <summary>
    /// The LUD-21 Lightning backup rail (#93): needs no platform credentials, only outbound HTTPS
    /// to developers' providers, through the SSRF guard. Needs the database and Bitcoin options.
    /// </summary>
    internal static IServiceCollection AddLnurlRail(this IServiceCollection services)
    {
        services.AddOptions<LnurlOptions>()
            .BindConfiguration(LnurlOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<LnurlOptions>, LnurlOptionsValidator>());
        services.AddHttpClient(LnurlVerifyRail.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(provider =>
            {
                var lnurl = provider.GetRequiredService<IOptionsMonitor<LnurlOptions>>();
                return new SocketsHttpHandler
                {
                    // LNURL forbids nothing here, but a redirect could lead past the address guard's intent.
                    AllowAutoRedirect = false,
                    UseProxy = false,
                    ConnectCallback = OutboundAddressGuard.Connect(() => lnurl.CurrentValue.AllowLoopback),
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                };
            })
            .ConfigureHttpClient((provider, client) =>
                client.Timeout = provider.GetRequiredService<IOptionsMonitor<LnurlOptions>>().CurrentValue.RequestTimeout)

            // Verify URLs can carry provider tokens; don't log request URLs.
            .RemoveAllLoggers();
        services.TryAddSingleton<LnurlVerifyRail>();
        services.AddSingleton<IPaymentRail>(provider => provider.GetRequiredService<LnurlVerifyRail>());
        services.TryAddSingleton<ILightningAddressProbe>(provider => provider.GetRequiredService<LnurlVerifyRail>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IInboxHandler, LnurlVerifyInboxHandler>());

        return services;
    }
}
