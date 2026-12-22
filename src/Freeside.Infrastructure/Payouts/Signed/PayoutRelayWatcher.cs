using Freeside.Infrastructure.Payments.Lnurl;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>
/// The platform-side watcher (payments.md §6.3): every few minutes, compares each developer's
/// commitments on the relays with the platform's chain. A valid event the platform doesn't have,
/// above its highest seq or different at the same seq, freezes that developer's checkout: the
/// platform lost data, someone is suppressing a change, or the key signed conflicting configs.
/// Daily, it republishes every chain, because relays may drop old events (§6.2).
/// </summary>
internal sealed partial class PayoutRelayWatcher(
    IServiceScopeFactory scopes,
    INostrRelays relays,
    IOptionsMonitor<SignedPayoutOptions> options,
    TimeProvider time,
    ILogger<PayoutRelayWatcher> logger) : BackgroundService
{
    private DateTimeOffset _lastRepublish = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(options.CurrentValue.WatchEvery, time, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>One pass over every developer. Public to tests through the assembly.</summary>
    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var configs = scope.ServiceProvider.GetRequiredService<PayoutConfigs>();
        var settings = options.CurrentValue;
        var republish = time.GetUtcNow() - _lastRepublish >= settings.RepublishEvery;
        foreach (var (developerId, pubKey) in await configs.WatchedAsync(cancellationToken).ConfigureAwait(false))
        {
            var chain = await configs.ChainAsync(developerId, cancellationToken).ConfigureAwait(false);
            var bySeq = chain.ToDictionary(c => c.Seq, c => c.Event.Id);
            var highest = chain.Count == 0 ? 0 : chain[^1].Seq;
            var subject = developerId.ToString("D");
            foreach (var e in await relays.QueryAsync(pubKey, PayoutCommitment.Kind, cancellationToken).ConfigureAwait(false))
            {
                if (!e.Verify() || e.Tag("developer") != subject || e.Tag("host") != settings.Host
                    || !long.TryParse(e.Tag("seq"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seq))
                {
                    continue;
                }

                string? reason = null;
                if (seq > highest)
                {
                    reason = $"relays have a valid config at seq {seq} that the platform doesn't (event {e.Id})";
                }
                else if (bySeq.TryGetValue(seq, out var ours) && ours != e.Id)
                {
                    reason = $"two valid configs at seq {seq} (events {ours} and {e.Id}): the key signed conflicting configs";
                }

                if (reason is not null)
                {
                    await configs.SetFrozenAsync(developerId, frozen: true, "payout-relay-watcher", reason, cancellationToken).ConfigureAwait(false);
                    break;
                }
            }

            if (republish)
            {
                foreach (var (_, e) in chain)
                {
                    await relays.PublishAsync(e, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (republish)
        {
            _lastRepublish = time.GetUtcNow();
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The payout relay watcher's pass failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

public static class SignedPayoutServiceCollectionExtensions
{
    /// <summary>
    /// Signed payout configs (#87), when <c>Payouts:Signed:Host</c> is set or
    /// <c>Payments:PayoutPlanAdapter</c> is <c>Signed</c>: the NIP-05 resolver, the config service,
    /// the relays chosen by <c>Payouts:Signed:RelayAdapter</c>, and with <c>Signed</c> checkout's
    /// plan source. <paramref name="watch"/> adds the relay watcher (the worker).
    /// </summary>
    public static IServiceCollection AddFreesideSignedPayouts(this IServiceCollection services, IConfiguration configuration, bool watch = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var signedPlans = configuration["Payments:PayoutPlanAdapter"] == Core.Payments.PaymentOptions.SignedPayoutAdapter;
        if (!signedPlans && string.IsNullOrEmpty(configuration[$"{SignedPayoutOptions.SectionName}:Host"]))
        {
            return services;
        }

        services.AddOptions<SignedPayoutOptions>().BindConfiguration(SignedPayoutOptions.SectionName).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SignedPayoutOptions>, SignedPayoutOptionsValidator>());
        services.AddHttpClient(Nip05Resolver.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                // NIP-05 forbids redirects; the resolver treats one as a wrong answer.
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectCallback = OutboundAddressGuard.Connect(() => false),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers();
        services.TryAddSingleton<Nip05Resolver>();
        services.TryAddScoped<PayoutConfigs>();
        services.TryAddScoped<PayoutSetup>();
        if (watch)
        {
            // The worker sends the payout-change notices (#86).
            services.TryAddEnumerable(ServiceDescriptor.Scoped<Core.Messaging.IOutboxHandler, PayoutChangeEmailHandler>());
        }

        switch (configuration[$"{SignedPayoutOptions.SectionName}:RelayAdapter"])
        {
            case SignedPayoutOptions.FakeRelays:
                Core.Fakes.FakeServiceCollectionExtensions.AddFake<INostrRelays, FakeNostrRelays>(services);
                services.AddSingleton(provider => (FakeNostrRelays)provider.GetRequiredService<INostrRelays>());
                break;
            case SignedPayoutOptions.WebSocketRelays:
                services.TryAddSingleton<INostrRelays, WebSocketNostrRelays>();
                break;
        }

        if (signedPlans)
        {
            services.AddSingleton<Core.Payments.IPayoutPlanSource, SignedPayoutPlans>();
        }

        if (watch && configuration[$"{SignedPayoutOptions.SectionName}:RelayAdapter"] is { Length: > 0 })
        {
            services.AddHostedService<PayoutRelayWatcher>();
        }

        return services;
    }
}
