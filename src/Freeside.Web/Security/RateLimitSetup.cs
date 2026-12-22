using System.Threading.RateLimiting;
using Freeside.Infrastructure.Observability;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Security;

/// <summary><c>RateLimits:Checkout</c>: checkouts and free claims started per client IP (#99).</summary>
public sealed class CheckoutRateLimitOptions
{
    public const string Section = "RateLimits:Checkout";

    public int PermitLimit { get; set; } = 10;

    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// Rate limits beyond sign-in (#99; AGENTS.md §4.9, §7.3). Starting a checkout makes an invoice
/// and a fresh address, so it is limited per client IP; signed-in buyers are also limited per
/// account in <c>CheckoutService</c>. Every rejection is counted in
/// <see cref="RateLimitMetrics"/> with the policy's name.
/// Put <see cref="EnableRateLimitingAttribute"/> on the page model: Razor Pages ignores it on
/// handler methods.
/// </summary>
internal static class RateLimitSetup
{
    public const string CheckoutPolicy = "checkout";

    public static IServiceCollection AddFreesideRateLimits(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CheckoutRateLimitOptions>()
            .Bind(configuration.GetSection(CheckoutRateLimitOptions.Section))
            .Validate(o => o.PermitLimit >= 1 && o.Window > TimeSpan.Zero, "RateLimits:Checkout needs PermitLimit >= 1 and a positive Window.")
            .ValidateOnStart();
        services.Configure<RateLimiterOptions>(options =>
        {
            options.AddPolicy(CheckoutPolicy, context =>
            {
                if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                {
                    return RateLimitPartition.GetNoLimiter("read");
                }

                var settings = context.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<CheckoutRateLimitOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = settings.PermitLimit, Window = settings.Window, QueueLimit = 0 });
            });
            options.OnRejected = (context, _) =>
            {
                var policy = context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName ?? "global";
                RateLimitMetrics.Rejected(policy);
                return ValueTask.CompletedTask;
            };
        });
        return services;
    }
}
