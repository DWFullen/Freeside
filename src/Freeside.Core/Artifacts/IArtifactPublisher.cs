namespace Freeside.Core.Artifacts;

public enum PublishOutcome
{
    /// <summary>The bytes were written at the artifact's content address.</summary>
    Published = 1,

    /// <summary>An object with this hash was already there, so it was reused, never overwritten.</summary>
    AlreadyPresent = 2,

    /// <summary>The bytes read weren't the expected hash or size; nothing was written.</summary>
    HashMismatch = 3,
}

public sealed record PublishResult(PublishOutcome Outcome, string? Detail = null);

/// <summary>
/// Writes verified builds to delivery storage at <c>sha256/{hex}</c> (#108, ADR 0004). Never
/// overwrites: an object already at that address is reused. The hash is checked while the bytes
/// stream, and an object only becomes visible once they matched (AGENTS.md §5.2). Worker only:
/// it holds write credentials the web tier doesn't.
/// </summary>
public interface IArtifactPublisher
{
    /// <summary>Whether an object of <paramref name="size"/> bytes is at <paramref name="sha256"/>'s address.</summary>
    Task<bool> ExistsAsync(string sha256, long size, CancellationToken cancellationToken = default);

    Task<PublishResult> PublishAsync(string sha256, long size, Stream content, CancellationToken cancellationToken = default);
}
