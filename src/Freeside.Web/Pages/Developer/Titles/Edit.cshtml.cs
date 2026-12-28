using System.Globalization;
using Freeside.Core.Catalog;
using Freeside.Core.Media;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Freeside.Infrastructure.Media;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Developer.Titles;

/// <summary>
/// One title's management page (#68): store page, media (#205), price, classification, changelogs
/// per version, and listing. Only the owning developer gets anything but a 404. Images are posted
/// as an ordinary form, so uploading one needs no script.
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(TitleMedia.MaxSourceBytes + FormOverheadBytes)]
[RequestFormLimits(MultipartBodyLengthLimit = TitleMedia.MaxSourceBytes + FormOverheadBytes)]
public sealed class EditModel(UserManager<FreesideUser> users, TitleManagement titles, TitleMediaUploads media) : PageModel
{
    /// <summary>Room for the other form fields around an image of the largest size accepted.</summary>
    public const long FormOverheadBytes = 64 * 1024;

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

    /// <summary>A new cover or screenshot (#205).</summary>
    [BindProperty]
    public IFormFile? Image { get; set; }

    [BindProperty]
    public MediaKind ImageKind { get; set; } = MediaKind.Screenshot;

    [BindProperty]
    public string? ImageAlt { get; set; }

    [BindProperty]
    public Guid MediaId { get; set; }

    [BindProperty]
    public bool Earlier { get; set; }

    public ManagedTitle? Managed { get; private set; }

    /// <summary>This title's covers and screenshots: published, being checked, and recently rejected.</summary>
    public IReadOnlyList<TitleMedia> Media { get; private set; } = [];

    public bool MediaEnabled => media.Enabled;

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

    public Task<IActionResult> OnPostMediaAsync() =>
        ActAsync("Image uploaded. It appears once the malware scan and re-encoding finish, usually within a few minutes.", async () =>
        {
            if (Image is null)
            {
                throw new MediaRefusedException("Choose an image to upload.");
            }

            if (Image.Length > TitleMedia.MaxSourceBytes)
            {
                throw new MediaRefusedException($"An image can be at most {TitleMedia.MaxSourceBytes / (1024 * 1024)} MB.");
            }

            await using var content = Image.OpenReadStream();
            await media.UploadAsync(Account(), Id, ImageKind, ImageAlt, content, HttpContext.RequestAborted);
        });

    public Task<IActionResult> OnPostRemoveMediaAsync() =>
        ActAsync("Image removed.", () => media.RemoveAsync(Account(), MediaId, HttpContext.RequestAborted));

    public Task<IActionResult> OnPostAltTextAsync() =>
        ActAsync("Alt text saved.", () => media.SetAltTextAsync(Account(), MediaId, ImageAlt, HttpContext.RequestAborted));

    public Task<IActionResult> OnPostMoveMediaAsync() =>
        ActAsync("Screenshot moved.", () => media.MoveAsync(Account(), MediaId, Earlier, HttpContext.RequestAborted));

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
        catch (MediaRefusedException ex)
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

        Media = await media.MineAsync(Account(), Id, HttpContext.RequestAborted);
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
