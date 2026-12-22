using Freeside.Core.Catalog;
using Freeside.Core.Uploads;
using Freeside.Infrastructure;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Payouts.Signed;
using Freeside.Infrastructure.Uploads;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Pages.Developer.Builds;

/// <summary>
/// Build uploads (#104): the page's script sends the file in blocks straight to quarantine with a
/// write-only grant, and can resume an interrupted upload by asking which blocks arrived. The JSON
/// handlers need the antiforgery token in the <c>RequestVerificationToken</c> header.
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(UserManager<FreesideUser> users, FreesideDbContext db, BuildUploads uploads, Infrastructure.Catalog.BuildRetention retention, IOptions<UploadOptions> options) : PageModel
{
    public IReadOnlyList<(Guid Id, string Name)> Titles { get; private set; } = [];

    public IReadOnlyList<BuildUpload> Recent { get; private set; } = [];

    public bool Enabled => uploads.Enabled;

    public IReadOnlyList<Infrastructure.Catalog.PublishedBuild> Published { get; private set; } = [];

    public string? Error { get; private set; }

    /// <summary>Withdraws a build nobody downloaded that isn't current (#103). Undo within 30 days.</summary>
    public Task<IActionResult> OnPostWithdrawAsync(Guid build) =>
        RetentionAsync((developerId, account) => retention.WithdrawAsync(developerId, build, "account:" + account.ToString("D"), null, HttpContext.RequestAborted));

    public Task<IActionResult> OnPostRestoreAsync(Guid build) =>
        RetentionAsync((developerId, account) => retention.RestoreAsync(developerId, build, "account:" + account.ToString("D"), HttpContext.RequestAborted));

    private async Task<IActionResult> RetentionAsync(Func<Guid, Guid, Task> action)
    {
        if (await DeveloperIdAsync() is not { } developerId || !Guid.TryParse(users.GetUserId(User), out var account))
        {
            return NotFound();
        }

        try
        {
            await action(developerId, account);
        }
        catch (Infrastructure.Catalog.BuildRetentionRefusedException ex)
        {
            Error = ex.Message;
            return await OnGetAsync();
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (await DeveloperIdAsync() is not { } developerId)
        {
            return NotFound();
        }

        Published = await retention.ForDeveloperAsync(developerId, HttpContext.RequestAborted);

        var origin = options.Value.QuarantineOrigin;
        Response.Headers.ContentSecurityPolicy = Security.SecurityHeaders.ContentSecurityPolicyAllowingConnectTo(origin);
        Titles = [.. (await db.Titles.AsNoTracking().Where(t => t.DeveloperId == developerId).OrderBy(t => t.Name)
            .Select(t => new { t.Id, t.Name }).ToListAsync(HttpContext.RequestAborted)).Select(t => (t.Id, t.Name))];
        Recent = await db.BuildUploads.AsNoTracking().Where(u => u.DeveloperId == developerId)
            .OrderByDescending(u => u.CreatedAt).Take(20).ToListAsync(HttpContext.RequestAborted);
        return Page();
    }

    public Task<IActionResult> OnPostStartAsync([FromBody] StartRequest? request) =>
        JsonAsync(account =>
            request is null || !Enum.TryParse<BuildOs>(request.Os, ignoreCase: false, out var os) || !Enum.IsDefined(os)
                ? throw new UploadRefusedException("Choose a title, an operating system, a version and a file.")
                : uploads.StartAsync(account, request.TitleId, os, request.Version ?? "", request.FileName ?? "", request.Size, HttpContext.RequestAborted));

    public Task<IActionResult> OnGetStatusAsync(Guid id) =>
        JsonAsync(account => uploads.StatusAsync(account, id, HttpContext.RequestAborted));

    public Task<IActionResult> OnPostCompleteAsync(Guid id) =>
        JsonAsync(account => uploads.CompleteAsync(account, id, HttpContext.RequestAborted));

    /// <summary>The unsigned manifest for the developer's Nostr signer (#107).</summary>
    public async Task<IActionResult> OnGetManifestTemplateAsync(Guid id)
    {
        if (users.GetUserId(User) is not { } user || !Guid.TryParse(user, out var account))
        {
            return Unauthorized();
        }

        try
        {
            var template = await uploads.ManifestTemplateAsync(account, id, HttpContext.RequestAborted);
            return new JsonResult(new { kind = template.Kind, created_at = template.CreatedAt, tags = template.Tags, content = template.Content });
        }
        catch (UploadRefusedException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>The signed manifest event, as JSON in the request body (#107).</summary>
    public async Task<IActionResult> OnPostManifestAsync(Guid id)
    {
        var buffer = new char[NostrEvent.MaxJsonLength + 1];
        using var reader = new StreamReader(Request.Body);
        var length = await reader.ReadBlockAsync(buffer, HttpContext.RequestAborted);
        if (length > NostrEvent.MaxJsonLength)
        {
            return BadRequest(new { error = "That event is too large." });
        }

        var json = new string(buffer, 0, length);
        return await JsonAsync(account => uploads.SubmitManifestAsync(account, id, json, HttpContext.RequestAborted));
    }

    private async Task<IActionResult> JsonAsync(Func<Guid, Task<UploadStatus>> action)
    {
        if (users.GetUserId(User) is not { } id || !Guid.TryParse(id, out var account))
        {
            return Unauthorized();
        }

        try
        {
            var status = await action(account);
            return new JsonResult(new
            {
                id = status.Id,
                state = status.State.ToString(),
                rejectReason = status.RejectReason,
                size = status.Size,
                blockSize = status.BlockSize,
                blockCount = status.BlockCount,
                uploadedBlocks = status.UploadedBlocks,
                url = status.Target?.BlobUrl.ToString(),
                expiresAt = status.Target?.ExpiresAt,
            });
        }
        catch (UploadRefusedException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    private async Task<Guid?> DeveloperIdAsync()
    {
        if (users.GetUserId(User) is not { } id || !Guid.TryParse(id, out var account))
        {
            return null;
        }

        return await db.Developers.AsNoTracking().Where(d => d.AccountId == account).Select(d => (Guid?)d.Id).SingleOrDefaultAsync(HttpContext.RequestAborted);
    }

    public sealed record StartRequest(Guid TitleId, string? Os, string? Version, string? FileName, long Size);
}
