using System.Security.Cryptography;
using System.Text.Json;
using BTCPayServer.Lightning;
using Freeside.Core.Bitcoin;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Payments.Btcpay;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments.Lnurl;

/// <summary>Checks a Lightning Address can back a developer's sales (#84): LNURL-pay with a LUD-21 verify URL.</summary>
public interface ILightningAddressProbe
{
    /// <summary>Throws <see cref="RailAccountRejectedException"/> when the address can't be used.</summary>
    Task ProbeAsync(string account, CancellationToken cancellationToken = default);
}

/// <summary>
/// The Lightning backup rail (#93, project.md §4.2): a BOLT11 invoice from the developer's
/// Lightning Address (LUD-16, LUD-06), paid straight to their provider, and verified by polling
/// the provider's LUD-21 <c>verify</c> URL. An invoice counts as settled only when the provider
/// returns a preimage whose SHA-256 is the invoice's payment hash; a "settled" without one goes to
/// review (AGENTS.md §2, invariant 15).
/// <list type="bullet">
/// <item>Every check of payments.md §4.4 runs before the invoice is shown: the callback came from
/// the address's own domain, the amount is exact, the description hash is the metadata's, the
/// signature and network are right, and there is a <c>verify</c> URL.</item>
/// <item>A provider's failure rejects that developer's account for a while; it never trips the
/// rail for everyone, since each developer has their own provider (payments.md §8.2).</item>
/// </list>
/// </summary>
internal sealed class LnurlVerifyRail(
    IHttpClientFactory httpClients,
    IServiceScopeFactory scopes,
    IOptionsMonitor<LnurlOptions> options,
    IOptions<BitcoinOptions> bitcoin,
    TimeProvider time,
    ILogger<LnurlVerifyRail> logger) : IPaymentRail, ILightningAddressProbe
{
    public const string HttpClientName = "Freeside.Lnurl";

    public RailId Id => RailId.LnurlVerify;

    public RailLayer Layer => RailLayer.Lightning;

    public async Task<RailInvoice> CreateAsync(PaymentRequestSpec request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var amount = request.Amount.Value;
        var (pr, verify, invoice) = await FetchInvoiceAsync(request.Account, amount, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var paymentHash = invoice.PaymentHash!.ToString();
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FreesideDbContext>();
            db.LnurlInvoices.Add(new LnurlInvoiceRecord
            {
                PaymentHash = paymentHash,
                Account = request.Account,
                Bolt11 = pr,
                VerifyUrl = verify.AbsoluteUri,
                AmountMsat = amount,
                ExpiresAt = invoice.ExpiryDate,
                CreatedAt = now,
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return new RailInvoice(new RailInvoiceRef(Id, request.Account, paymentHash), pr, new MilliSats(amount), invoice.ExpiryDate);
    }

    /// <summary>
    /// The intake check for a Lightning backup (#84): resolves the address and asks for an invoice
    /// at its minimum amount, which must carry a LUD-21 <c>verify</c> URL and pass every check
    /// checkout makes. Nothing is stored; the invoice is never shown to anyone.
    /// </summary>
    public async Task ProbeAsync(string account, CancellationToken cancellationToken = default) =>
        await FetchInvoiceAsync(account, null, cancellationToken).ConfigureAwait(false);

    private async Task<(string Pr, Uri Verify, BOLT11PaymentRequest Invoice)> FetchInvoiceAsync(string account, long? requested, CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        if (!LightningAddress.TryParse(account, settings.AllowLoopback, out var address))
        {
            throw Reject(account, "isn't a Lightning Address");
        }

        var pay = await GetJsonAsync(address!.PayEndpoint(settings.AllowLoopback), account, cancellationToken).ConfigureAwait(false);
        if (Text(pay, "tag") != "payRequest"
            || Text(pay, "callback") is not { } callbackText
            || Text(pay, "metadata") is not { } metadata
            || Long(pay, "minSendable") is not { } min
            || Long(pay, "maxSendable") is not { } max)
        {
            throw Reject(account, "returned no LNURL-pay request");
        }

        var amount = requested ?? min;
        if (amount < min || amount > max)
        {
            throw Reject(account, $"can't receive {amount} msat (accepts {min}–{max})");
        }

        var callback = RequireUrl(callbackText, account, "callback");
        var invoiceResponse = await GetJsonAsync(WithAmount(callback, amount), account, cancellationToken).ConfigureAwait(false);
        if (Text(invoiceResponse, "pr") is not { } pr || Text(invoiceResponse, "verify") is not { } verifyText)
        {
            throw Reject(account, "returned no invoice with a LUD-21 verify URL");
        }

        var verify = RequireUrl(verifyText, account, "verify");
        var invoice = ParseInvoice(pr, account);
        if (invoice.MinimumAmount.MilliSatoshi != amount)
        {
            throw Reject(account, "returned an invoice for a different amount");
        }

        if (!invoice.VerifyDescriptionHash(metadata))
        {
            throw Reject(account, "returned an invoice whose description hash isn't the LNURL metadata's (LUD-06)");
        }

        if (invoice.ExpiryDate <= time.GetUtcNow())
        {
            throw Reject(account, "returned an expired invoice");
        }

        return (pr, verify, invoice);
    }

    public async Task<RailInvoiceSnapshot> GetAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        LnurlInvoiceRecord record;
        using (var scope = scopes.CreateScope())
        {
            record = await scope.ServiceProvider.GetRequiredService<FreesideDbContext>().LnurlInvoices.AsNoTracking()
                .SingleOrDefaultAsync(r => r.PaymentHash == invoice.ExternalId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"No LNURL invoice {invoice.ExternalId}.");
        }

        if (record.Account != invoice.Account)
        {
            throw new InvalidOperationException($"LNURL invoice {invoice.ExternalId} belongs to another account.");
        }

        // Unreachable providers throw (the caller retries); they don't count against the rail.
        var verify = await GetJsonAsync(new Uri(record.VerifyUrl), record.Account, cancellationToken).ConfigureAwait(false);
        var settled = verify.TryGetProperty("settled", out var s) && s.ValueKind == JsonValueKind.True;
        if (Text(verify, "pr") is { } pr && !string.Equals(pr, record.Bolt11, StringComparison.OrdinalIgnoreCase))
        {
            LnurlLog.WrongInvoice(logger, invoice.ExternalId);
            return Unmapped(invoice);
        }

        if (settled)
        {
            if (Text(verify, "preimage") is { } preimage && PreimageMatches(preimage, record.PaymentHash))
            {
                return new RailInvoiceSnapshot(invoice, RailInvoiceState.Settled, RailInvoiceConditions.None);
            }

            // A claim without proof: the provider may be wrong or lying, and the buyer may have paid.
            LnurlLog.SettledWithoutProof(logger, invoice.ExternalId);
            return Unmapped(invoice);
        }

        var state = time.GetUtcNow() > record.ExpiresAt + options.CurrentValue.ExpiryGrace ? RailInvoiceState.Expired : RailInvoiceState.New;
        return new RailInvoiceSnapshot(invoice, state, RailInvoiceConditions.None);
    }

    /// <summary>A Lightning invoice can't be withdrawn once issued. A payment after this is a second payment, which the order flags.</summary>
    public Task CancelAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default) => Task.CompletedTask;

    internal static bool PreimageMatches(string preimageHex, string paymentHashHex)
    {
        if (preimageHex.Length != 64)
        {
            return false;
        }

        byte[] preimage;
        try
        {
            preimage = Convert.FromHexString(preimageHex);
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = Convert.FromHexString(paymentHashHex);
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(preimage), expected);
    }

    private static RailInvoiceSnapshot Unmapped(RailInvoiceRef invoice) =>
        new(invoice, 0, RailInvoiceConditions.None); // PaymentStateMachine sends an unmapped state to review.

    private BOLT11PaymentRequest ParseInvoice(string pr, string account)
    {
        var network = BtcpayNetworks.ToNBitcoin(bitcoin.Value.GetNetwork());
        BOLT11PaymentRequest invoice;
        try
        {
            invoice = BOLT11PaymentRequest.Parse(pr, network);
        }
        catch (FormatException)
        {
            throw Reject(account, $"returned an invoice that isn't a BOLT11 invoice for {bitcoin.Value.GetNetwork()}");
        }

        return invoice.VerifySignature() && invoice.MinimumAmount is not null && invoice.PaymentHash is not null
            ? invoice
            : throw Reject(account, "returned an invoice with a bad signature or no amount");
    }

    private Uri RequireUrl(string text, string account, string what)
    {
        var allowLoopback = options.CurrentValue.AllowLoopback;
        return Uri.TryCreate(text, UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttps || (allowLoopback && url.Scheme == Uri.UriSchemeHttp && url.IsLoopback))
            && string.IsNullOrEmpty(url.UserInfo)
            ? url
            : throw Reject(account, $"returned a {what} URL that isn't https");
    }

    private static Uri WithAmount(Uri callback, long amount)
    {
        var builder = new UriBuilder(callback);
        var query = builder.Query.TrimStart('?');
        builder.Query = (query.Length == 0 ? "" : query + "&") + "amount=" + amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return builder.Uri;
    }

    private async Task<JsonElement> GetJsonAsync(Uri url, string account, CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        var client = httpClients.CreateClient(HttpClientName);
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw Reject(account, $"answered HTTP {(int)response.StatusCode}");
            }

            if (response.Content.Headers.ContentLength > settings.MaxResponseBytes)
            {
                throw Reject(account, "sent too large a response");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[settings.MaxResponseBytes + 1];
            var read = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false)) > 0)
            {
                read += n;
                if (read > settings.MaxResponseBytes)
                {
                    throw Reject(account, "sent too large a response");
                }
            }

            using var document = JsonDocument.Parse(buffer.AsMemory(0, read));
            var root = document.RootElement.Clone();
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw Reject(account, "didn't answer with a JSON object");
            }

            if (Text(root, "status") is "ERROR")
            {
                throw Reject(account, "answered with an LNURL error");
            }

            return root;
        }
        catch (JsonException)
        {
            throw Reject(account, "didn't answer with JSON");
        }
        catch (HttpRequestException ex)
        {
            throw Reject(account, $"is unreachable ({ex.HttpRequestError})");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Reject(account, "didn't answer in time");
        }
    }

    private RailAccountRejectedException Reject(string account, string detail)
    {
        // The provider's own text is never logged or shown: it's outside our control.
        LnurlLog.Rejected(logger, detail);
        return new RailAccountRejectedException(Id, account, $"The developer's Lightning provider {detail}.");
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}

internal static partial class LnurlLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Lightning provider refused or failed: it {Detail}.")]
    public static partial void Rejected(ILogger logger, string detail);

    [LoggerMessage(Level = LogLevel.Critical, Message = "LNURL invoice {PaymentHash}: the provider says settled but gave no preimage matching the payment hash. Sent to review.")]
    public static partial void SettledWithoutProof(ILogger logger, string paymentHash);

    [LoggerMessage(Level = LogLevel.Critical, Message = "LNURL invoice {PaymentHash}: the verify URL describes a different invoice. Sent to review.")]
    public static partial void WrongInvoice(ILogger logger, string paymentHash);
}
