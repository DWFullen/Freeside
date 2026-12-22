using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Onboarding;
using Freeside.Infrastructure.Operations;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Pages.Operations;

/// <summary>
/// The operator console (#80): the human review queue. Only accounts listed in
/// <c>Operators:AccountIds</c> (configuration, never the database) that have a passkey get in;
/// anyone else gets a 404. Every answer needs a fresh passkey step-up and a reason, and goes to
/// the ledger with the operator's identity (AGENTS.md §4.4, invariant 15).
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(
    UserManager<FreesideUser> users,
    SignInManager<FreesideUser> signIn,
    PasskeyStepUp stepUp,
    OperatorReviews reviews,
    Takedowns takedowns,
    QueueRetry retries,
    IOptionsMonitor<OperatorOptions> options) : PageModel
{
    public const string StepUpRequired = "Confirm with your passkey first. Every review answer needs it.";

    [BindProperty]
    public string? CredentialJson { get; set; }

    [BindProperty]
    public ReviewKind Kind { get; set; }

    [BindProperty]
    public string? Key { get; set; }

    [BindProperty]
    public ReviewAction ReviewAction { get; set; }

    [BindProperty]
    public string? Reason { get; set; }

    /// <summary>A title (ID or developer/title) to hold, or a held title's ID to lift.</summary>
    [BindProperty]
    public string? Title { get; set; }

    /// <summary>A build (ID or SHA-256) to block, or a blocked SHA-256 to unblock.</summary>
    [BindProperty]
    public string? Build { get; set; }

    [BindProperty]
    public BlockCode? Code { get; set; }

    /// <summary>The queue of a Dead row to retry (#248).</summary>
    [BindProperty]
    public string? Queue { get; set; }

    [BindProperty]
    public long RowId { get; set; }

    public IReadOnlyList<ReviewItem> Items { get; private set; } = [];

    public IReadOnlyList<DeadRow> Dead { get; private set; } = [];

    public IReadOnlyList<ActiveHold> Holds { get; private set; } = [];

    public IReadOnlyList<ActiveBlock> Blocks { get; private set; } = [];

    public bool SteppedUp { get; private set; }

    public bool HasPasskey { get; private set; }

    public string? Error { get; private set; }

    public string? Message { get; private set; }

    public async Task<IActionResult> OnGetAsync() =>
        await OperatorAsync() is null ? NotFound() : await ShowAsync();

    public async Task<IActionResult> OnPostStepUpOptionsAsync() =>
        await OperatorAsync() is { } user && HasPasskey
            ? Content(await PasskeyStepUp.OptionsAsync(signIn, user), "application/json")
            : NotFound();

    public async Task<IActionResult> OnPostStepUpAsync()
    {
        if (await OperatorAsync() is not { } user || !HasPasskey)
        {
            return NotFound();
        }

        if (await stepUp.CompleteAsync(HttpContext, signIn, users, user, CredentialJson))
        {
            return RedirectToPage();
        }

        Error = "That passkey didn't confirm. Try again.";
        return await ShowAsync();
    }

    public async Task<IActionResult> OnPostResolveAsync()
    {
        if (await OperatorAsync() is not { } user || !HasPasskey)
        {
            return NotFound();
        }

        if (!stepUp.IsFresh(HttpContext, user.Id))
        {
            Error = StepUpRequired;
            return await ShowAsync();
        }

        try
        {
            await reviews.ResolveAsync(Kind, Key ?? "", ReviewAction, OperatorId(user.Id), Reason ?? "", HttpContext.RequestAborted);
            Message = $"{ReviewAction} recorded.";
        }
        catch (Exception ex) when (ex is ReviewRefusedException or ApplicationRefusedException or InvalidOperationException)
        {
            Error = ex.Message;
        }

        return await ShowAsync();
    }

    /// <summary>Takes a title off sale until an operator lifts the hold (#249). Owners keep it (P3).</summary>
    public Task<IActionResult> OnPostHoldAsync() =>
        ActAsync(async id => Message = $"Title {await takedowns.HoldAsync(Title ?? "", id, Reason ?? "", HttpContext.RequestAborted):D} is on hold and off sale.");

    public Task<IActionResult> OnPostLiftAsync() =>
        ActAsync(async id =>
        {
            if (!Guid.TryParse(Title, out var titleId))
            {
                throw new TakedownRefusedException("Pick a held title from the list.");
            }

            await takedowns.LiftHoldAsync(titleId, id, Reason ?? "", HttpContext.RequestAborted);
            Message = "Hold lifted. The developer can list the title again.";
        });

    /// <summary>Blocks a build's bytes as confirmed malware (ADR 0016): the one exception to P3.</summary>
    public Task<IActionResult> OnPostBlockAsync() =>
        ActAsync(async id =>
        {
            if (Code is not { } code)
            {
                throw new TakedownRefusedException("Choose why: a confirmed scan hit or a confirmed report. Nothing else allows a block.");
            }

            var sha = await takedowns.BlockAsync(Build ?? "", code, id, Reason ?? "", HttpContext.RequestAborted);
            Message = $"Blocked sha256 {sha}. Owners are being emailed, and the title is on hold.";
        });

    public Task<IActionResult> OnPostUnblockAsync() =>
        ActAsync(async id =>
        {
            await takedowns.UnblockAsync(Build ?? "", id, Reason ?? "", HttpContext.RequestAborted);
            Message = "Unblocked. Owners can download the file again.";
        });

    /// <summary>Sends a Dead queue row through the normal claim again (#248).</summary>
    public Task<IActionResult> OnPostRetryAsync() =>
        ActAsync(async id =>
        {
            await retries.RetryAsync(Queue ?? "", RowId, id, Reason ?? "", HttpContext.RequestAborted);
            Message = $"{Queue} row {RowId} is queued to run again.";
        });

    /// <summary>The actor written to the ledger for an operator's answer.</summary>
    public static string OperatorId(Guid accountId) => "operator:" + accountId.ToString("D");

    private async Task<IActionResult> ActAsync(Func<string, Task> act)
    {
        if (await OperatorAsync() is not { } user || !HasPasskey)
        {
            return NotFound();
        }

        if (!stepUp.IsFresh(HttpContext, user.Id))
        {
            Error = StepUpRequired;
            return await ShowAsync();
        }

        try
        {
            await act(OperatorId(user.Id));
        }
        catch (Exception ex) when (ex is TakedownRefusedException or QueueRetryRefusedException)
        {
            Error = ex.Message;
        }

        return await ShowAsync();
    }

    private async Task<FreesideUser?> OperatorAsync()
    {
        if (await users.GetUserAsync(User) is not { } user || !options.CurrentValue.IsOperator(user.Id))
        {
            return null;
        }

        HasPasskey = (await users.GetPasskeysAsync(user)).Count > 0;
        SteppedUp = stepUp.IsFresh(HttpContext, user.Id);
        return user;
    }

    private async Task<IActionResult> ShowAsync()
    {
        if (HasPasskey)
        {
            Items = await reviews.ListAsync(HttpContext.RequestAborted);
            Holds = await takedowns.HoldsAsync(HttpContext.RequestAborted);
            Blocks = await takedowns.BlocksAsync(HttpContext.RequestAborted);
            Dead = await retries.DeadAsync(HttpContext.RequestAborted);
        }

        return Page();
    }
}
