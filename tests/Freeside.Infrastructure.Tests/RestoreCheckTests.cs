using Azure.Core;
using Freeside.Infrastructure.Database;
using Freeside.Infrastructure.Ledger;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Freeside.Infrastructure.Tests;

/// <summary>The restore drill's check (#124): fingerprints as of a restore point, and the comparison.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class RestoreCheckTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task AppendAsync()
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        await new EfLedgerWriter(db).AppendAsync(LedgerEntries.Valid(Guid.NewGuid().ToString("N")), Ct);
    }

    [Fact]
    public async Task Rows_after_the_restore_point_do_not_change_its_fingerprint_and_rows_before_it_do()
    {
        await AppendAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.MigratorConnectionString);
        var asOf = await PostgresFixture.ScalarAsync<DateTime>(postgres.SuperuserConnectionString, "SELECT now()");
        var before = await RestoreCheck.FingerprintAsync(dataSource, asOf, Ct);

        await AppendAsync();
        Assert.Equal(before, await RestoreCheck.FingerprintAsync(dataSource, asOf, Ct));

        var later = await RestoreCheck.FingerprintAsync(dataSource, DateTimeOffset.UtcNow.AddMinutes(1), Ct);
        Assert.Equal(before.LedgerRows + 1, later.LedgerRows);
        Assert.NotEqual(before.LedgerSha256, later.LedgerSha256);
        Assert.Equal(64, before.LedgerSha256.Length);
        Assert.True(before.Migrations > 0);
    }

    [Fact]
    public async Task The_check_passes_when_both_sides_match_and_needs_its_settings()
    {
        var host = new NpgsqlConnectionStringBuilder(postgres.MigratorConnectionString).Host!;
        var output = new StringWriter();

        Assert.Equal(0, await Check(DateTimeOffset.UtcNow, host).RunAsync(output, Ct));
        Assert.Contains("ok    the restored database matches", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Password", output.ToString(), StringComparison.OrdinalIgnoreCase);

        // With no restore point given, the restored copy's newest ledger row is the point.
        Assert.Equal(0, await Check(null, host).RunAsync(new StringWriter(), Ct));
        Assert.Equal(1, await Check(DateTimeOffset.UtcNow, "evil;Password=x").RunAsync(new StringWriter(), Ct));
    }

    private RestoreCheck Check(DateTimeOffset? asOf, string restoredHost)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => NpgsqlDataSource.Create(postgres.MigratorConnectionString));
        services.AddKeyedSingleton<TokenCredential>(DatabaseServiceCollectionExtensions.TokenCredentialKey, (_, _) => throw new InvalidOperationException("No Entra in tests."));
        var provider = services.BuildServiceProvider();
        return new RestoreCheck(
            provider,
            Options.Create(new DatabaseOptions { ConnectionString = postgres.MigratorConnectionString, Authentication = "Password" }),
            Options.Create(new RestoreCheckOptions { AsOf = asOf, RestoredHost = restoredHost }));
    }
}
