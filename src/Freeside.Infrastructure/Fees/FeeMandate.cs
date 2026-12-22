using Freeside.Core.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Fees;

/// <summary>The Nacha standard entry class a mandate debits under (project.md §6).</summary>
public enum DebitClass
{
    /// <summary>A business account. Unauthorized returns within 2 banking days (R29).</summary>
    Ccd = 1,

    /// <summary>A personal account, authorized in writing. Unauthorized returns within 60 days (R10, R11).</summary>
    Ppd = 2,

    /// <summary>A personal account, authorized online. Same return window as PPD.</summary>
    Web = 3,
}

public enum MandateStatus
{
    Active = 1,

    /// <summary>The bank says the account is closed or invalid (R02, R03, R04): the developer must link again.</summary>
    Invalid = 2,

    /// <summary>The developer, or an unauthorized-debit return, ended it.</summary>
    Revoked = 3,
}

/// <summary>
/// A developer's ACH debit authorization for the platform's fees (#113; project.md §4.4). It
/// holds the ACH provider's token for the linked account and the authorization record, never an
/// account or routing number: the provider keeps those (Nacha data security stays with it).
/// </summary>
public sealed class FeeMandate
{
    public const int MaxProviderRefLength = 200;
    public const int MaxVersionLength = 64;
    public const int MaxReasonLength = 200;

    private FeeMandate()
    {
        ProviderRef = "";
        AuthorizationVersion = "";
        AuthorizationSha256 = "";
    }

    internal FeeMandate(Guid id, Guid developerId, string providerRef, DebitClass debitClass, Guid authorizedBy, string authorizationVersion, string authorizationSha256, DateTimeOffset now)
    {
        Id = id;
        DeveloperId = developerId;
        ProviderRef = providerRef;
        DebitClass = debitClass;
        AuthorizedBy = authorizedBy;
        AuthorizationVersion = authorizationVersion;
        AuthorizationSha256 = authorizationSha256;
        AuthorizedAt = now;
        Status = MandateStatus.Active;
    }

    public Guid Id { get; private set; }

    public Guid DeveloperId { get; private set; }

    /// <summary>The ACH provider's token for the linked account (PLACEHOLDER(ach-provider)).</summary>
    public string ProviderRef { get; private set; }

    public DebitClass DebitClass { get; private set; }

    /// <summary>The account that agreed to the debit authorization.</summary>
    public Guid AuthorizedBy { get; private set; }

    /// <summary>Which version of the authorization text in the developer agreement was accepted.</summary>
    public string AuthorizationVersion { get; private set; }

    /// <summary>SHA-256 of the exact authorization text shown, so the record proves what was agreed.</summary>
    public string AuthorizationSha256 { get; private set; }

    public DateTimeOffset AuthorizedAt { get; private set; }

    public MandateStatus Status { get; private set; }

    public DateTimeOffset? EndedAt { get; private set; }

    public string? EndReason { get; private set; }

    public bool IsActive => Status == MandateStatus.Active;

    internal void End(MandateStatus status, string reason, DateTimeOffset now)
    {
        if (Status != MandateStatus.Active)
        {
            return;
        }

        Status = status;
        EndReason = reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength];
        EndedAt = now;
    }
}

public enum FeeDebitState
{
    /// <summary>The notice went out; the debit starts on <see cref="FeeDebit.DebitOn"/>.</summary>
    Announced = 1,
    Initiated = 2,
    Settled = 3,
    Returned = 4,

    /// <summary>Not sent: the fees were paid another way, or the mandate ended first.</summary>
    Cancelled = 5,
}

/// <summary>One ACH debit of accrued fees (#113), from notice to settlement or return.</summary>
public sealed class FeeDebit
{
    public const int MaxCodeLength = 8;

    private FeeDebit()
    {
        CorrelationId = "";
    }

    internal FeeDebit(Guid id, Guid developerId, Guid mandateId, long amountMinor, int attempt, Guid? firstDebitId, DateOnly debitOn, string correlationId, DateTimeOffset now)
    {
        Id = id;
        DeveloperId = developerId;
        MandateId = mandateId;
        AmountMinor = amountMinor;
        Attempt = attempt;
        FirstDebitId = firstDebitId;
        DebitOn = debitOn;
        State = FeeDebitState.Announced;
        AnnouncedAt = now;
        UpdatedAt = now;
        CorrelationId = correlationId;
    }

    public Guid Id { get; private set; }

    public Guid DeveloperId { get; private set; }

    public Guid MandateId { get; private set; }

    /// <summary>USD cents. The announced amount; the debit itself may be less if fees were paid meanwhile.</summary>
    public long AmountMinor { get; private set; }

    /// <summary>1 for the first presentment; 2 and 3 for re-presentments after R01/R09 (Nacha allows two).</summary>
    public int Attempt { get; private set; }

    /// <summary>The first presentment, for a re-presentment.</summary>
    public Guid? FirstDebitId { get; private set; }

