using System.Globalization;
using System.Text;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Catalog;

/// <summary>What the automated metadata checks found before listing (#78; project.md §5).</summary>
/// <param name="Missing">Store-page fields still empty, in words the developer reads.</param>
/// <param name="CollidesWith">Another developer's title whose name is the same or nearly so, if any.</param>
/// <param name="Review">The latest review of this name: <see cref="TitleCuration.Flagged"/>, <see cref="TitleCuration.Cleared"/>, <see cref="TitleCuration.Rejected"/> or null.</param>
/// <param name="ReviewReason">The operator's reason, for a rejection.</param>
public sealed record CurationResult(IReadOnlyList<string> Missing, string? CollidesWith, string? Review, string? ReviewReason)
{
    public bool Complete => Missing.Count == 0;
}

/// <summary>
/// Automated metadata curation (#78; project.md §5, content-standards.md). Completeness: summary,
/// description, system requirements, a published build, and content descriptors for Mature or
/// Adult titles. Collision: a name that normalizes to, or within a letter or two of, another
/// developer's listed title goes to an operator, who clears or rejects it. Being mature or adult
/// is never a reason to refuse (P10): adult titles still go to the holding queue (§0.4). Image
/// collisions wait for title media (#205). Automation can't confirm the developer owns the IP, so
/// listing records their ownership attestation under the agreement.
/// </summary>
public static class TitleCuration
{
    public const string SubjectType = "title";
    public const string Flagged = "title.curation-flagged";
    public const string Cleared = "title.curation-cleared";
    public const string Rejected = "title.curation-rejected";
    public const string Attested = "title.ownership-attested";

    public static async Task<CurationResult> CheckAsync(FreesideDbContext db, Title title, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(title);
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(title.Summary))
        {
            missing.Add("a summary");
        }

        if (string.IsNullOrWhiteSpace(title.Description))
        {
            missing.Add("a description");
        }

        if (string.IsNullOrWhiteSpace(title.SystemRequirements))
        {
            missing.Add("system requirements");
        }

        if (title.Classification is ContentClassification.Mature or ContentClassification.Adult && title.ContentDescriptors.Count == 0)
        {
            missing.Add("content descriptors (for a Mature or Adult title)");
        }

        if (!await db.Builds.AnyAsync(b => b.TitleId == title.Id, cancellationToken).ConfigureAwait(false))
        {
            missing.Add("a published build");
        }

        var name = Normalize(title.Name);
        var others = await db.Titles.AsNoTracking()
            .Where(t => t.DeveloperId != title.DeveloperId && t.FirstListedAt != null)
            .Select(t => t.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var collides = others.FirstOrDefault(other => Similar(name, Normalize(other)));

        var subject = title.Id.ToString("D");
        var last = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == SubjectType && e.SubjectId == subject && (e.EntryType == Flagged || e.EntryType == Cleared || e.EntryType == Rejected) && e.NextState == name)
            .OrderByDescending(e => e.Id)
            .Select(e => new { e.EntryType, e.Reason })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return new CurationResult(missing, collides, last?.EntryType, last?.Reason);
    }

    /// <summary>Lowercase letters and digits only, accents removed, a leading "the" dropped.</summary>
    public static string Normalize(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var builder = new StringBuilder(name.Length);
        foreach (var c in name.Normalize(NormalizationForm.FormKD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
            else if (builder.Length > 0 && builder[^1] != ' ')
            {
                builder.Append(' ');
            }
        }

        var words = builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(words.Length > 1 && words[0] == "the" ? words.Skip(1) : words);
    }

    /// <summary>The same name, or one or two edits apart once names are long enough for that to mean something.</summary>
    public static bool Similar(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        var allowed = Math.Min(a.Length, b.Length) switch
        {
            >= 12 => 2,
            >= 6 => 1,
            _ => 0,
        };
        return Math.Abs(a.Length - b.Length) <= allowed && Distance(a, b) <= allowed;
    }

    internal static LedgerEntry Entry(Title title, string type, string next, string actor, string? reason, string correlationId, DateTimeOffset now) => new()
    {
        OccurredAt = now,
        EntryType = type,
        SubjectType = SubjectType,
        SubjectId = title.Id.ToString("D"),
        NextState = next,
        Source = "curation",
        Actor = actor,
        Reason = reason is { Length: > LedgerEntry.MaxReasonLength } ? reason[..LedgerEntry.MaxReasonLength] : reason,
        CorrelationId = correlationId,
    };

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
