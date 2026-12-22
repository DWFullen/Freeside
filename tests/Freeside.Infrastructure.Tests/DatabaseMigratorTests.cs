using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Database;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Freeside.Infrastructure.Tests;

/// <summary>
/// The worker's <c>migrate</c> command (#40) on a fresh database, the way the Azure job runs it:
/// a migrator that is no superuser but may create roles and owns the database (an Entra admin in
/// Azure), and app logins that exist but belong to no group yet.
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class DatabaseMigratorTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_fresh_database_gets_roles_memberships_and_every_migration_and_a_second_run_changes_nothing()
    {
        var (connectionString, web, worker) = await FreshDatabaseAsync();

        var (code, output) = await RunAsync(connectionString, web, worker);

        Assert.Equal(0, code);
        Assert.Contains("joined freeside_migrator", output, StringComparison.Ordinal);
        Assert.Contains($"{web} joined freeside_app", output, StringComparison.Ordinal);
        Assert.Contains($"{worker} joined freeside_app", output, StringComparison.Ordinal);
        Assert.Contains("_InitialLedger", output, StringComparison.Ordinal);
        Assert.True(await PostgresFixture.ScalarAsync<bool>(postgres.SuperuserConnectionString, $"SELECT pg_has_role('{web}', 'freeside_app', 'MEMBER')"));
        Assert.Equal("freeside_migrator", await PostgresFixture.ScalarAsync<string>(connectionString, "SELECT tableowner::text FROM pg_tables WHERE tablename = 'ledger_entries'"));

        var (again, secondOutput) = await RunAsync(connectionString, web, worker);

        Assert.Equal(0, again);
        Assert.Equal("ok    no pending migrations", secondOutput.Trim());
    }

    [Fact]
    public async Task An_app_principal_that_is_not_a_plain_role_name_fails_before_touching_the_database()
    {
        var (connectionString, web, _) = await FreshDatabaseAsync();

        var (code, output) = await RunAsync(connectionString, web, "x\"; DROP TABLE y; --");

        Assert.Equal(1, code);
        Assert.StartsWith("FAIL", output, StringComparison.Ordinal);
        Assert.False(await PostgresFixture.ScalarAsync<bool>(connectionString, "SELECT EXISTS (SELECT FROM pg_tables WHERE tablename = '__EFMigrationsHistory')"));
    }

    private async Task<(string ConnectionString, string Web, string Worker)> FreshDatabaseAsync()
    {
        var id = Guid.NewGuid().ToString("N")[..10];
        var database = "mig_" + id;
        var migrator = "migrator-" + id;
        var web = "id-web-" + id;
        var worker = "id-worker-" + id;
        var password = Guid.NewGuid().ToString("N");

        await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString, $"""
            CREATE ROLE "{migrator}" LOGIN CREATEROLE PASSWORD '{password}';
            CREATE ROLE "{web}" LOGIN;
            CREATE ROLE "{worker}" LOGIN;
            """);
        // The group roles exist cluster-wide from the fixture; the migrator needs admin on them to
        // grant memberships, as the role's creator has in Azure.
        await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString, $"""
            GRANT freeside_migrator, freeside_app TO "{migrator}" WITH ADMIN OPTION, INHERIT FALSE, SET FALSE;
            """);
        await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString, $"""CREATE DATABASE {database} OWNER "{migrator}" """);

        var connectionString = new NpgsqlConnectionStringBuilder(postgres.SuperuserConnectionString)
        {
            Database = database,
            Username = migrator,
            Password = password,
        }.ConnectionString;
        return (connectionString, web, worker);
    }

    private static async Task<(int Code, string Output)> RunAsync(string connectionString, params string[] principals)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var settings = new Dictionary<string, string?>
        {
            ["Bitcoin:Network"] = "regtest",
            ["Database:ConnectionString"] = connectionString,
            ["Database:Authentication"] = "Password",
        };
        for (var i = 0; i < principals.Length; i++)
        {
            settings[$"Migrations:AppPrincipals:{i}"] = principals[i];
        }

        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddBitcoinNetwork().AddFreesideDatabase();
        builder.Services.AddOptions<MigrationOptions>().BindConfiguration(MigrationOptions.SectionName);
        builder.Services.AddSingleton<DatabaseMigrator>();
        using var host = builder.Build();

        using var output = new StringWriter();
        var code = await host.Services.GetRequiredService<DatabaseMigrator>().RunAsync(output, Ct);
        return (code, output.ToString());
    }
}
