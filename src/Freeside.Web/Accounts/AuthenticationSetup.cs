using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Threading.RateLimiting;
using Freeside.Infrastructure.Accounts;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Accounts;

/// <summary>Cookies, antiforgery and rate limits for sign-in (docs/plans/phase-0.md, PR 7).</summary>
internal static class AuthenticationSetup
{
    public const string RateLimitPolicy = "auth";

    public const string SessionCookie = "__Host-freeside";
    public const string PasskeyCookie = "__Host-freeside-passkey";
    public const string AntiforgeryCookie = "__Host-freeside-af";

    public const string LoginPath = "/account/login";

    public static IServiceCollection AddFreesideAuthentication(this IServiceCollection services)
    {
        // Only the two cookies we use: the session, and the short-lived one that carries a passkey
        // ceremony's challenge between its two requests. __Host- cookies are Secure, host-only, Path=/.
        services.TryAddSingleton<PasskeyStepUp>();
        services.AddHttpContextAccessor();
        services.TryAddScoped<AuthenticatorPrompt>();
        var authentication = services.AddAuthentication(IdentityConstants.ApplicationScheme);
        authentication.AddApplicationCookie().Configure(options =>
        {
            Harden(options.Cookie, SessionCookie);
            options.LoginPath = LoginPath;
            options.LogoutPath = "/account";
            options.AccessDeniedPath = LoginPath;
            options.ReturnUrlParameter = "returnUrl";
        });
        authentication.AddTwoFactorUserIdCookie().Configure(options => Harden(options.Cookie, PasskeyCookie));
        services.AddAuthorization();

        services.AddAntiforgery(options => Harden(options.Cookie, AntiforgeryCookie));

        // Per client IP, on sign-in POSTs only (pages are free to view). In memory per instance.
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(RateLimitPolicy, context =>
            {
                if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                {
                    return RateLimitPartition.GetNoLimiter("read");
                }

                var settings = context.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value.RateLimit;
                return RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = settings.PermitLimit,
                        Window = settings.Window,
                        QueueLimit = 0,
                    });
            });
        });

        return services;
    }

    private static void Harden(CookieBuilder cookie, string name)
    {
        cookie.Name = name;
        cookie.Path = "/";
        cookie.Domain = null;
        cookie.SecurePolicy = CookieSecurePolicy.Always;
        cookie.HttpOnly = true;
        cookie.SameSite = SameSiteMode.Lax;
    }
}
