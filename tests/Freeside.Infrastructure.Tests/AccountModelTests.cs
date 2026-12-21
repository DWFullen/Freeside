using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Infrastructure.Tests;

/// <summary>
/// Identity picks its schema version from the host's services. Every way of building the context
/// must get version 3 (passkeys), or a host would run with a model the migrations don't match.
/// </summary>
public sealed class AccountModelTests
{
    [Fact]
    public void The_design_time_model_has_passkeys()
    {
        using var db = new FreesideDesignTimeDbContextFactory().CreateDbContext([]);

        Assert.Equal("user_passkeys", db.Model.FindEntityType(typeof(IdentityUserPasskey<Guid>))?.GetTableName());
    }

    [Fact]
    public void The_model_in_a_host_has_passkeys()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bitcoin:Network"] = "regtest",
            ["Database:ConnectionString"] = "Host=127.0.0.1;Port=1;Database=freeside;Username=app;Password=unused",
            ["Database:Authentication"] = "Password",
        }).Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddBitcoinNetwork()
            .AddFreesideDatabase();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var db = scope.ServiceProvider.GetRequiredService<FreesideDbContext>();

        Assert.Equal("user_passkeys", db.Model.FindEntityType(typeof(IdentityUserPasskey<Guid>))?.GetTableName());
    }
}
