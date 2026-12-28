using Freeside.Core.Uploads;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Uploads;

public static class UploadServiceCollectionExtensions
{
    /// <summary>
    /// Build uploads (#104): <see cref="BuildUploads"/>, and the quarantine store chosen by
    /// <c>Uploads:Adapter</c>. Without one, uploads are off. Requires the database, messaging and
    /// Data Protection. <paramref name="worker"/> adds the upkeep that rejects abandoned uploads.
    /// </summary>
    public static IServiceCollection AddFreesideUploads(this IServiceCollection services, IConfiguration configuration, bool worker = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<UploadOptions>().BindConfiguration(UploadOptions.SectionName).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<UploadOptions>, UploadOptionsValidator>());
        services.TryAddScoped<BuildUploads>();
        services.TryAddScoped<UploadReviews>();
        services.TryAddScoped<UploadChecks>();
        services.TryAddScoped<UploadPipeline>();
        services.TryAddScoped<UploadPromotion>();

        // Title media (#205) share the quarantine, the scanner and the review.
        services.TryAddScoped<Media.TitleMediaUploads>();
        services.TryAddScoped<Media.TitleMediaPipeline>();
        services.TryAddScoped<Media.TitleMediaServing>();
        if (worker)
        {
            services.AddHostedService<Media.TitleMediaPipelineService>();
            services.AddHostedService<UploadPromotionService>();
            services.AddHostedService<UploadMaintenance>();
            services.AddHostedService<UploadPipelineService>();
        }

        switch (configuration[$"{UploadOptions.SectionName}:Scanner"])
        {
            case UploadOptions.DefenderScanner:
                services.TryAddSingleton<IMalwareScanResults, DefenderScanResults>();
                break;
            case UploadOptions.FakeAdapter:
                Core.Fakes.FakeServiceCollectionExtensions.AddFake<IMalwareScanResults, FakeMalwareScanResults>(services);
                services.TryAddSingleton(provider => (FakeMalwareScanResults)provider.GetRequiredService<IMalwareScanResults>());
                break;
        }
        switch (configuration[$"{UploadOptions.SectionName}:Adapter"])
        {
            case UploadOptions.AzureAdapter:
                services.TryAddSingleton<IQuarantineStore, AzureQuarantineStore>();
                break;
            case UploadOptions.FakeAdapter:
                Core.Fakes.FakeServiceCollectionExtensions.AddFake<IQuarantineStore, FakeQuarantineStore>(services);
                services.TryAddSingleton(provider => (FakeQuarantineStore)provider.GetRequiredService<IQuarantineStore>());
                break;
        }

        return services;
    }
}

/// <summary>The worker's upload upkeep: hourly, rejects uploads left unfinished and deletes their blocks.</summary>
internal sealed partial class UploadMaintenance(IServiceScopeFactory scopes, TimeProvider time, Microsoft.Extensions.Logging.ILogger<UploadMaintenance> logger) : Microsoft.Extensions.Hosting.BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<BuildUploads>().AbandonStaleAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(TimeSpan.FromHours(1), time, stoppingToken).ConfigureAwait(false);
        }
    }

    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "The upload upkeep pass failed.")]
    private static partial void LogFailed(Microsoft.Extensions.Logging.ILogger logger, Exception exception);
}
