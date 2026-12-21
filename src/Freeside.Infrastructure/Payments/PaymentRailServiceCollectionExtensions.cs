using System.Net;
using Freeside.Core.Messaging;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Orders;
using Freeside.Infrastructure.Payments.Btcpay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments;

public static class PaymentRailServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="PaymentService"/>, <see cref="OrderService"/> (as its payment observer) and the BTCPay rail: its options, HTTP client, webhook
    /// inbox handler and network check. Without <c>Btcpay:BaseUrl</c> the rail is registered but held
    /// off, so the selector skips it (project.md P8, ADR 0013). Requires <c>AddBitcoinNetwork</c>,
    /// <c>AddFreesidePayments</c>, <c>AddFreesideDatabase</c> and <c>AddFreesideMessaging</c>.
    /// </summary>
    public static IServiceCollection AddFreesidePaymentRails(this IServiceCollection services)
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
        services.TryAddScoped<PaymentService>();

        // Orders follow their payments inside the payment's transaction (project.md §4.5).
        services.TryAddScoped<OrderService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPaymentObserver, OrderService>(provider => provider.GetRequiredService<OrderService>()));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IInboxHandler, BtcpayInboxHandler>());
        services.TryAddSingleton<BtcpayOnchainRail>();
        services.AddSingleton<IPaymentRail>(provider => provider.GetRequiredService<BtcpayOnchainRail>());
        services.AddHostedService<BtcpayNetworkGuard>();
        return services;
    }
}
