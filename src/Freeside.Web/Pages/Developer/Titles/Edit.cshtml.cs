using System.Globalization;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Developer.Titles;

/// <summary>
/// One title's management page (#68): store page, price, classification, changelogs per version,
/// and listing. Only the owning developer gets anything but a 404.
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class EditModel(UserManager<FreesideUser> users, TitleManagement titles) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public Guid Id { get; set; }

    [BindProperty]
    public StorePageForm Store { get; set; } = new();

    /// <summary>The developer's ownership attestation for listing (#78).</summary>
    [BindProperty]
    public bool OwnershipAttested { get; set; }

    [BindProperty]
    public PriceForm PriceInput { get; set; } = new();

    [BindProperty]
    public ContentClassification Classification { get; set; }

    [BindProperty]
    public string? Version { get; set; }

    [BindProperty]
    public string? Changelog { get; set; }

    public ManagedTitle? Managed { get; private set; }

    public string? Error { get; private set; }

    public string? Saved { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? saved = null)
    {
        if (!await LoadAsync(fillForms: true))
        {
            return NotFound();
        }

        Saved = saved;
        return Page();
    }

    public Task<IActionResult> OnPostStorePageAsync() =>
        ActAsync("Store page saved.", async () =>
        {
            await titles.UpdateStorePageAsync(Account(), Id, Store.Name ?? "", Store.Summary, Store.Description, Store.SystemRequirements, Store.Descriptors, HttpContext.RequestAborted);
            await titles.SetTagsAsync(Account(), Id, Store.Tags, HttpContext.RequestAborted);
        });

    public Task<IActionResult> OnPostPriceAsync() =>
        ActAsync("Price saved.", () => titles.SetPriceAsync(Account(), Id, PriceInput.ToPrice(), HttpContext.RequestAborted));

    public Task<IActionResult> OnPostClassifyAsync() =>
        ActAsync("Classification saved.", () => titles.ClassifyAsync(Account(), Id, Classification, HttpContext.RequestAborted));

    public Task<IActionResult> OnPostListAsync() =>
        ActAsync("Listing updated.", () => titles.ListAsync(Account(), Id, HttpContext.TraceIdentifier, OwnershipAttested, HttpContext.RequestAborted));

    public Task<IActionResult> OnPostDelistAsync() =>
        ActAsync("Delisted. Owners keep their copies.", () => titles.DelistAsync(Account(), Id, HttpContext.RequestAborted));

    public Task<IActionResult> OnPostChangelogAsync() =>
        ActAsync("Changelog saved.", () => titles.SetChangelogAsync(Account(), Id, Version ?? "", Changelog ?? "", HttpContext.RequestAborted));

    private async Task<IActionResult> ActAsync(string done, Func<Task> action)
    {
        try
        {
            await action();
            return RedirectToPage(new { id = Id, saved = done });
        }
        catch (TitleNotFoundException)
        {
            return NotFound();
        }
        catch (TitleEditRefusedException ex)
        {
            Error = ex.Message;
        }
        catch (FormatException ex)
        {
            Error = ex.Message;
        }

        return await LoadAsync(fillForms: false) ? Page() : NotFound();
    }

    private async Task<bool> LoadAsync(bool fillForms)
    {
        try
        {
            Managed = await titles.GetAsync(Account(), Id, HttpContext.RequestAborted);
        }
        catch (TitleNotFoundException)
        {
            return false;
        }

        if (fillForms)
        {
            var title = Managed.Title;
            Store = new StorePageForm
            {
                Name = title.Name,
                Summary = title.Summary,
                Description = title.Description,
                SystemRequirements = title.SystemRequirements,
                Descriptors = string.Join(", ", title.ContentDescriptors),
                Tags = string.Join(", ", title.Tags),
            };
            PriceInput = PriceForm.From(title.Price);
            Classification = title.Classification;
        }

        return true;
    }

    private Guid Account() => Guid.TryParse(users.GetUserId(User), out var id) ? id : Guid.Empty;

    public sealed class StorePageForm
    {
        public string? Name { get; set; }

        public string? Summary { get; set; }

        public string? Description { get; set; }

        public string? SystemRequirements { get; set; }

        public string? Descriptors { get; set; }

        public string? Tags { get; set; }
    }

    /// <summary>The price as typed: dollars with up to two decimals, or whole sats. Parsed as decimal, never binary floating point.</summary>
    public sealed class PriceForm
    {
        public PriceKind Kind { get; set; } = PriceKind.Fixed;

        public PriceUnit Unit { get; set; } = PriceUnit.UsdCents;

        public string? Amount { get; set; }

        public string? Suggested { get; set; }

        public static PriceForm From(TitlePrice? price) => price is null
            ? new PriceForm()
            : new PriceForm
            {
                Kind = price.Kind,
                Unit = price.Unit ?? PriceUnit.UsdCents,
                Amount = Show(price.Amount),
                Suggested = Show(price.Suggested),
            };

        public TitlePrice ToPrice()
        {
            try
            {
                return Kind switch
                {
                    PriceKind.Free => TitlePrice.Free,
                    PriceKind.Fixed => TitlePrice.Fixed(Parse(Amount, "price")),
                    PriceKind.PayWhatYouWant => TitlePrice.PayWhatYouWant(Parse(Amount, "minimum"), Parse(Suggested, "suggested price")),
                    _ => throw new FormatException("Choose a pricing mode."),
                };
            }
            catch (ArgumentException ex)
            {
                throw new FormatException(ex.Message, ex);
            }
        }

        private PriceAmount Parse(string? text, string what)
        {
            var value = (text ?? "").Trim().TrimStart('$');
            if (Unit == PriceUnit.Sats)
            {
                return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sats) && sats > 0
                    ? PriceAmount.InSats(sats)
                    : throw new FormatException($"Enter the {what} as a whole number of sats.");
            }

            if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var dollars)
                || dollars.Scale > 2 || dollars <= 0 || dollars > 1_000_000m)
            {
                throw new FormatException($"Enter the {what} in dollars, like 9.99.");
            }

            return PriceAmount.Usd(decimal.ToInt64(dollars * 100m));
        }

        private static string? Show(PriceAmount? amount) => amount switch
        {
            null => null,
            { Unit: PriceUnit.Sats } a => a.Value.ToString(CultureInfo.InvariantCulture),
            { } a => (a.Value / 100m).ToString("0.00", CultureInfo.InvariantCulture),
        };
    }
}
