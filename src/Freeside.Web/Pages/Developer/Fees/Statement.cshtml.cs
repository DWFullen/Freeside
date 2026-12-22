using System.Globalization;
using System.Text;
using Freeside.Core.Fees;
using Freeside.Infrastructure;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Fees;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Web.Pages.Developer.Fees;

/// <summary>
/// A monthly fee statement (#115): opening and closing balance and every fee-account row in
/// between, from the ledger. <c>?format=csv</c> downloads the same rows.
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class StatementModel(UserManager<FreesideUser> users, FreesideDbContext db, FeeAccounts accounts) : PageModel
{
    public FeeStatement Statement { get; private set; } = null!;

    public DateOnly Previous => Statement.Month.AddMonths(-1);

    public DateOnly? Next { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? month, string? format)
    {
        if (await users.GetUserAsync(User) is not { } user)
        {
            return Challenge();
        }

        var developerId = await db.Developers.AsNoTracking().Where(d => d.AccountId == user.Id).Select(d => (Guid?)d.Id).SingleOrDefaultAsync(HttpContext.RequestAborted);
        if (developerId is null)
        {
            return NotFound();
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var thisMonth = new DateOnly(today.Year, today.Month, 1);
        var chosen = thisMonth;
        if (month is not null)
        {
            if (!DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out chosen) || chosen > thisMonth)
            {
                return NotFound();
            }
        }

        Statement = await accounts.StatementAsync(developerId.Value, chosen, HttpContext.RequestAborted);
        Next = chosen < thisMonth ? chosen.AddMonths(1) : null;
        if (format == "csv")
        {
            return File(Encoding.UTF8.GetBytes(Csv(Statement)), "text/csv", $"freeside-fees-{chosen:yyyy-MM}.csv");
        }

        return Page();
    }

    public static string Label(string entryType) => entryType switch
    {
        FeeEntries.Accrued => "Fee on a sale",
        FeeEntries.CreditedBack => "Fee credited back (refund)",
        FeeEntries.Reserved => "Fee held at checkout",
        FeeEntries.ReservationReleased => "Hold released",
        FeeEntries.ListingCredited => "Listing fee credited",
        FeeEntries.PoolToppedUp => "Prepaid top-up",
        FeeEntries.DebitInitiated => "Bank debit started",
        FeeEntries.DebitSettled => "Bank debit settled",
        FeeEntries.DebitReturned => "Bank debit returned",
        FeeEntries.PoolRefunded => "Prepaid balance refunded",
        _ => entryType,
    };

    public static string Usd(long cents) => (cents < 0 ? "-$" : "$") + (Math.Abs(cents) / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    private static string Csv(FeeStatement statement)
    {
        var csv = new StringBuilder();
        csv.AppendLine("date,type,amount_usd,balance_effect_usd,reference");
        csv.AppendLine(CultureInfo.InvariantCulture, $"{statement.Month:yyyy-MM-dd},opening_balance,,{Usd(statement.OpeningBalanceMinor)},");
        foreach (var line in statement.Lines)
        {
            csv.AppendLine(CultureInfo.InvariantCulture, $"{line.At.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ},{line.EntryType},{Usd(line.AmountMinor)},{Usd(line.BalanceEffectMinor)},{line.Reference}");
        }

        csv.AppendLine(CultureInfo.InvariantCulture, $"{statement.Month.AddMonths(1):yyyy-MM-dd},closing_balance,,{Usd(statement.ClosingBalanceMinor)},");
        return csv.ToString();
    }
}
