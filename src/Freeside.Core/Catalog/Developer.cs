namespace Freeside.Core.Catalog;

/// <summary>Whether a developer can sell. Only <see cref="Active"/> sells (project.md §4.4).</summary>
public enum DeveloperStatus
{
    Active = 1,

    /// <summary>New sales stop; owners keep their libraries (P3). Pausing is reversible.</summary>
    Paused = 2,

    /// <summary>The developer closed their account. Final. Owners keep their libraries (P3).</summary>
    Closed = 3,
}

/// <summary>
/// A seller (project.md §3.1). Developers are never deleted: their titles and builds stay
/// downloadable for existing owners whatever the status (P3). Payout destinations and the fee
/// account live elsewhere (payments.md, project.md §4.4).
/// </summary>
public sealed class Developer
{
    public const int MaxDisplayNameLength = 100;

    /// <summary>The longest refund window a developer can offer, in days (#117).</summary>
    public const int MaxRefundWindowDays = 365;

    private Developer()
    {
        Slug = "";
        DisplayName = "";
    }

    public Developer(Guid id, Guid accountId, string slug, string displayName, DateTimeOffset now)
    {
        if (id == Guid.Empty || accountId == Guid.Empty)
        {
            throw new ArgumentException("A developer needs an ID and an owning account.");
        }

        Id = id;
        AccountId = accountId;
        Slug = Slugs.RequireDeveloper(slug);
        DisplayName = Text.Required(displayName, MaxDisplayNameLength, nameof(displayName));
        Status = DeveloperStatus.Active;
        CreatedAt = UpdatedAt = Text.Utc(now, nameof(now));
    }

    public Guid Id { get; private set; }

    /// <summary>The account that owns this developer (project.md §3.3).</summary>
    public Guid AccountId { get; private set; }

    /// <summary>The storefront's path, <c>/{slug}</c>. Never changes, so links and receipts keep working.</summary>
    public string Slug { get; private set; }

    public string DisplayName { get; private set; }

    public DeveloperStatus Status { get; private set; }

    /// <summary>Days after purchase a buyer can ask for a refund: the platform floor or the developer's longer window (§4.7).</summary>
    public int RefundWindowDays { get; private set; } = RefundPolicy.FloorDays;

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Whether new sales are allowed. Never affects existing owners (P3).</summary>
    public bool CanSell => Status == DeveloperStatus.Active;

    public void Rename(string displayName, DateTimeOffset now)
    {
        RequireNotClosed();
        DisplayName = Text.Required(displayName, MaxDisplayNameLength, nameof(displayName));
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    /// <summary>Stops new sales (project.md §4.4 pause triggers). Pausing a paused developer does nothing.</summary>
    /// <summary>Offers a refund window longer than the platform floor. It can't go below the floor.</summary>
    public void SetRefundWindow(int days, DateTimeOffset now)
    {
        if (days is < RefundPolicy.FloorDays or > MaxRefundWindowDays)
        {
            throw new ArgumentOutOfRangeException(nameof(days), days, $"The refund window must be {RefundPolicy.FloorDays} to {MaxRefundWindowDays} days.");
        }

        RefundWindowDays = days;
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    public void Pause(DateTimeOffset now) => Move(DeveloperStatus.Paused, now);

    public void Resume(DateTimeOffset now) => Move(DeveloperStatus.Active, now);

    /// <summary>Closes the account for good. Titles stop selling; owners keep every build (P3).</summary>
    public void Close(DateTimeOffset now) => Move(DeveloperStatus.Closed, now);

    private void Move(DeveloperStatus target, DateTimeOffset now)
    {
        if (Status == target)
        {
            return;
        }

        RequireNotClosed();
        Status = target;
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    private void RequireNotClosed()
    {
        if (Status == DeveloperStatus.Closed)
        {
            throw new InvalidOperationException($"Developer {Slug} is closed.");
        }
    }
}
