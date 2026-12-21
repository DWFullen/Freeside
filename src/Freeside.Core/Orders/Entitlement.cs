namespace Freeside.Core.Orders;

/// <summary>
/// The right to download a title's builds (AGENTS.md §5.1). Separate from payment: it is created
/// only with a <see cref="SettlementProof"/>, and never deleted (project.md P3). Every status
/// change is also a ledger entry.
/// </summary>
public sealed class Entitlement
{
    private Entitlement()
    {
        HolderId = "";
        VersionScope = OrderLine.AllVersions;
    }

    private Entitlement(Guid id, OrderLine line, EntitlementHolder holder, DateTimeOffset now)
    {
        Id = id;
        OrderLineId = line.Id;
        OrderId = line.OrderId;
        TitleId = line.TitleId;
        HolderKind = holder.Kind;
        HolderId = holder.Id;
        VersionScope = line.VersionScope;
        Status = EntitlementStatus.Active;
        CreatedAt = UpdatedAt = now;
    }

    private Entitlement(Guid id, Guid titleId, EntitlementHolder holder, DateTimeOffset now)
    {
        Id = id;
        TitleId = titleId;
        HolderKind = holder.Kind;
        HolderId = holder.Id;
        VersionScope = OrderLine.AllVersions;
        Status = EntitlementStatus.Active;
        CreatedAt = UpdatedAt = now;
    }

    public Guid Id { get; private set; }

    /// <summary>The order line it was bought on; null for a free title's claim.</summary>
    public Guid? OrderLineId { get; private set; }

    /// <summary>The order it was bought on; null for a free title's claim.</summary>
    public Guid? OrderId { get; private set; }

    public bool IsFreeClaim => OrderId is null;

    /// <summary>The product.</summary>
    public Guid TitleId { get; private set; }

    public HolderKind HolderKind { get; private set; }

    public string HolderId { get; private set; }

    public EntitlementHolder Holder => EntitlementHolder.From(HolderKind, HolderId);

    public string VersionScope { get; private set; }

    public EntitlementStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Grants one entitlement for <paramref name="line"/>, on settlement proved by the state machine.</summary>
    public static Entitlement Grant(Order order, OrderLine line, SettlementProof proof, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(proof);
        if (proof.OrderId != order.Id || line.OrderId != order.Id || !proof.State.IsPaid())
        {
            throw new InvalidOperationException($"No proof of settlement for order {order.Id}.");
        }

        return new Entitlement(Guid.NewGuid(), line, order.Holder, now);
    }

    /// <summary>
    /// A free title's entitlement (project.md §4.3, D10): no order, no payment and no fee. The
    /// caller checks that the title is free and on sale.
    /// </summary>
    public static Entitlement ClaimFree(Guid titleId, EntitlementHolder holder, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(holder);
        if (titleId == Guid.Empty)
        {
            throw new ArgumentException("A claim needs a title.", nameof(titleId));
        }

        if (now.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Times are UTC.", nameof(now));
        }

        return new Entitlement(Guid.NewGuid(), titleId, holder, now);
    }

    /// <summary>Returns true if the status changed. Revoked stays revoked.</summary>
    public bool Freeze(DateTimeOffset now) => Move(EntitlementStatus.Frozen, now);

    /// <summary>An operator's decision after review. Returns true if the status changed.</summary>
    public bool Unfreeze(DateTimeOffset now) => Status == EntitlementStatus.Frozen && Move(EntitlementStatus.Active, now);

    public bool Revoke(DateTimeOffset now) => Move(EntitlementStatus.Revoked, now);

    private bool Move(EntitlementStatus target, DateTimeOffset now)
    {
        if (Status == target || Status == EntitlementStatus.Revoked)
        {
            return false;
        }

        Status = target;
        UpdatedAt = now;
        return true;
    }
}
