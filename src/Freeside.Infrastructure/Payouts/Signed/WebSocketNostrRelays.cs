using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>
/// NIP-01 over WebSockets to the configured relays (payments.md §6.2): <c>["EVENT", e]</c> and its
/// <c>["OK", id, true|false, msg]</c>; <c>["REQ", sub, filter]</c> until <c>EOSE</c>. Relays are
/// independent: one that's down or slow costs at most <see cref="SignedPayoutOptions.RelayTimeout"/>.
/// </summary>
internal sealed partial class WebSocketNostrRelays(IOptionsMonitor<SignedPayoutOptions> options, ILogger<WebSocketNostrRelays> logger) : INostrRelays
{
    private const int _maxMessageBytes = 256 * 1024;
    private const int _maxEvents = 1_000;

    public async Task<int> PublishAsync(NostrEvent commitment, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commitment);
        var message = $"[\"EVENT\",{commitment.ToJson()}]";
        var results = await Task.WhenAll(options.CurrentValue.Relays.Select(relay => PublishOneAsync(new Uri(relay), message, commitment.Id, cancellationToken))).ConfigureAwait(false);
        return results.Count(ok => ok);
    }

    public async Task<IReadOnlyList<NostrEvent>> QueryAsync(string author, int kind, CancellationToken cancellationToken = default)
    {
        var subscription = Guid.NewGuid().ToString("N")[..16];
        var request = JsonSerializer.Serialize(new object[] { "REQ", subscription, new Dictionary<string, object> { ["authors"] = new[] { author }, ["kinds"] = new[] { kind } } });
        var results = await Task.WhenAll(options.CurrentValue.Relays.Select(relay => QueryOneAsync(new Uri(relay), request, subscription, cancellationToken))).ConfigureAwait(false);
        return [.. results.SelectMany(r => r).GroupBy(e => e.Id, StringComparer.Ordinal).Select(g => g.First())];
    }

    private async Task<bool> PublishOneAsync(Uri relay, string message, string id, CancellationToken cancellationToken)
    {
        try
        {
            return await WithSocketAsync(relay, async (socket, ct) =>
            {
                await SendAsync(socket, message, ct).ConfigureAwait(false);
                while (await ReceiveAsync(socket, ct).ConfigureAwait(false) is { } reply)
                {
                    using var document = JsonDocument.Parse(reply);
                    var root = document.RootElement;
                    if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() >= 3 && root[0].GetString() == "OK" && root[1].GetString() == id)
                    {
                        return root[2].ValueKind == JsonValueKind.True;
                    }
                }

                return false;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRelayFailure(ex, cancellationToken))
        {
            LogRelayFailed(logger, relay.Host, ex.GetType().Name);
            return false;
        }
    }

    private async Task<IReadOnlyList<NostrEvent>> QueryOneAsync(Uri relay, string request, string subscription, CancellationToken cancellationToken)
    {
        try
        {
            return await WithSocketAsync(relay, async (socket, ct) =>
            {
                await SendAsync(socket, request, ct).ConfigureAwait(false);
                var events = new List<NostrEvent>();
                while (events.Count < _maxEvents && await ReceiveAsync(socket, ct).ConfigureAwait(false) is { } reply)
                {
                    using var document = JsonDocument.Parse(reply);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 2 || root[1].GetString() != subscription)
                    {
                        continue;
                    }

                    var type = root[0].GetString();
                    if (type == "EOSE" || type == "CLOSED")
                    {
                        break;
                    }

                    if (type == "EVENT" && root.GetArrayLength() >= 3)
                    {
                        try
                        {
                            events.Add(NostrEvent.From(root[2]));
                        }
                        catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException)
                        {
                            // A malformed event from a relay is ignored, like an invalid one (§6.3).
                        }
                    }
                }

                await SendAsync(socket, JsonSerializer.Serialize(new[] { "CLOSE", subscription }), ct).ConfigureAwait(false);
                return (IReadOnlyList<NostrEvent>)events;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRelayFailure(ex, cancellationToken))
        {
            LogRelayFailed(logger, relay.Host, ex.GetType().Name);
            return [];
        }
    }

    private async Task<T> WithSocketAsync<T>(Uri relay, Func<ClientWebSocket, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.CurrentValue.RelayTimeout);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("User-Agent", "nostr-client/1.0");
        await socket.ConnectAsync(relay, timeout.Token).ConfigureAwait(false);
        var result = await work(socket, timeout.Token).ConfigureAwait(false);
        if (socket.State == WebSocketState.Open)
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
        }

        return result;
    }

    private static Task SendAsync(ClientWebSocket socket, string message, CancellationToken cancellationToken) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

    private static async Task<string?> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            if (message.Length + result.Count > _maxMessageBytes)
            {
                throw new InvalidDataException("A relay message is too large.");
            }

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(message.ToArray());
            }
        }
    }

    private static bool IsRelayFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is WebSocketException or JsonException or InvalidDataException or HttpRequestException or IOException or InvalidOperationException
        || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nostr relay {Relay} failed ({Error}).")]
    private static partial void LogRelayFailed(ILogger logger, string relay, string error);
}
