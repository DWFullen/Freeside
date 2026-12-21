using Microsoft.Extensions.Options;

namespace Freeside.Core.Fees;

/// <summary>The <c>Fees</c> configuration section.</summary>
public sealed class FeeOptions
{
    public const string SectionName = "Fees";

    public const string FakeAdapter = "Fake";

    /// <summary>
    /// <c>Fees:RevenueShareBps</c>: the platform's share of each sale in basis points (project.md D1:
    /// 12%). Locked onto each order when it is created.
    /// </summary>
    public int RevenueShareBps { get; set; } = 1200;

    /// <summary>
    /// <c>Fees:Collector:Adapter</c>: <c>Fake</c> (regtest only) or unset (no fee collection). The
    /// real adapter needs an ACH provider (docs/plans/placeholders.md, ach-provider).
    /// </summary>
    public CollectorOptions Collector { get; set; } = new();

    public sealed class CollectorOptions
    {
        public string? Adapter { get; set; }
    }
}

internal sealed class FeeOptionsValidator : IValidateOptions<FeeOptions>
{
    public ValidateOptionsResult Validate(string? name, FeeOptions options)
    {
        var failures = new List<string>();
        if (!string.IsNullOrEmpty(options.Collector.Adapter) && options.Collector.Adapter != FeeOptions.FakeAdapter)
        {
            failures.Add($"Fees:Collector:Adapter must be '{FeeOptions.FakeAdapter}' or unset. The real ACH adapter doesn't exist yet (docs/plans/placeholders.md, ach-provider).");
        }

        if (options.RevenueShareBps is < 0 or > 10_000)
        {
            failures.Add("Fees:RevenueShareBps must be between 0 and 10000.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
