using Freeside.Core.Email;
using Freeside.Core.Messaging;
using Freeside.Infrastructure.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Accounts;

public static class AccountServiceCollectionExtensions
{
    /// <summary>
    /// Accounts for the web host: Identity's user manager and sign-in manager on our tables, with
    /// passwordless sign-in only (email links and passkeys), and <see cref="LoginLinkService"/>.
    /// The host adds the authentication cookies. Requires <c>AddFreesideDatabase</c>,
    /// <c>AddFreesideMessaging</c> and <c>AddFreesideDataProtection</c>.
    /// </summary>
    public static IServiceCollection AddFreesideAccounts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AuthOptions>()
            .BindConfiguration(AuthOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AuthOptions>, AuthOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);

        services.AddIdentityCore<FreesideUser>(options =>
            {
                FreesideDbContextOptions.ConfigureIdentityStores(options);
                options.User.RequireUniqueEmail = true;
                options.SignIn.RequireConfirmedAccount = false;
            })
            .AddEntityFrameworkStores<FreesideDbContext>()
            .AddSignInManager();
        services.Replace(ServiceDescriptor.Scoped<IUserValidator<FreesideUser>, FreesideUserValidator>());

        services.AddOptions<IdentityPasskeyOptions>().Configure<IOptions<AuthOptions>>((passkeys, auth) =>
        {
            var settings = auth.Value;
            passkeys.ServerDomain = settings.Passkeys.ServerDomain;

            // Discoverable credentials with user verification: a passkey is a whole sign-in on its own.
            passkeys.ResidentKeyRequirement = "required";
            passkeys.UserVerificationRequirement = "required";

            // Only our own origin, exactly, and never inside someone else's frame.
            passkeys.ValidateOrigin = context => ValueTask.FromResult(
                !context.CrossOrigin
                && Uri.TryCreate(context.Origin, UriKind.Absolute, out var origin)
                && origin.Equals(settings.GetPublicOrigin()));
        });

        services.TryAddScoped<LoginLinkService>();
        services.TryAddScoped<AccountNotices>();
        services.TryAddScoped<AccountDeletion>();
        return services;
    }

    /// <summary>
    /// Email for the worker: <see cref="IEmailSender"/> over SMTP or Azure Communication Services (<c>Email:Adapter</c>) and the outbox handler that sends
    /// login links, and the daily privacy retention pass. Requires <c>AddFreesideQueueProcessors</c> and <c>AddFreesideDataProtection</c>.
    /// </summary>
    public static IServiceCollection AddFreesideEmail(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<EmailOptions>()
            .BindConfiguration(EmailOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<EmailOptions>, EmailOptionsValidator>());
        services.TryAddSingleton<SmtpEmailSender>();
        services.TryAddSingleton<AcsEmailSender>();
        services.TryAddSingleton<IEmailSender>(provider =>
            provider.GetRequiredService<IOptions<EmailOptions>>().Value.Adapter == EmailAdapter.Acs
                ? provider.GetRequiredService<AcsEmailSender>()
                : provider.GetRequiredService<SmtpEmailSender>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, LoginLinkEmailHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, AccountNoticeEmailHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, Payments.RailSwitchedEmailHandler>());

        // The retention schedule's database part (#127, privacy.md §3), daily.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<PrivacyRetention>();
        services.AddHostedService<PrivacyRetentionService>();
        return services;
    }
}
