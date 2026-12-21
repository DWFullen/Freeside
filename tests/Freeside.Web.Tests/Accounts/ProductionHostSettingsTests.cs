using System.Net.Mail;
using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Accounts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Tests.Accounts;

/// <summary>
/// The canonical host is permanent (D18, ADR 0011): the passkey RP ID and the email sending domain
/// in the committed Production settings must stay <c>freesidegames.com</c>.
/// </summary>
public sealed class ProductionHostSettingsTests
{
    private const string _canonicalHost = "freesidegames.com";

    [Fact]
    public void Web_production_settings_use_the_canonical_host_and_pass_validation_on_mainnet()
    {
        var auth = Load("src/Freeside.Web/appsettings.Production.json").GetSection(AuthOptions.SectionName).Get<AuthOptions>();

        Assert.NotNull(auth);
        Assert.Equal($"https://{_canonicalHost}", auth.PublicOrigin);
        Assert.Equal(_canonicalHost, auth.Passkeys.ServerDomain);

        var validator = new AuthOptionsValidator(Options.Create(new BitcoinOptions { Network = "mainnet" }));
        var result = validator.Validate(Options.DefaultName, auth);
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Worker_production_settings_send_email_from_the_canonical_host()
    {
        var from = Load("src/Freeside.Worker/appsettings.Production.json")["Email:From"];

        Assert.True(MailAddress.TryCreate(from, out var address), $"Email:From is not an address: '{from}'");
        Assert.Equal(_canonicalHost, address.Host);
    }

    private static IConfigurationRoot Load(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Freeside.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return new ConfigurationBuilder().AddJsonFile(Path.Combine(dir.FullName, relativePath), optional: false).Build();
    }
}
