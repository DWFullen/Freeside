using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Payments.Btcpay;

/// <summary>
/// BTCPay log messages. None of them include the base URL, which is a secret (ADR 0013), or a
/// BTCPay exception message, which could.
/// </summary>
internal static partial class BtcpayLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "BTCPay is unreachable ({Error}, HTTP {StatusCode}).")]
    public static partial void Unreachable(ILogger logger, HttpRequestError error, int? statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BTCPay didn't answer within the request timeout.")]
    public static partial void TimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "BTCPay refused the API key (HTTP {StatusCode}). The rail's breaker is open.")]
    public static partial void Unauthorized(ILogger logger, int statusCode);

    [LoggerMessage(Level = LogLevel.Critical, Message = "BTCPay store {StoreId} returned an address that isn't a {Network} address. The rail is held off (AGENTS.md invariant 4).")]
    public static partial void WrongNetworkAddress(ILogger logger, string storeId, BitcoinNetwork network);

    [LoggerMessage(Level = LogLevel.Information, Message = "BTCPay network check passed for {StoreCount} store(s) on {Network}.")]
    public static partial void NetworkVerified(ILogger logger, int storeCount, BitcoinNetwork network);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BTCPay network check couldn't finish ({Detail}). The rail stays held off; checking again every {Interval}.")]
    public static partial void NetworkUnverified(ILogger logger, string detail, TimeSpan interval);

    [LoggerMessage(Level = LogLevel.Critical, Message = "BTCPay network check failed: {Detail}. Stopping (AGENTS.md invariant 4).")]
    public static partial void NetworkMismatch(ILogger logger, string detail);
}
