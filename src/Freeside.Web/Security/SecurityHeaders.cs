namespace Freeside.Web.Security;

/// <summary>
/// Response headers for every page (docs/plans/phase-0.md, PR 7; AGENTS.md §4.10, §7.3): a strict
/// CSP with no inline script, no referrer, no framing, no MIME sniffing. HSTS is added by
/// <c>UseHsts</c> outside Development.
/// </summary>
internal static class SecurityHeaders
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; " +
        "connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    /// <summary>
    /// The policy for a page whose forms may redirect to <paramref name="origin"/> as well: browsers
    /// check <c>form-action</c> on the redirect after a submit, too.
    /// </summary>
    public static string ContentSecurityPolicyAllowingFormRedirectTo(Uri? origin) =>
        origin is null
            ? ContentSecurityPolicy
            : ContentSecurityPolicy.Replace("form-action 'self'", $"form-action 'self' {origin.GetLeftPart(UriPartial.Authority)}", StringComparison.Ordinal);

    /// <summary>The policy for a page whose script may also send requests to <paramref name="origin"/>, such as build uploads to quarantine (#104).</summary>
    public static string ContentSecurityPolicyAllowingConnectTo(Uri? origin) =>
        origin is null
            ? ContentSecurityPolicy
            : ContentSecurityPolicy.Replace("connect-src 'self'", $"connect-src 'self' {origin.GetLeftPart(UriPartial.Authority)}", StringComparison.Ordinal);

    public static IServiceCollection AddFreesideSecurityHeaders(this IServiceCollection services) =>
        services.AddHsts(options =>
        {
            options.MaxAge = TimeSpan.FromDays(365);
            options.IncludeSubDomains = true;

            // The default skips localhost; outside Development the header is always sent over HTTPS.
            options.ExcludedHosts.Clear();
        });

    public static IApplicationBuilder UseFreesideSecurityHeaders(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
            headers["Referrer-Policy"] = "no-referrer";
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
            return next(context);
        });
}
