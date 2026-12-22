namespace Freeside.Core.Catalog;

/// <summary>
/// A version of a title and its changelog (project.md §3.1). The builds for each OS carry the
/// same version label; this row holds what changed in it, shown on the store page and in owners'
/// libraries. The developer can edit the text; the version itself never changes.
/// </summary>
public sealed class TitleVersion
{
    public const int MaxChangelogLength = 20_000;

    private TitleVersion()
    {
        Version = "";
        Changelog = "";
    }

    public TitleVersion(Guid titleId, string version, string changelog, DateTimeOffset now)
    {
        if (titleId == Guid.Empty)
        {
            throw new ArgumentException("A version needs a title.", nameof(titleId));
        }

        // The same rules as a build's version label.
        _ = new Build(Guid.NewGuid(), titleId, BuildOs.Linux, version, new string('0', 64), 1, "x", now);
        TitleId = titleId;
        Version = version;
        Changelog = Text.Required(changelog, MaxChangelogLength, nameof(changelog));
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    public Guid TitleId { get; private set; }

    public string Version { get; private set; }

    /// <summary>Markdown, rendered with raw HTML disabled.</summary>
    public string Changelog { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public void Edit(string changelog, DateTimeOffset now)
    {
        Changelog = Text.Required(changelog, MaxChangelogLength, nameof(changelog));
        UpdatedAt = Text.Utc(now, nameof(now));
    }
}
