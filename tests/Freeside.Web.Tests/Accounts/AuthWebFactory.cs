using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Freeside.Web.Tests.Accounts;

/// <summary>
/// The real web host against <see cref="AuthServices"/>'s database. In memory by default, at
/// https://localhost; with a port, on Kestrel at http://localhost:{port} for the browser tests.
/// </summary>
public sealed class AuthWebFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings;
    private readonly string? _environment;

    public AuthWebFactory(AuthServices stack, Dictionary<string, string?>? settings = null, string? environment = null, int? kestrelPort = null)
    {
        ArgumentNullException.ThrowIfNull(stack);
        _environment = environment;
        Origin = kestrelPort is { } port ? new Uri($"http://localhost:{port}") : new Uri("https://localhost");
        _settings = new Dictionary<string, string?>
        {
            ["Bitcoin:Network"] = "regtest",
            ["Database:ConnectionString"] = stack.AppConnectionString,
            ["Database:Authentication"] = "Password",
            ["Auth:PublicOrigin"] = Origin.GetLeftPart(UriPartial.Authority),
            ["Auth:Passkeys:ServerDomain"] = "localhost",
            ["Logging:LogLevel:Default"] = "Warning",
        };
        foreach (var (key, value) in settings ?? [])
        {
            _settings[key] = value;
        }

        ClientOptions.BaseAddress = Origin;
        ClientOptions.AllowAutoRedirect = false;
        if (kestrelPort is { } listen)
        {
            UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, listen));
        }
    }

    public Uri Origin { get; }

    /// <summary>The client address every request appears to come from (the in-memory server sets none).</summary>
    public IPAddress? RemoteAddress { get; init; }

    /// <summary>Replaces the app's clock.</summary>
    public TimeProvider? Clock { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        if (_environment is not null)
        {
            builder.UseEnvironment(_environment);
        }

        // UseSetting makes the values visible while Program registers services (for example the
        // fakes chosen by Payments:*Adapter); the in-memory source keeps them for everything else.
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(_settings));
        if (RemoteAddress is { } address)
        {
            builder.ConfigureServices(services => services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter>(new RemoteAddressFilter(address)));
        }

        if (Clock is { } clock)
        {
            builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton(clock)));
        }
    }
}

internal sealed class RemoteAddressFilter(IPAddress address) : Microsoft.AspNetCore.Hosting.IStartupFilter
{
    public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
    {
        Microsoft.AspNetCore.Builder.UseExtensions.Use(app, (context, call) =>
        {
            context.Connection.RemoteIpAddress = address;
            return call();
        });
        next(app);
    };
}

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
