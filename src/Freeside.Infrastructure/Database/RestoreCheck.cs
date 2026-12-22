using System.Globalization;
using System.Text.RegularExpressions;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Freeside.Infrastructure.Database;

/// <summary>Settings for <see cref="RestoreCheck"/> (<c>RestoreCheck</c>).</summary>
public sealed class RestoreCheckOptions
{
    public const string SectionName = "RestoreCheck";

    /// <summary>
    /// The restore point. Only rows recorded at or before it are compared. Left unset, it is the
    /// restored copy's newest ledger row, which is how the drill job runs.
    /// </summary>
    public DateTimeOffset? AsOf { get; set; }

    /// <summary>The restored server's host name; the rest of the connection is the live database's.</summary>
    public string? RestoredHost { get; set; }
}

/// <summary>What a restore must reproduce up to its restore point. Counts and a hash only: no row data.</summary>
public sealed record DatabaseFingerprint(
    int Migrations, string LatestMigration, long LedgerRows, string LedgerSha256, long Orders, long Entitlements, long Receipts, long Accounts);

/// <summary>
/// The database restore drill's check (#124; AGENTS.md §7.5): the worker's <c>check-restore</c>
/// command, run as the restore-check job under the migrator identity. It fingerprints the live database and the restored copy as of
/// the restore point and exits 0 only if they match. The ledger is compared row by row through a
/// SHA-256 over every entry's ID, idempotency key, type, states and amounts in ID order, so a
/// restore missing or changing any ledger row fails. It prints counts and the hash, never rows.
/// </summary>
public sealed partial class RestoreCheck(IServiceProvider services, IOptions<DatabaseOptions> database, IOptions<RestoreCheckOptions> options)
{
    public const string CommandName = "check-restore";

    public async Task<int> RunAsync(TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.RestoredHost) || !HostName().IsMatch(settings.RestoredHost))
        {
            await output.WriteLineAsync("FAIL  RestoreCheck:RestoredHost (a plain host name) is required").ConfigureAwait(false);
            return 1;
        }

        var live = services.GetRequiredService<NpgsqlDataSource>();
        var restoredOptions = new DatabaseOptions
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(database.Value.ConnectionString) { Host = settings.RestoredHost }.ConnectionString,
            Authentication = database.Value.Authentication,
            ManagedIdentityClientId = database.Value.ManagedIdentityClientId,
        };
        await using var restored = FreesideDataSource.Create(
            restoredOptions,
            () => services.GetRequiredKeyedService<TokenCredential>(DatabaseServiceCollectionExtensions.TokenCredentialKey),
            services.GetService<ILoggerFactory>());

        var point = settings.AsOf ?? await NewestLedgerRowAsync(restored, cancellationToken).ConfigureAwait(false);
        var expected = await FingerprintAsync(live, point, cancellationToken).ConfigureAwait(false);
        var actual = await FingerprintAsync(restored, point, cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync($"info  as of {point.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}").ConfigureAwait(false);
        await output.WriteLineAsync($"info  live     {Describe(expected)}").ConfigureAwait(false);
        await output.WriteLineAsync($"info  restored {Describe(actual)}").ConfigureAwait(false);
        if (expected != actual)
        {
            await output.WriteLineAsync("FAIL  the restored database differs from the live one at the restore point").ConfigureAwait(false);
            return 1;
        }

        await output.WriteLineAsync("ok    the restored database matches the live one at the restore point").ConfigureAwait(false);
        return 0;
    }

    /// <summary>The fingerprint of <paramref name="dataSource"/> up to <paramref name="asOf"/>.</summary>
    public static async Task<DatabaseFingerprint> FingerprintAsync(NpgsqlDataSource dataSource, DateTimeOffset asOf, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using var command = dataSource.CreateCommand("""
            SELECT
                (SELECT count(*)::int FROM "__EFMigrationsHistory"),
                (SELECT coalesce(max(migration_id), '') FROM "__EFMigrationsHistory"),
                (SELECT count(*) FROM ledger_entries WHERE recorded_at <= @asOf),
                (SELECT encode(sha256(convert_to(coalesce(string_agg(
                    concat_ws('|', id, idempotency_key, entry_type, subject_type, subject_id, previous_state, next_state, amount_msat, fiat_amount_minor, fiat_currency),
                    E'\n' ORDER BY id), ''), 'UTF8')), 'hex')
                 FROM ledger_entries WHERE recorded_at <= @asOf),
                (SELECT count(*) FROM orders WHERE created_at <= @asOf),
                (SELECT count(*) FROM entitlements WHERE created_at <= @asOf),
                (SELECT count(*) FROM receipts WHERE issued_at <= @asOf),
                (SELECT count(*) FROM users WHERE created_at <= @asOf)
            """);
        command.Parameters.AddWithValue("asOf", asOf);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new DatabaseFingerprint(
            reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
            reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7));
    }

    private static async Task<DateTimeOffset> NewestLedgerRowAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT coalesce(max(recorded_at), 'epoch'::timestamptz) FROM ledger_entries");
        var newest = (DateTime)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        return new DateTimeOffset(DateTime.SpecifyKind(newest, DateTimeKind.Utc));
    }

    private static string Describe(DatabaseFingerprint f) =>
        $"migrations {f.Migrations} ({f.LatestMigration}), ledger {f.LedgerRows} rows sha256 {f.LedgerSha256}, orders {f.Orders}, entitlements {f.Entitlements}, receipts {f.Receipts}, accounts {f.Accounts}";

    [GeneratedRegex("^[a-z0-9]([a-z0-9.-]{0,251}[a-z0-9])?$")]
    private static partial Regex HostName();
}
