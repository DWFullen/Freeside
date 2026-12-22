using Azure.Storage.Blobs;
using Freeside.Core.Uploads;
using Freeside.Infrastructure.Uploads;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Uploads;

/// <summary>Reading Defender for Storage's blob index tags (#106), against Azurite.</summary>
[Collection(nameof(AzuriteStorage))]
public sealed class DefenderScanResultsTests(AzuriteFixture azurite)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("No threats found", ScanOutcome.Clean)]
    [InlineData("Malicious", ScanOutcome.Malicious)]
    [InlineData("Error", ScanOutcome.Failed)]
    [InlineData("Not scanned", ScanOutcome.Failed)]
    [InlineData("Something new", ScanOutcome.Failed)]
    public async Task Each_result_tag_maps_to_an_outcome_and_unknown_ones_fail_closed(string tag, ScanOutcome outcome)
    {
        var blob = await BlobAsync();
        await blob.SetTagsAsync(new Dictionary<string, string>
        {
            [DefenderScanResults.ResultTag] = tag,
            [DefenderScanResults.TimeTag] = "2026-12-22 01:02:03Z",
        }, cancellationToken: Ct);

        var verdict = await Scanner().GetAsync(blob.Name, Ct);

        Assert.Equal(outcome, verdict.Outcome);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 1, 2, 3, TimeSpan.Zero), verdict.ScannedAt);
    }

    [Fact]
    public async Task No_tag_yet_is_pending_and_a_missing_blob_is_treated_as_malicious()
    {
        var blob = await BlobAsync();

        Assert.Equal(ScanOutcome.Pending, (await Scanner().GetAsync(blob.Name, Ct)).Outcome);
        Assert.Equal(ScanOutcome.Malicious, (await Scanner().GetAsync("uploads/never-there", Ct)).Outcome);
    }

    private DefenderScanResults Scanner() =>
        new(Options.Create(new UploadOptions { Adapter = UploadOptions.AzureAdapter, Azure = new() { ConnectionString = azurite.ConnectionString, Container = "quarantine-scan" } }));

    private async Task<BlobClient> BlobAsync()
    {
        var container = new BlobContainerClient(azurite.ConnectionString, "quarantine-scan");
        await container.CreateIfNotExistsAsync(cancellationToken: Ct);
        var blob = container.GetBlobClient("uploads/" + Guid.NewGuid().ToString("N"));
        await blob.UploadAsync(BinaryData.FromBytes([1, 2, 3]), Ct);
        return blob;
    }
}
