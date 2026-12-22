using System.Collections.Frozen;

namespace Freeside.Infrastructure.Onboarding;

/// <summary>
/// Email-domain checks for developer applications (#75; project.md §5). A disposable address, or
/// a company address that doesn't match the verified site, sends the application to review.
/// Addresses at large free mail providers aren't compared with the site: they can't match one.
/// </summary>
public static class EmailDomains
{
    // Well-known throwaway services. Operators can add more with Onboarding:DisposableEmailDomains.
    private static readonly FrozenSet<string> _disposable = new[]
    {
        "10minutemail.com", "33mail.com", "dispostable.com", "emailondeck.com", "fakeinbox.com",
        "getnada.com", "guerrillamail.com", "guerrillamail.net", "guerrillamailblock.com", "maildrop.cc",
        "mailinator.com", "mailnesia.com", "mintemail.com", "mohmal.com", "mytemp.email", "sharklasers.com",
        "spamgourmet.com", "temp-mail.org", "tempail.com", "tempmail.dev", "tempr.email", "throwawaymail.com",
        "trashmail.com", "yopmail.com", "yopmail.net", "burnermail.io", "discard.email", "inboxkitten.com",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> _freeMail = new[]
    {
        "aol.com", "fastmail.com", "gmail.com", "gmx.com", "googlemail.com", "hey.com", "hotmail.com",
        "icloud.com", "live.com", "mail.com", "me.com", "msn.com", "outlook.com", "pm.me", "proton.me",
        "protonmail.com", "tutanota.com", "tuta.io", "yahoo.com", "zoho.com",
    }.ToFrozenSet(StringComparer.Ordinal);

    public static string? DomainOf(string? email)
    {
        var at = email?.LastIndexOf('@') ?? -1;
        return at > 0 ? email![(at + 1)..].Trim().ToLowerInvariant() : null;
    }

    public static bool IsDisposable(string domain, IEnumerable<string> extra) =>
        Matches(domain, _disposable) || extra.Any(d => Matches(domain, [d.Trim().ToLowerInvariant()]));

    /// <summary>True when a non-free-mail address's domain isn't the site or a parent or child of it.</summary>
    public static bool MismatchesSite(string emailDomain, string site)
    {
        if (_freeMail.Contains(emailDomain))
        {
            return false;
        }

        return !(emailDomain == site
            || site.EndsWith("." + emailDomain, StringComparison.Ordinal)
            || emailDomain.EndsWith("." + site, StringComparison.Ordinal));
    }

    private static bool Matches(string domain, IEnumerable<string> list) =>
        list.Any(d => domain == d || domain.EndsWith("." + d, StringComparison.Ordinal));
}
