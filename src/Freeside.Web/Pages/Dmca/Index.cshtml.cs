using Freeside.Infrastructure.Dmca;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Dmca;

/// <summary>The public DMCA takedown process and notice form (#128). No account needed.</summary>
[EnableRateLimiting(Accounts.AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(DmcaNotices notices) : PageModel
{
    [BindProperty]
    public NoticeForm Notice { get; set; } = new();

    public string? Error { get; private set; }

    public bool Sent { get; private set; }

    public void OnGet()
    {
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var (developer, title) = ParseStorePage(Notice.StorePage);
        try
        {
            await notices.SubmitAsync(
                new DmcaNoticeInput(title, developer, Notice.Name ?? "", Notice.Email ?? "", Notice.Contact ?? "", Notice.Work ?? "", Notice.Material ?? "", Notice.GoodFaith, Notice.Accurate, Notice.Signature ?? ""),
                HttpContext.RequestAborted);
            Sent = true;
            Notice = new();
        }
        catch (DmcaRefusedException ex)
        {
            Error = ex.Message;
            Response.StatusCode = StatusCodes.Status400BadRequest;
        }

        return Page();
    }

    /// <summary>A store page address, /{developer}/{title}, with or without the host.</summary>
    public static (string Developer, string Title) ParseStorePage(string? value)
    {
        var path = (value ?? "").Trim();
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri))
        {
            path = uri.AbsolutePath;
        }

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? (parts[0], parts[1]) : ("", "");
    }

    public sealed class NoticeForm
    {
        public string? StorePage { get; set; }

        public string? Name { get; set; }

        public string? Email { get; set; }

        public string? Contact { get; set; }

        public string? Work { get; set; }

        public string? Material { get; set; }

        public bool GoodFaith { get; set; }

        public bool Accurate { get; set; }

        public string? Signature { get; set; }
    }
}