    public DateOnly DebitOn { get; private set; }

    public FeeDebitState State { get; private set; }

    public string? ProviderDebitId { get; private set; }

    public long? InitiatedMinor { get; private set; }

    public string? ReturnCode { get; private set; }

    public DateTimeOffset AnnouncedAt { get; private set; }

    public DateTimeOffset? InitiatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public string CorrelationId { get; private set; }

    internal void Initiate(string providerDebitId, long amountMinor, DateTimeOffset now)
    {
        State = FeeDebitState.Initiated;
        ProviderDebitId = providerDebitId;
        InitiatedMinor = amountMinor;
        InitiatedAt = now;
        UpdatedAt = now;
    }

    internal void Settle(DateTimeOffset now)
    {
        State = FeeDebitState.Settled;
        UpdatedAt = now;
    }

    internal void Return(string code, DateTimeOffset now)
    {
        State = FeeDebitState.Returned;
        ReturnCode = code.Length <= MaxCodeLength ? code : code[..MaxCodeLength];
        UpdatedAt = now;
    }

    internal void Cancel(DateTimeOffset now)
    {
        State = FeeDebitState.Cancelled;
        UpdatedAt = now;
    }
}

internal sealed class FeeMandateConfiguration : IEntityTypeConfiguration<FeeMandate>
{
    public void Configure(EntityTypeBuilder<FeeMandate> entity)
    {
        entity.ToTable("fee_mandates", t =>
        {
            t.HasCheckConstraint("ck_fee_mandates_class", "debit_class IN ('Ccd', 'Ppd', 'Web')");
            t.HasCheckConstraint("ck_fee_mandates_status", "status IN ('Active', 'Invalid', 'Revoked')");
            t.HasCheckConstraint("ck_fee_mandates_sha", "authorization_sha256 ~ '^[0-9a-f]{64}$'");

            // A token only: a run of 9+ digits looks like a routing or account number and is refused.
            t.HasCheckConstraint("ck_fee_mandates_no_bank_numbers", "provider_ref !~ '[0-9]{9,}'");
        });
        entity.HasKey(m => m.Id);
        entity.Property(m => m.Id).ValueGeneratedNever();
        entity.Property(m => m.ProviderRef).HasMaxLength(FeeMandate.MaxProviderRefLength);
        entity.Property(m => m.DebitClass).HasConversion<string>().HasMaxLength(8);
        entity.Property(m => m.Status).HasConversion<string>().HasMaxLength(16);
        entity.Property(m => m.AuthorizationVersion).HasMaxLength(FeeMandate.MaxVersionLength);
        entity.Property(m => m.AuthorizationSha256).HasMaxLength(64).IsFixedLength();
        entity.Property(m => m.EndReason).HasMaxLength(FeeMandate.MaxReasonLength);
        entity.Ignore(m => m.IsActive);
        entity.HasIndex(m => m.DeveloperId).IsUnique().HasFilter("status = 'Active'").HasDatabaseName("ux_fee_mandates_active");
        entity.HasOne<Developer>().WithMany().HasForeignKey(m => m.DeveloperId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class FeeDebitConfiguration : IEntityTypeConfiguration<FeeDebit>
{
    public void Configure(EntityTypeBuilder<FeeDebit> entity)
    {
        entity.ToTable("fee_debits", t =>
        {
            t.HasCheckConstraint("ck_fee_debits_state", "state IN ('Announced', 'Initiated', 'Settled', 'Returned', 'Cancelled')");
            t.HasCheckConstraint("ck_fee_debits_amounts", "amount_minor > 0 AND (initiated_minor IS NULL OR (initiated_minor > 0 AND initiated_minor <= amount_minor))");
            t.HasCheckConstraint("ck_fee_debits_attempt", "attempt BETWEEN 1 AND 3 AND ((attempt = 1) = (first_debit_id IS NULL))");
        });
        entity.HasKey(d => d.Id);
        entity.Property(d => d.Id).ValueGeneratedNever();
        entity.Property(d => d.State).HasConversion<string>().HasMaxLength(16);
        entity.Property(d => d.ProviderDebitId).HasMaxLength(200);
        entity.Property(d => d.ReturnCode).HasMaxLength(FeeDebit.MaxCodeLength);
        entity.Property(d => d.CorrelationId).HasMaxLength(Core.Orders.Order.MaxCorrelationIdLength);

        // One debit in progress per developer at a time.
        entity.HasIndex(d => d.DeveloperId).IsUnique().HasFilter("state IN ('Announced', 'Initiated')").HasDatabaseName("ux_fee_debits_open");
        entity.HasIndex(d => new { d.DeveloperId, d.AnnouncedAt }).HasDatabaseName("ix_fee_debits_developer_id_announced_at");
        entity.HasOne<Developer>().WithMany().HasForeignKey(d => d.DeveloperId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<FeeMandate>().WithMany().HasForeignKey(d => d.MandateId).OnDelete(DeleteBehavior.Restrict);
    }
}
