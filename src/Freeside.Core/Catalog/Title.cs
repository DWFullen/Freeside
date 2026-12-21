namespace Freeside.Core.Catalog;

/// <summary>
/// The content rating a developer declares (project.md §0.4, §5). Never a reason to reject a
/// title (P10): mature titles are tagged and age-gated, adult titles wait in the holding queue
/// until adult titles open (ADR 0009).
/// </summary>
public enum ContentClassification
{
    General = 1,
    Mature = 2,
    Adult = 3,
}

public enum TitleStatus
{
    /// <summary>Being prepared; not visible to buyers.</summary>
    Draft = 1,

    /// <summary>Submitted as adult before adult titles open (ADR 0009). Not rejected and not listed.</summary>
    Held = 2,

    Listed = 3,

    /// <summary>No new sales. Owners keep every build (P3).</summary>
    Delisted = 4,
}

/// <summary>
/// A game or other digital good with its store page (project.md §3.1). Titles are never deleted
/// and their builds are immutable (P3). Whether a title can actually be bought also depends on
/// its developer (<see cref="Developer.CanSell"/>).
/// </summary>
public sealed class Title
{
    public const int MaxNameLength = 100;
    public const int MaxSummaryLength = 300;
    public const int MaxDescriptionLength = 20_000;
    public const int MaxSystemRequirementsLength = 5_000;
    public const int MaxDescriptors = 20;
    public const int MaxDescriptorLength = 40;

    private string[] _contentDescriptors = [];

    private Title()
    {
        Slug = "";
        Name = "";
    }

    public Title(Guid id, Guid developerId, string slug, string name, DateTimeOffset now)
    {
        if (id == Guid.Empty || developerId == Guid.Empty)
        {
            throw new ArgumentException("A title needs an ID and a developer.");
        }

        Id = id;
        DeveloperId = developerId;
        Slug = Slugs.RequireTitle(slug);
        Name = Text.Required(name, MaxNameLength, nameof(name));
        Classification = ContentClassification.General;
        Status = TitleStatus.Draft;
        CreatedAt = UpdatedAt = Text.Utc(now, nameof(now));
    }

    public Guid Id { get; private set; }

    public Guid DeveloperId { get; private set; }

    /// <summary>Unique within the developer: <c>/{dev-slug}/{title-slug}</c>. Never changes.</summary>
    public string Slug { get; private set; }

    public string Name { get; private set; }

    public string? Summary { get; private set; }

    /// <summary>The store page, as Markdown. Rendered with raw HTML disabled.</summary>
    public string? Description { get; private set; }

    public string? SystemRequirements { get; private set; }

    /// <summary>Content descriptors (for example "violence"), lowercase, sorted and unique.</summary>
    public IReadOnlyList<string> ContentDescriptors => _contentDescriptors;

    public ContentClassification Classification { get; private set; }

    public TitleStatus Status { get; private set; }

    // The price is stored as plain columns (kind, unit, amount, suggested) and rebuilt through
    // TitlePrice.From, which re-applies every price rule.
    private PriceKind? _priceKind;
    private PriceUnit? _priceUnit;
    private long? _priceAmount;
    private long? _priceSuggested;

    /// <summary>Null until the developer sets one; a title can't be listed without it.</summary>
    public TitlePrice? Price => _priceKind is { } kind
        ? TitlePrice.From(
            kind,
            _priceUnit is { } unit && _priceAmount is { } amount ? new PriceAmount(unit, amount) : null,
            _priceUnit is { } u && _priceSuggested is { } suggested ? new PriceAmount(u, suggested) : null)
        : null;

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>When the title was first listed: the "new releases" order (project.md §3.2).</summary>
    public DateTimeOffset? FirstListedAt { get; private set; }

    public bool IsOnSale => Status == TitleStatus.Listed;

    public void UpdateStorePage(string name, string? summary, string? description, string? systemRequirements, IEnumerable<string> contentDescriptors, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(contentDescriptors);
        Name = Text.Required(name, MaxNameLength, nameof(name));
        Summary = Text.Optional(summary, MaxSummaryLength, nameof(summary));
        Description = Text.Optional(description, MaxDescriptionLength, nameof(description));
        SystemRequirements = Text.Optional(systemRequirements, MaxSystemRequirementsLength, nameof(systemRequirements));
        _contentDescriptors = Descriptors(contentDescriptors);
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    public void SetPrice(TitlePrice price, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(price);
        _priceKind = price.Kind;
        _priceUnit = price.Unit;
        _priceAmount = price.Amount?.Value;
        _priceSuggested = price.Suggested?.Value;
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    /// <summary>
    /// Sets the classification. A listed title that becomes adult before adult titles open moves to
    /// the holding queue; it is never rejected (P10, ADR 0009).
    /// </summary>
    public void Classify(ContentClassification classification, bool adultTitlesOpen, DateTimeOffset now)
    {
        if (!Enum.IsDefined(classification))
        {
            throw new ArgumentOutOfRangeException(nameof(classification), classification, "Unknown classification.");
        }

        Classification = classification;
        if (Status == TitleStatus.Listed && IsHeldBack(adultTitlesOpen))
        {
            Status = TitleStatus.Held;
        }

        UpdatedAt = Text.Utc(now, nameof(now));
    }

    /// <summary>
    /// Puts the title on sale, or in the holding queue if it is adult and adult titles aren't open
    /// yet. Also releases a held title once they are. Needs a price.
    /// </summary>
    public void List(bool adultTitlesOpen, DateTimeOffset now)
    {
        if (_priceKind is null)
        {
            throw new InvalidOperationException($"Title {Slug} has no price.");
        }

        Status = IsHeldBack(adultTitlesOpen) ? TitleStatus.Held : TitleStatus.Listed;
        if (Status == TitleStatus.Listed)
        {
            FirstListedAt ??= Text.Utc(now, nameof(now));
        }

        UpdatedAt = Text.Utc(now, nameof(now));
    }

    /// <summary>Stops new sales. Builds and entitlements are untouched (P3).</summary>
    public void Delist(DateTimeOffset now)
    {
        if (Status == TitleStatus.Draft)
        {
            throw new InvalidOperationException($"Title {Slug} was never submitted.");
        }

        Status = TitleStatus.Delisted;
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    private bool IsHeldBack(bool adultTitlesOpen) => Classification == ContentClassification.Adult && !adultTitlesOpen;

    private static string[] Descriptors(IEnumerable<string> values)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            var descriptor = value?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(descriptor) || descriptor.Length > MaxDescriptorLength
                || descriptor.AsSpan().IndexOfAnyExcept(CharSets.Descriptor) >= 0)
            {
                throw new ArgumentException($"'{value}' isn't a valid content descriptor: up to {MaxDescriptorLength} letters, digits, spaces and hyphens.", nameof(values));
            }

            result.Add(descriptor);
        }

        return result.Count <= MaxDescriptors
            ? [.. result]
            : throw new ArgumentException($"A title can have at most {MaxDescriptors} content descriptors.", nameof(values));
    }
}
