using System.Text.Json;
using Freeside.Core.Bitcoin;
using Freeside.Core.Messaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payouts;

/// <summary>Creates the BTCPay store for a submitted payout key, in the worker (#83).</summary>
internal sealed class ProvisionOnchainStoreJob(
    BtcpayStoreProvisioner provisioner,
    IDataProtectionProvider dataProtection,
    IOptions<BitcoinOptions> bitcoin) : IJobHandler
{
    public const string Type = "payouts.provision-onchain-store";

    /// <summary>Data Protection purpose for the key while it waits in the job queue.</summary>
    public const string PayloadPurpose = "Freeside.Payouts.ProvisionJob.v1";

    public string JobType => Type;

    public async Task HandleAsync(WorkItem job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var payload = JsonSerializer.Deserialize<Payload>(job.Payload)
            ?? throw new InvalidOperationException($"Job {job.Id} has no payload.");
        var descriptor = dataProtection.CreateProtector(PayloadPurpose).Unprotect(payload.Descriptor);
        var key = OnchainPayoutKey.Parse(descriptor, bitcoin.Value.GetNetwork());
        await provisioner.ProvisionAsync(payload.DeveloperId, key, job.CorrelationId ?? $"job-{job.Id}", cancellationToken).ConfigureAwait(false);
    }

    internal sealed record Payload(Guid DeveloperId, string Descriptor);
}
