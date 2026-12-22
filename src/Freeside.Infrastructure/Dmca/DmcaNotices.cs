using System.Text.Json;
using Freeside.Core.Catalog;
using Freeside.Core.Email;
using Freeside.Core.Ledger;
using Freeside.Core.Messaging;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Fees;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Dmca;

public enum DmcaStatus
{
    /// <summary>Waiting for an operator to check it has every element 17 U.S.C. § 512(c)(3) requires.</summary>
    Received = 1,

    /// <summary>Missing a required element, or not about a title here. Nothing was taken down.</summary>
    Rejected = 2,

    /// <summary>Valid: the title is off sale. The developer may counter-notify.</summary>
    Upheld = 3,

    /// <summary>The developer counter-notified; the title comes back after the waiting period (§ 512(g)(2)(C)).</summary>
    CounterNoticed = 4,

    /// <summary>The title is back on sale.</summary>
    Reinstated = 5,

    /// <summary>The complainant told us they filed suit; the title stays off sale.</summary>
    CourtAction = 6,

    /// <summary>The complainant withdrew the notice; the title is back on sale.</summary>
    Withdrawn = 7,
}

/// <summary>
/// A DMCA takedown notice about one title (#128). Holds the complainant's contact details, which
/// the statute requires and the developer must receive with any counter-notice, and nothing else
/// about them. Every change is also a ledger row.
/// </summary>
public sealed class DmcaNotice
{
    public const int MaxText = 4000;
    public const int MaxLine = 320;

    public Guid Id { get; set; }

    public Guid TitleId { get; set; }

    public Guid DeveloperId { get; set; }

    public DmcaStatus Status { get; set; }

    public string ComplainantName { get; set; } = "";

    public string ComplainantEmail { get; set; } = "";

    /// <summary>Postal address or telephone number (§ 512(c)(3)(A)(iv)).</summary>
    public string ComplainantContact { get; set; } = "";

    public string Work { get; set; } = "";

    public string Material { get; set; } = "";

    public string Signature { get; set; } = "";

    public string? CounterName { get; set; }

    public string? CounterContact { get; set; }

    public string? CounterStatement { get; set; }

    public string? CounterSignature { get; set; }

    public DateTimeOffset? ReinstateAfter { get; set; }

    public DateTimeOffset ReceivedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Takes the title off sale while it holds.</summary>
    public bool Holds => Status is DmcaStatus.Upheld or DmcaStatus.CounterNoticed or DmcaStatus.CourtAction;

    /// <summary>Counts toward the repeat-infringer policy.</summary>
    public bool Counts => Status is DmcaStatus.Upheld or DmcaStatus.CounterNoticed or DmcaStatus.CourtAction;
}

internal sealed class DmcaNoticeConfiguration : IEntityTypeConfiguration<DmcaNotice>
{
    public void Configure(EntityTypeBuilder<DmcaNotice> entity)
    {
        entity.ToTable("dmca_notices");
        entity.HasKey(n => n.Id);
        entity.Property(n => n.Status).HasConversion<string>().HasMaxLength(32);
        foreach (var line in new[] { nameof(DmcaNotice.ComplainantName), nameof(DmcaNotice.ComplainantEmail), nameof(DmcaNotice.Signature), nameof(DmcaNotice.CounterName), nameof(DmcaNotice.CounterSignature) })
        {
            entity.Property(line).HasMaxLength(DmcaNotice.MaxLine);
        }

        foreach (var text in new[] { nameof(DmcaNotice.ComplainantContact), nameof(DmcaNotice.Work), nameof(DmcaNotice.Material), nameof(DmcaNotice.CounterContact), nameof(DmcaNotice.CounterStatement) })
        {
            entity.Property(text).HasMaxLength(DmcaNotice.MaxText);
        }

        entity.HasIndex(n => new { n.TitleId, n.Status });
        entity.HasIndex(n => new { n.DeveloperId, n.ReceivedAt });
        entity.Ignore(n => n.Holds);
        entity.Ignore(n => n.Counts);
    }
}

