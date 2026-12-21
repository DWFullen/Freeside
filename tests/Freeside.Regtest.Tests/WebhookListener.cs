using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Freeside.Regtest.Tests;

/// <summary>
/// Records the raw webhooks BTCPay sends. Listens on every interface, because BTCPay's container
/// reaches the docker host through <c>host.docker.internal</c> (compose.yml, extra_hosts).
/// </summary>
internal sealed class WebhookListener : IAsyncDisposable
{
    private readonly WebApplication _app;

    private WebhookListener(WebApplication app, int port)
    {
        _app = app;
        Port = port;
    }

    public int Port { get; }

    public ConcurrentQueue<CapturedWebhook> Received { get; } = new();

    /// <summary>The URL BTCPay's container uses to reach this listener.</summary>
    public string UrlForBtcpay(string path) => $"http://host.docker.internal:{Port}/{path}";

    public static async Task<WebhookListener> StartAsync()
    {
        var port = FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Any, port));
        var app = builder.Build();
        var listener = new WebhookListener(app, port);
        app.MapPost("/{**path}", async (HttpRequest request) =>
        {
            using var body = new MemoryStream();
            await request.Body.CopyToAsync(body);
            listener.Received.Enqueue(new CapturedWebhook(request.Headers["BTCPay-Sig"].ToString(), body.ToArray()));
            return Results.Ok();
        });
        await app.StartAsync();
        return listener;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    public static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Any, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }
}

internal sealed record CapturedWebhook(string Signature, byte[] Body);
