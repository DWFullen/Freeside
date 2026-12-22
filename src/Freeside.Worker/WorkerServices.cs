using Freeside.Core.Bitcoin;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Artifacts;
using Freeside.Infrastructure.Catalog;
using Freeside.Infrastructure.Database;
using Freeside.Infrastructure.Dmca;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Observability;
using Freeside.Infrastructure.Operations;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Payouts.Signed;
using Freeside.Infrastructure.Receipts;
using Freeside.Infrastructure.Refunds;
using Freeside.Infrastructure.Security;
using Freeside.Infrastructure.Tax;
using Freeside.Infrastructure.Uploads;

namespace Freeside.Worker;

/// <summary>
/// The worker's composition root, shared by <c>Program</c> and the tests.
/// </summary>
public static class WorkerServices
{
    public static IServiceCollection Configure(IServiceCollection services, IConfiguration configuration)
    {
        services.AddBitcoinNetwork();
        services.AddFreesideTelemetry(configuration, "freeside-worker");
        services.AddFreesidePayments(configuration);
        services.AddFreesideFees(configuration);
        services.AddFreesideDatabase();
        services.AddFreesideQueueProcessors();
        services.AddFreesidePaymentRails();
        services.AddFreesideStoreProvisioning();
        services.AddFreesideLnurlPolling();
        services.AddFreesideDataProtection(configuration);
        services.AddFreesideEmail();
        services.AddFreesideSignedPayouts(configuration, watch: true);
        services.AddFreesideFeeAccounts(schedule: true);
        services.AddFreesideUploads(configuration, worker: true);
        services.AddFreesideArtifactPublishing(configuration);
        services.AddFreesideCatalogMonitoring();
        services.AddFreesideRefundWorker();
        services.AddFreesideReceipts(configuration, worker: true);
        services.AddFreesideSalesTaxReport(worker: true);
        services.AddFreesideReconciliation(worker: true);
        services.AddFreesideReviewQueue(worker: true);
        services.AddFreesideDmca(worker: true);
        services.AddHostedService<StartupLogger>();
        return services;
    }
}