/// <summary>The statutory elements of a notice, as the public form collects them.</summary>
public sealed record DmcaNoticeInput(
    string TitleSlug,
    string DeveloperSlug,
    string Name,
    string Email,
    string Contact,
    string Work,
    string Material,
    bool GoodFaith,
    bool Accurate,
    string Signature);

/// <summary>The elements of a counter-notice (§ 512(g)(3)).</summary>
public sealed record DmcaCounterInput(string Name, string Contact, string Statement, bool GoodFaithMistake, bool ConsentsToJurisdiction, string Signature);

/// <summary>A notice or counter-notice that can't be accepted. The message is safe to show.</summary>
public sealed class DmcaRefusedException(string message) : Exception(message);

/// <summary>
/// The DMCA takedown workflow (#128; project.md §5, §6). Decisions, recorded on #128:
/// <list type="bullet">
/// <item>An operator checks each notice has the § 512(c)(3) elements before acting, usually within a
/// working day; a deficient notice is rejected and nothing comes down. This keeps a bare form
/// submission from delisting a title.</item>
/// <item>An upheld notice takes the title off <b>new sales</b>. Owners keep their downloads (P3)
/// unless a court orders otherwise; counsel confirms this before launch (#126).</item>
/// <item>A counter-notice is forwarded to the complainant, and the title comes back
/// <see cref="ReinstateBusinessDays"/> business days later (the statute allows 10 to 14) unless the
/// complainant reports a court action first.</item>
/// <item>Repeat infringers: <see cref="RepeatThreshold"/> notices that hold within a year pause the
/// developer's sales for review (§ 512(i)).</item>
/// </list>
/// </summary>
public sealed partial class DmcaNotices(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IOutbox outbox,
    SalesPauses pauses,
    TimeProvider time,
    ILogger<DmcaNotices> logger)
{
    public const string SubjectType = "dmca-notice";
    public const string NoticeEmailMessageType = "dmca.notice-email";
    public const int ReinstateBusinessDays = 11;
    public const int RepeatThreshold = 3;

    public async Task<Guid> SubmitAsync(DmcaNoticeInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        Require(input.Name, "your full legal name");
        Require(input.Email, "an email address");
        Require(input.Contact, "a postal address or telephone number");
        Require(input.Work, "the copyrighted work you say is infringed");
        Require(input.Material, "what on the title infringes it");
        Require(input.Signature, "your signature (type your full name)");
        if (!input.Email.Contains('@', StringComparison.Ordinal) || input.Email.Length > DmcaNotice.MaxLine)
        {
            throw new DmcaRefusedException("Give an email address we can reach you at.");
        }

        if (!input.GoodFaith || !input.Accurate)
        {
            throw new DmcaRefusedException("A notice needs both statements: good faith, and accuracy and authority under penalty of perjury.");
        }

        var title = await (
                from t in db.Titles.AsNoTracking()
                join d in db.Developers.AsNoTracking() on t.DeveloperId equals d.Id
                where t.Slug == input.TitleSlug && d.Slug == input.DeveloperSlug
                select t)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new DmcaRefusedException("We couldn't find that title. Use the address of its store page.");

        var now = time.GetUtcNow();
        var notice = new DmcaNotice
        {
            Id = Guid.NewGuid(),
            TitleId = title.Id,
            DeveloperId = title.DeveloperId,
            Status = DmcaStatus.Received,
            ComplainantName = Line(input.Name),
            ComplainantEmail = Line(input.Email),
            ComplainantContact = Text(input.Contact),
            Work = Text(input.Work),
            Material = Text(input.Material),
            Signature = Line(input.Signature),
            ReceivedAt = now,
            UpdatedAt = now,
        };
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                db.Add(notice);
                await AppendAsync(notice, null, "complainant", null, now, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        LogReceived(logger, notice.Id, title.Id);
        return notice.Id;
    }

    /// <summary>The notices waiting for a person: new ones, and counter-noticed ones that may get a court action.</summary>
    public Task<List<DmcaNotice>> OpenAsync(CancellationToken cancellationToken = default) =>
        db.Set<DmcaNotice>().AsNoTracking()
            .Where(n => n.Status == DmcaStatus.Received || n.Status == DmcaStatus.CounterNoticed)
            .OrderBy(n => n.ReceivedAt)
            .ToListAsync(cancellationToken);

    public Task<bool> HoldsAsync(Guid titleId, CancellationToken cancellationToken = default) =>
        db.Set<DmcaNotice>().AnyAsync(n => n.TitleId == titleId && (n.Status == DmcaStatus.Upheld || n.Status == DmcaStatus.CounterNoticed || n.Status == DmcaStatus.CourtAction), cancellationToken);

    /// <summary>The notices that hold against a developer's titles, for their dashboard and counter-notices.</summary>
    public Task<List<DmcaNotice>> ForDeveloperAsync(Guid developerId, CancellationToken cancellationToken = default) =>
        db.Set<DmcaNotice>().AsNoTracking()
            .Where(n => n.DeveloperId == developerId && n.Status != DmcaStatus.Received && n.Status != DmcaStatus.Rejected)
            .OrderByDescending(n => n.ReceivedAt)
            .ToListAsync(cancellationToken);

    /// <summary>An operator finds the notice complete: the title comes off new sales.</summary>
    public Task UpholdAsync(Guid noticeId, string operatorId, string reason, CancellationToken cancellationToken = default) =>
        MoveAsync(noticeId, [DmcaStatus.Received], DmcaStatus.Upheld, operatorId, reason, async (notice, now, ct) =>
        {
            var title = await db.Titles.SingleAsync(t => t.Id == notice.TitleId, ct).ConfigureAwait(false);
            if (title.Status is TitleStatus.Listed or TitleStatus.Held)
            {
                var before = title.Status;
                title.Delist(now);
                await ledger.AppendAsync(TitleEntry(title, before, operatorId, $"DMCA notice {notice.Id}", now), ct).ConfigureAwait(false);
            }

            Email(notice, Recipient.Developer, "A DMCA notice took one of your titles off sale", $"""
                Freeside received a DMCA takedown notice about one of your titles and found it complete, so the title is off sale for now. Everyone who already bought it keeps their copy.

                The notice says the title infringes: {notice.Work}
                What it points to: {notice.Material}
                From: {notice.ComplainantName}

                If you believe this is a mistake or misidentification, you can send a counter-notice from your developer dashboard. The title comes back on sale {ReinstateBusinessDays} business days later, unless the complainant tells us they have gone to court.
                """, now);
            await ConsiderRepeatAsync(notice.DeveloperId, operatorId, ct).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>An operator finds the notice deficient; nothing comes down.</summary>
    public Task RejectAsync(Guid noticeId, string operatorId, string reason, CancellationToken cancellationToken = default) =>
        MoveAsync(noticeId, [DmcaStatus.Received], DmcaStatus.Rejected, operatorId, reason, (notice, now, _) =>
        {
            Email(notice, Recipient.Complainant, "Your DMCA notice to Freeside", $"""
                We couldn't act on your notice about "{notice.Material}" as sent: {reason}

                You can send a new notice with the missing information.
                """, now);
            return Task.CompletedTask;
        }, cancellationToken);

    /// <summary>The developer counter-notifies. Returns when the title comes back on sale.</summary>
    public async Task<DateTimeOffset> CounterAsync(Guid developerId, Guid noticeId, DmcaCounterInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        Require(input.Name, "your full legal name");
        Require(input.Contact, "your address and telephone number");
        Require(input.Statement, "what was removed and where it appeared");
        Require(input.Signature, "your signature (type your full name)");
        if (!input.GoodFaithMistake || !input.ConsentsToJurisdiction)
        {
            throw new DmcaRefusedException("A counter-notice needs both statements: good-faith belief of mistake under penalty of perjury, and consent to jurisdiction.");
        }

        if (!await db.Set<DmcaNotice>().AnyAsync(n => n.Id == noticeId && n.DeveloperId == developerId, cancellationToken).ConfigureAwait(false))
        {
            throw new DmcaRefusedException("That notice isn't about one of your titles.");
        }

        DateTimeOffset after = default;
        await MoveAsync(noticeId, [DmcaStatus.Upheld], DmcaStatus.CounterNoticed, $"developer:{developerId:D}", "counter-notice", (notice, now, _) =>
        {
            notice.CounterName = Line(input.Name);
            notice.CounterContact = Text(input.Contact);
            notice.CounterStatement = Text(input.Statement);
            notice.CounterSignature = Line(input.Signature);
            notice.ReinstateAfter = after = AddBusinessDays(now, ReinstateBusinessDays);
            Email(notice, Recipient.Complainant, "Counter-notice to your DMCA notice", $"""
                The developer of the title your notice named has sent a counter-notice (17 U.S.C. § 512(g)(3)):

                Name: {notice.CounterName}
                Contact: {notice.CounterContact}
                Statement: {notice.CounterStatement}
                They state under penalty of perjury that the material was removed by mistake or misidentification, and consent to the jurisdiction of the federal district court for their address.
                Signed: {notice.CounterSignature}

                Unless you tell us by {after:yyyy-MM-dd} that you have filed an action seeking a court order, the title goes back on sale after that date.
                """, now);
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        return after;
    }

    /// <summary>The complainant reports a court action: the title stays off sale.</summary>
    public Task CourtActionAsync(Guid noticeId, string operatorId, string reason, CancellationToken cancellationToken = default) =>
        MoveAsync(noticeId, [DmcaStatus.CounterNoticed], DmcaStatus.CourtAction, operatorId, reason, (_, _, _) => Task.CompletedTask, cancellationToken);

    /// <summary>The complainant withdraws: the title comes back on sale.</summary>
    public Task WithdrawAsync(Guid noticeId, string operatorId, string reason, CancellationToken cancellationToken = default) =>
        MoveAsync(noticeId, [DmcaStatus.Upheld, DmcaStatus.CounterNoticed], DmcaStatus.Withdrawn, operatorId, reason, RestoreAsync(operatorId), cancellationToken);

    /// <summary>Reinstates every counter-noticed title whose waiting period has passed. Returns how many.</summary>
    public async Task<int> ReinstateDueAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var due = await db.Set<DmcaNotice>().AsNoTracking()
            .Where(n => n.Status == DmcaStatus.CounterNoticed && n.ReinstateAfter <= now)
            .Select(n => n.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var id in due)
        {
            await MoveAsync(id, [DmcaStatus.CounterNoticed], DmcaStatus.Reinstated, "system", "waiting period after counter-notice passed", RestoreAsync("system"), cancellationToken).ConfigureAwait(false);
        }

        return due.Count;
    }

    /// <summary>Monday to Friday; US federal holidays are covered by the margin to 14 days.</summary>
    public static DateTimeOffset AddBusinessDays(DateTimeOffset from, int days)
    {
        var at = from;
        while (days > 0)
        {
            at = at.AddDays(1);
            if (at.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days--;
            }
        }

        return at;
    }

    private Func<DmcaNotice, DateTimeOffset, CancellationToken, Task> RestoreAsync(string actor) => async (notice, now, ct) =>
    {
        // Back on sale only if no other notice still holds, and only if the DMCA took it off.
        if (await db.Set<DmcaNotice>().AnyAsync(n => n.TitleId == notice.TitleId && n.Id != notice.Id && (n.Status == DmcaStatus.Upheld || n.Status == DmcaStatus.CounterNoticed || n.Status == DmcaStatus.CourtAction), ct).ConfigureAwait(false))
        {
            return;
        }

        // An operator hold (#249) outlasts the notice; lifting it doesn't relist either.
        if (await Operations.Takedowns.HeldAsync(db, notice.TitleId, ct).ConfigureAwait(false))
        {
            return;
        }

        var title = await db.Titles.SingleAsync(t => t.Id == notice.TitleId, ct).ConfigureAwait(false);
        var delistedByDmca = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == "title" && e.SubjectId == title.Id.ToString() && e.EntryType == "title.status")
            .OrderByDescending(e => e.Id)
            .Select(e => e.Reason)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (title.Status == TitleStatus.Delisted && delistedByDmca is not null && delistedByDmca.StartsWith("DMCA notice", StringComparison.Ordinal) && title.Price is not null)
        {
            title.List(TitleListing.AdultTitlesOpen, now);
            await ledger.AppendAsync(TitleEntry(title, TitleStatus.Delisted, actor, $"DMCA notice {notice.Id} {notice.Status}", now), ct).ConfigureAwait(false);
        }

        Email(notice, Recipient.Developer, "Your title is back on sale", "The DMCA notice about your title no longer holds, so it is back on sale.", now);
    };

    private async Task ConsiderRepeatAsync(Guid developerId, string actor, CancellationToken ct)
    {
        var since = time.GetUtcNow().AddYears(-1);
        var count = await db.Set<DmcaNotice>().CountAsync(
            n => n.DeveloperId == developerId && n.ReceivedAt >= since && (n.Status == DmcaStatus.Upheld || n.Status == DmcaStatus.CounterNoticed || n.Status == DmcaStatus.CourtAction),
            ct).ConfigureAwait(false);

        // This notice is being upheld in the same transaction, so it counts already.
        if (count >= RepeatThreshold)
        {
            await pauses.StartWithinAsync(developerId, PauseReasons.RepeatInfringer, $"{count} DMCA notices upheld in 12 months", actor, $"dmca-{developerId:N}", ct).ConfigureAwait(false);
        }
    }

    private async Task MoveAsync(Guid noticeId, DmcaStatus[] from, DmcaStatus to, string actor, string reason, Func<DmcaNotice, DateTimeOffset, CancellationToken, Task> also, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var notice = (await db.Set<DmcaNotice>().FromSql($"SELECT * FROM dmca_notices WHERE id = {noticeId} FOR UPDATE").ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault()
                    ?? throw new DmcaRefusedException("No such notice.");
                if (!from.Contains(notice.Status))
                {
                    throw new DmcaRefusedException($"That notice is {notice.Status}, so it can't become {to}.");
                }

                var now = time.GetUtcNow();
                var previous = notice.Status;
                notice.Status = to;
                notice.UpdatedAt = now;
                await AppendAsync(notice, previous, actor, reason, now, ct).ConfigureAwait(false);
                await also(notice, now, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        LogMoved(logger, noticeId, to, actor);
    }

    private Task<LedgerEntry> AppendAsync(DmcaNotice notice, DmcaStatus? previous, string actor, string? reason, DateTimeOffset now, CancellationToken ct) =>
        ledger.AppendAsync(new LedgerEntry
        {
            OccurredAt = now,
            EntryType = "dmca.status",
            SubjectType = SubjectType,
            SubjectId = notice.Id.ToString("D"),
            PreviousState = previous?.ToString(),
            NextState = notice.Status.ToString(),
            Source = "dmca",
            Actor = actor,
            Reason = reason is { Length: > LedgerEntry.MaxReasonLength } ? reason[..LedgerEntry.MaxReasonLength] : reason,
            CorrelationId = $"dmca-{notice.Id:N}",
            IdempotencyKey = $"dmca:{notice.Id:N}:{notice.Status}",
        }, ct);

    private static LedgerEntry TitleEntry(Title title, TitleStatus before, string actor, string reason, DateTimeOffset now) => new()
    {
        OccurredAt = now,
        EntryType = "title.status",
        SubjectType = "title",
        SubjectId = title.Id.ToString("D"),
        PreviousState = before.ToString(),
        NextState = title.Status.ToString(),
        Source = "dmca",
        Actor = actor,
        Reason = reason,
        CorrelationId = $"dmca-{title.Id:N}",
    };

    private void Email(DmcaNotice notice, Recipient to, string subject, string body, DateTimeOffset now) =>
        outbox.Add(NoticeEmailMessageType, JsonSerializer.Serialize(new NoticeEmail(notice.Id, to, subject, body, now)), $"dmca-{notice.Id:N}");

    private static void Require(string? value, string what)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DmcaRefusedException($"Give {what}.");
        }
    }

    private static string Line(string value) => value.Trim() is var v && v.Length > DmcaNotice.MaxLine ? v[..DmcaNotice.MaxLine] : value.Trim();

    private static string Text(string value) => value.Trim() is var v && v.Length > DmcaNotice.MaxText ? v[..DmcaNotice.MaxText] : value.Trim();

    [LoggerMessage(Level = LogLevel.Warning, Message = "DMCA notice {NoticeId} received about title {TitleId}; it needs an operator.")]
    private static partial void LogReceived(ILogger logger, Guid noticeId, Guid titleId);

    [LoggerMessage(Level = LogLevel.Information, Message = "DMCA notice {NoticeId} is now {Status} ({Actor}).")]
    private static partial void LogMoved(ILogger logger, Guid noticeId, DmcaStatus status, string actor);

    internal enum Recipient
    {
        Developer = 1,
        Complainant = 2,
    }

    internal sealed record NoticeEmail(Guid NoticeId, Recipient To, string Subject, string Body, DateTimeOffset At);
}

/// <summary>Sends the DMCA emails. Addresses are looked up when sent, so none sit in the outbox.</summary>
internal sealed class DmcaEmailHandler(FreesideDbContext db, IEmailSender sender) : IOutboxHandler
{
    public string MessageType => DmcaNotices.NoticeEmailMessageType;

    public async Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var email = JsonSerializer.Deserialize<DmcaNotices.NoticeEmail>(message.Payload) ?? throw new InvalidOperationException("Empty DMCA email.");
        var notice = await db.Set<DmcaNotice>().AsNoTracking().SingleAsync(n => n.Id == email.NoticeId, cancellationToken).ConfigureAwait(false);
        var to = email.To == DmcaNotices.Recipient.Complainant
            ? notice.ComplainantEmail
            : await (
                    from developer in db.Developers.AsNoTracking()
                    join user in db.Users.AsNoTracking() on developer.AccountId equals user.Id
                    where developer.Id == notice.DeveloperId && user.EmailConfirmed && user.Email != null
                    select user.Email)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (to is not null)
        {
            await sender.SendAsync(new EmailMessage(to, "Freeside: " + email.Subject, email.Body), cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Reinstates counter-noticed titles once their waiting period passes, hourly.</summary>
internal sealed partial class DmcaReinstatementService(IServiceScopeFactory scopes, TimeProvider time, ILogger<DmcaReinstatementService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<DmcaNotices>().ReinstateDueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(TimeSpan.FromHours(1), time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Reinstating DMCA counter-noticed titles failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

public static class DmcaServiceCollectionExtensions
{
    public static IServiceCollection AddFreesideDmca(this IServiceCollection services, bool worker = false)
    {
        services.TryAddScoped<DmcaNotices>();
        if (worker)
        {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, DmcaEmailHandler>());
            services.AddHostedService<DmcaReinstatementService>();
        }

        return services;
    }
}
