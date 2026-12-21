using BTCPayServer.Client;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments.Btcpay;

/// <summary>Greenfield clients on the <c>Btcpay</c> named HTTP client (SOCKS proxy, no request logging).</summary>
internal sealed class BtcpayClientFactory(IHttpClientFactory httpClients, IOptionsMonitor<BtcpayOptions> options)
{
    public const string HttpClientName = "Freeside.Btcpay";

    public BTCPayServerClient Create()
    {
        var settings = options.CurrentValue;
        if (!settings.IsConfigured)
        {
            throw new InvalidOperationException("The BTCPay rail isn't configured (Btcpay:BaseUrl).");
        }

        return new BTCPayServerClient(new Uri(settings.BaseUrl!), settings.ApiKey, httpClients.CreateClient(HttpClientName));
    }
}
