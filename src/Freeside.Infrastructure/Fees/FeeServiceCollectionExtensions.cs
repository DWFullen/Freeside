using Freeside.Core.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Fees;

public static class FeeServiceCollectionExtensions
{
    /// <summary>
    /// Fee accounts, mandates, debits and pauses (#109 to #113). <paramref name="schedule"/> adds the
    /// debit scheduler and the fee emails (the worker). Debits need <c>IFeeCollector</c>: without
    /// one, fees accrue and nothing is debited or paused (P8).
    /// </summary>
    public static IServiceCollection AddFreesideFeeAccounts(this IServiceCollection services, bool schedule = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<FeeDebitOptions>().BindConfiguration(FeeDebitOptions.SectionName);
        services.TryAddScoped<FeeAccounts>();
        services.TryAddScoped<SalesPauses>();
        services.TryAddScoped<FeeDebits>();
        services.AddOptions<FeePoolOptions>().BindConfiguration(FeePoolOptions.SectionName).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FeePoolOptions>, FeePoolOptionsValidator>());
        services.TryAddScoped<FeeStanding>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Core.Payments.IPaymentObserver, FeeStandingObserver>());
        if (schedule)
        {
            services.AddHostedService<FeeDebitScheduler>();
            services.AddOptions<Accounts.AuthOptions>().BindConfiguration(Accounts.AuthOptions.SectionName);
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, DebitAnnouncedEmailHandler>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, DebitReturnedEmailHandler>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, SalesPausedEmailHandler>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, PoolLowEmailHandler>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, FeeStandingReviewHandler>());
        }

        return services;
    }
}
