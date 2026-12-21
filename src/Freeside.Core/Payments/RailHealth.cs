using Microsoft.Extensions.Options;

namespace Freeside.Core.Payments;

public enum BreakerState
{
    /// <summary>Healthy: requests go through.</summary>
    Closed = 1,

    /// <summary>Off: checkout fails over to the developer's next rail (project.md §4.2, P8).</summary>
    Open = 2,

    /// <summary>The cooldown has passed: one trial at a time goes through, and enough successes close it.</summary>
    HalfOpen = 3,
}

/// <summary>A breaker opened or closed (payments.md §8.4). Recorded in the ledger by the host.</summary>
public sealed record BreakerTransition(RailId Rail, BreakerState From, BreakerState To, string Reason, DateTimeOffset At);

/// <summary>
/// Circuit breakers for each rail, platform-wide, and rails turned off for one developer
/// (project.md §4.2, failover; payments.md §8). Held in memory, so each process keeps its own state
/// (payments.md §8.3).
/// <list type="bullet">
/// <item>Opens after <see cref="BreakerOptions.FailureThreshold"/> failures in a row, or at once
/// on an authentication failure.</item>
/// <item>Waits a cooldown that doubles after each failed trial, up to
/// <see cref="BreakerOptions.MaxCooldown"/>, then lets <b>one</b> trial through at a time
/// (<see cref="TryAcquire"/>); other checkouts skip the rail meanwhile.</item>
/// <item>Closes after <see cref="BreakerOptions.SuccessThreshold"/> successful trials in a row.</item>
/// </list>
/// </summary>
public sealed class RailHealth(TimeProvider time, IOptionsMonitor<PaymentOptions> options)
{
    private const int _maxPendingTransitions = 1_000;

    private readonly Lock _lock = new();
    private readonly Dictionary<RailId, Breaker> _breakers = [];
    private readonly Dictionary<(string DeveloperId, RailId Rail), DateTimeOffset> _rejections = [];
    private readonly Queue<BreakerTransition> _transitions = new();

    public BreakerState GetState(RailId rail)
    {
        if (IsKilled(rail))
        {
            return BreakerState.Open;
        }

        lock (_lock)
        {
            return StateOf(rail);
        }
    }

    /// <summary>Whether new payment requests may be tried on the rail at all (not open, not killed, not held).</summary>
    public bool IsAvailable(RailId rail) => GetState(rail) != BreakerState.Open;

