using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Freeside.Infrastructure;

/// <summary>One place for provider settings, so the runtime and design-time models match.</summary>
internal static class FreesideDbContextOptions
{
    /// <summary>The Identity schema version: 3 adds passkeys.</summary>
    public static readonly Version IdentitySchemaVersion = IdentitySchemaVersions.Version3;

    // Identity reads the schema version from the application service provider. Contexts built
    // outside a host (design time, tests) get this one, so every model includes passkeys.
    private static readonly IServiceProvider _identitySchemaServices = new ServiceCollection()
        .Configure<IdentityOptions>(options => options.Stores.SchemaVersion = IdentitySchemaVersion)
        .BuildServiceProvider();

    public static void ConfigureIdentityStores(IdentityOptions options) => options.Stores.SchemaVersion = IdentitySchemaVersion;

    public static void Configure(DbContextOptionsBuilder builder, NpgsqlDataSource dataSource) =>
        builder.UseNpgsql(dataSource).UseSnakeCaseNamingConvention();

    public static void Configure(DbContextOptionsBuilder builder, string connectionString) =>
        builder.UseNpgsql(connectionString).UseSnakeCaseNamingConvention().UseApplicationServiceProvider(_identitySchemaServices);
}
