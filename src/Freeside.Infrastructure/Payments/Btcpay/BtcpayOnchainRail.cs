using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using Freeside.Core.Bitcoin;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Freeside.Infrastructure.Payments.Btcpay;

/// <summary>
/// The on-chain rail: one BTCPay store per developer, holding only a watch-only xpub (AGENTS.md §2,
/// invariant 1), with a fresh address for every invoice (invariant 9). Invoices are priced in BTC
/// from a locked sats amount, so no rate source is involved.
/// </summary>
internal sealed class BtcpayOnchainRail(
    BtcpayClientFactory clients,
    IOptions<BitcoinOptions> bitcoin,
    RailHealth health,
    ILogger<BtcpayOnchainRail> logger) : IPaymentRail
{
    public const string PaymentMethodId = "BTC-CHAIN";

    /// <summary>Invoice metadata key for the correlation ID (AGENTS.md §7.5).</summary>
    public const string CorrelationIdKey = "freesideCorrelationId";

    private const decimal _satsPerBitcoin = Sats.PerBitcoin;

    public RailId Id => RailId.BtcpayOnchain;

    public RailLayer Layer => RailLayer.OnChain;

    public async Task<RailInvoice> CreateAsync(PaymentRequestSpec request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Amount.Value % MilliSats.PerSat != 0)
        {
            throw new ArgumentException("On-chain amounts are whole satoshis.", nameof(request));
        }

        var network = bitcoin.Value.GetNetwork();
        var sats = request.Amount.Value / MilliSats.PerSat;
        var invoice = await CallAsync(
            client => client.CreateInvoice(
                request.Account,
                new CreateInvoiceRequest
                {
                    Amount = sats / _satsPerBitcoin,
                    Currency = "BTC",
                    Metadata = new JObject { ["orderId"] = request.OrderRef, [CorrelationIdKey] = request.CorrelationId },
                    Checkout = new InvoiceDataBase.CheckoutOptions
                    {
                        PaymentMethods = [PaymentMethodId],
                        SpeedPolicy = SpeedPolicy.MediumSpeed,
                    },
                },
                cancellationToken),
            request.Account,
            cancellationToken).ConfigureAwait(false);

        var methods = await CallAsync(
            client => client.GetInvoicePaymentMethods(invoice.Id, token: cancellationToken),
            request.Account,
            cancellationToken).ConfigureAwait(false);
        var onChain = methods.SingleOrDefault(m => m.PaymentMethodId == PaymentMethodId)
            ?? throw new RailUnavailableException(Id, RailFailureKind.Transient, "BTCPay returned no on-chain payment method for the invoice.");

        if (!BtcpayNetworks.IsAddressOn(onChain.Destination, network))
        {
            BtcpayLog.WrongNetworkAddress(logger, request.Account, network);
            health.Hold(Id, "network-mismatch");
            throw new RailUnavailableException(Id, RailFailureKind.Transient, "BTCPay returned an address for another network.");
        }

        return new RailInvoice(
            new RailInvoiceRef(Id, request.Account, invoice.Id),
            onChain.Destination,
            new MilliSats(ToSats(onChain.Due) * MilliSats.PerSat),
            invoice.ExpirationTime);
    }

    public async Task<RailInvoiceSnapshot> GetAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var data = await CallAsync(client => client.GetInvoice(invoice.ExternalId, token: cancellationToken), null, cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(data.StoreId, invoice.Account, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"BTCPay invoice {invoice.ExternalId} isn't in store {invoice.Account}.");
        }

        return new RailInvoiceSnapshot(invoice, Map(data.Status), Conditions(data));
    }

    public Task CancelAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        return CallAsync(
            client => client.MarkInvoiceStatus(invoice.ExternalId, new MarkInvoiceStatusRequest { Status = InvoiceStatus.Invalid }, cancellationToken),
            null,
            cancellationToken);
    }

    internal static RailInvoiceState Map(InvoiceStatus status) => status switch
    {
        InvoiceStatus.New => RailInvoiceState.New,
        InvoiceStatus.Processing => RailInvoiceState.Processing,
        InvoiceStatus.Settled => RailInvoiceState.Settled,
        InvoiceStatus.Expired => RailInvoiceState.Expired,
        InvoiceStatus.Invalid => RailInvoiceState.Invalid,

        // Left for PaymentStateMachine to send to review.
        _ => (RailInvoiceState)0,
    };

    internal static RailInvoiceConditions Conditions(InvoiceData invoice)
    {
        var conditions = invoice.AdditionalStatus switch
        {
            InvoiceExceptionStatus.PaidOver => RailInvoiceConditions.OverPaid,
            InvoiceExceptionStatus.PaidPartial => RailInvoiceConditions.PaidPartial,
            InvoiceExceptionStatus.PaidLate => RailInvoiceConditions.PaidLate,
            InvoiceExceptionStatus.Marked => RailInvoiceConditions.ManuallyMarked,
            _ => RailInvoiceConditions.None,
        };

        // We create every invoice with MediumSpeed (AGENTS.md §4.5). Anything faster, or unknown,
        // means it could settle at 0-conf.
        if (invoice.Checkout?.SpeedPolicy is not (SpeedPolicy.MediumSpeed or SpeedPolicy.LowMediumSpeed or SpeedPolicy.LowSpeed))
        {
            conditions |= RailInvoiceConditions.SettlementPolicyViolated;
        }

        return conditions;
    }

    /// <summary>Whole satoshis from a BTC amount, exactly (AGENTS.md §2, invariant 5).</summary>
    private static long ToSats(decimal bitcoin)
    {
        var sats = bitcoin * _satsPerBitcoin;
        return decimal.Truncate(sats) == sats && sats > 0
            ? (long)sats
            : throw new InvalidOperationException("BTCPay returned an amount that isn't a positive whole number of satoshis.");
    }

    private async Task<T> CallAsync<T>(Func<BTCPayServerClient, Task<T>> call, string? account, CancellationToken cancellationToken)
    {
        try
        {
            var result = await call(clients.Create()).ConfigureAwait(false);
            health.RecordSuccess(Id);
            return result;
        }
        catch (GreenfieldAPIException ex) when (ex.HttpCode is 401 or 403)
        {
            BtcpayLog.Unauthorized(logger, ex.HttpCode);
            health.RecordFailure(Id, RailFailureKind.Authentication);
            throw new RailUnavailableException(Id, RailFailureKind.Authentication, $"BTCPay refused the API key (HTTP {ex.HttpCode}).");
        }
        catch (GreenfieldAPIException ex) when (ex.HttpCode == 404 && account is not null)
        {
            throw new RailAccountRejectedException(Id, account, $"BTCPay has no store {account}.");
        }
        catch (HttpRequestException ex)
        {
            // Not wrapped: its message can name the host, which is a secret (ADR 0013).
            BtcpayLog.Unreachable(logger, ex.HttpRequestError, (int?)ex.StatusCode);
            health.RecordFailure(Id, RailFailureKind.Transient);
            throw new RailUnavailableException(Id, RailFailureKind.Transient, $"BTCPay is unreachable ({ex.HttpRequestError}).");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            BtcpayLog.TimedOut(logger);
            health.RecordFailure(Id, RailFailureKind.Transient);
            throw new RailUnavailableException(Id, RailFailureKind.Transient, "BTCPay didn't answer within the request timeout.");
        }
    }

    private async Task CallAsync(Func<BTCPayServerClient, Task> call, string? account, CancellationToken cancellationToken) =>
        await CallAsync(
            async client =>
            {
                await call(client).ConfigureAwait(false);
                return true;
            },
            account,
            cancellationToken).ConfigureAwait(false);
}