    /// <summary>
    /// Takes the right to send one payment request to the rail. Always granted while closed; while
    /// half-open, granted to one caller at a time. Every grant must end in
    /// <see cref="RecordSuccess"/>, <see cref="RecordFailure"/> or <see cref="Abandon"/>.
    /// </summary>
    public bool TryAcquire(RailId rail)
    {
        if (IsKilled(rail))
        {
            return false;
        }

        lock (_lock)
        {
            switch (StateOf(rail))
            {
                case BreakerState.Closed:
                    return true;
                case BreakerState.HalfOpen when !Get(rail).TrialInFlight:
                    Get(rail).TrialInFlight = true;
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>Ends a grant that tested nothing, for example the rail rejected one developer's account.</summary>
    public void Abandon(RailId rail)
    {
        lock (_lock)
        {
            Get(rail).TrialInFlight = false;
        }
    }

    /// <summary>Why the rail is held open, if it is (see <see cref="Hold"/>).</summary>
    public string? HeldBecause(RailId rail)
    {
        lock (_lock)
        {
            return _breakers.TryGetValue(rail, out var breaker) ? breaker.HeldBecause : null;
        }
    }

    public void RecordSuccess(RailId rail)
    {
        lock (_lock)
        {
            var breaker = Get(rail);
            breaker.TrialInFlight = false;
            switch (StateOf(rail))
            {
                case BreakerState.Closed:
                    breaker.Failures = 0;
                    break;
                case BreakerState.HalfOpen when ++breaker.Successes >= options.CurrentValue.Breaker.SuccessThreshold:
                    breaker.OpenedAt = null;
                    breaker.Failures = 0;
                    breaker.Successes = 0;
                    breaker.FailedTrials = 0;
                    Transition(rail, BreakerState.HalfOpen, BreakerState.Closed, $"{options.CurrentValue.Breaker.SuccessThreshold} successful trials");
                    break;
            }
        }
    }

    public void RecordFailure(RailId rail, RailFailureKind kind)
    {
        lock (_lock)
        {
            var breaker = Get(rail);
            breaker.TrialInFlight = false;
            breaker.Failures++;
            var state = StateOf(rail);
            if (state == BreakerState.Open && breaker.OpenedAt is not null)
            {
                return; // Already open (a late answer from before it opened).
            }

            if (state == BreakerState.HalfOpen)
            {
                breaker.FailedTrials++;
                Open(breaker, rail, BreakerState.HalfOpen, $"trial failed ({Describe(kind)})");
            }
            else if (kind == RailFailureKind.Authentication || breaker.Failures >= options.CurrentValue.Breaker.FailureThreshold)
            {
                Open(breaker, rail, BreakerState.Closed, kind == RailFailureKind.Authentication
                    ? "credentials refused"
                    : $"{breaker.Failures} failures in a row");
            }
        }
    }

    /// <summary>How long the open rail waits before its next trial (payments.md §8.3).</summary>
    public TimeSpan CooldownOf(RailId rail)
    {
        lock (_lock)
        {
            return Cooldown(Get(rail).FailedTrials);
        }
    }

    /// <summary>
    /// Keeps the rail open until <see cref="Release"/>, whatever else happens: for a rail that isn't
    /// configured, or whose network hasn't been checked yet.
    /// </summary>
    public void Hold(RailId rail, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_lock)
        {
            Get(rail).HeldBecause = reason;
        }
    }

    public void Release(RailId rail)
    {
        lock (_lock)
        {
            Get(rail).HeldBecause = null;
        }
    }

    /// <summary>Turns the rail off for one developer for a while, for example when it rejects their account.</summary>
    public void RejectAccount(string developerId, RailId rail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(developerId);
        lock (_lock)
        {
            _rejections[(developerId, rail)] = time.GetUtcNow() + options.CurrentValue.Breaker.AccountRejectionTtl;
        }
    }

    public bool IsRejected(string developerId, RailId rail)
    {
        lock (_lock)
        {
            if (!_rejections.TryGetValue((developerId, rail), out var until))
            {
                return false;
            }

            if (time.GetUtcNow() < until)
            {
                return true;
            }

            _rejections.Remove((developerId, rail));
            return false;
        }
    }

    /// <summary>Takes the breaker transitions recorded since the last call, oldest first.</summary>
    public IReadOnlyList<BreakerTransition> DrainTransitions()
    {
        lock (_lock)
        {
            var drained = _transitions.ToList();
            _transitions.Clear();
            return drained;
        }
    }

    private bool IsKilled(RailId rail) =>
        options.CurrentValue.Rails.TryGetValue(rail.Value, out var settings) && settings.Disabled;

    private void Open(Breaker breaker, RailId rail, BreakerState from, string reason)
    {
        breaker.OpenedAt = time.GetUtcNow();
        breaker.Successes = 0;
        Transition(rail, from, BreakerState.Open, $"{reason}; next trial in {Cooldown(breaker.FailedTrials)}");
    }

    private void Transition(RailId rail, BreakerState from, BreakerState to, string reason)
    {
        if (_transitions.Count >= _maxPendingTransitions)
        {
            _transitions.Dequeue();
        }

        _transitions.Enqueue(new BreakerTransition(rail, from, to, reason, time.GetUtcNow()));
    }

    private TimeSpan Cooldown(int failedTrials)
    {
        var breaker = options.CurrentValue.Breaker;
        var cooldown = breaker.Cooldown;
        for (var i = 0; i < failedTrials && cooldown < breaker.MaxCooldown; i++)
        {
            cooldown *= 2;
        }

        return cooldown < breaker.MaxCooldown ? cooldown : breaker.MaxCooldown;
    }

    private static string Describe(RailFailureKind kind) => kind == RailFailureKind.Authentication ? "credentials refused" : "error or timeout";

    private BreakerState StateOf(RailId rail)
    {
        if (!_breakers.TryGetValue(rail, out var breaker) || (breaker.OpenedAt is null && breaker.HeldBecause is null))
        {
            return BreakerState.Closed;
        }

        if (breaker.HeldBecause is not null)
        {
            return BreakerState.Open;
        }

        return time.GetUtcNow() - breaker.OpenedAt >= Cooldown(breaker.FailedTrials)
            ? BreakerState.HalfOpen
            : BreakerState.Open;
    }

    private Breaker Get(RailId rail)
    {
        if (!_breakers.TryGetValue(rail, out var breaker))
        {
            breaker = new Breaker();
            _breakers[rail] = breaker;
        }

        return breaker;
    }

    private sealed class Breaker
    {
        public int Failures { get; set; }

        public int Successes { get; set; }

        public int FailedTrials { get; set; }

        public bool TrialInFlight { get; set; }

        public DateTimeOffset? OpenedAt { get; set; }

        public string? HeldBecause { get; set; }
    }
}
