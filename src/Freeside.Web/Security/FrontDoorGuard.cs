using System.Security.Cryptography;
using System.Text;

namespace Freeside.Web.Security;

/// <summary>
/// Requests must come through this deployment's own Front Door profile (Phase 0 R6). Front Door
/// stamps <c>X-Azure-FDID</c> with its profile ID; any other Front Door, or a client calling the
/// origin directly, doesn't carry it. In dev the origin is public, so this is the check that keeps
/// traffic on the WAF. It also makes <c>X-Forwarded-For</c> safe to trust: only Front Door and the
/// ingress can have set it.
/// </summary>
internal static class FrontDoorGuard
{
    public const string HeaderName = "X-Azure-FDID";

    /// <summary>Container Apps' probes reach the container directly, without Front Door.</summary>
    public const string HealthPath = "/healthz";

    public static bool IsAllowed(HttpContext context, string frontDoorId)
    {
        if (context.Request.Path.Equals(HealthPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var values = context.Request.Headers[HeaderName];
        if (values.Count != 1 || values[0] is not { Length: > 0 } presented)
        {
            return false;
        }

        // The ID isn't a credential, but there is no reason to leak it through timing either.
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(presented.Trim().ToUpperInvariant()),
            Encoding.UTF8.GetBytes(frontDoorId.Trim().ToUpperInvariant()));
    }
}
