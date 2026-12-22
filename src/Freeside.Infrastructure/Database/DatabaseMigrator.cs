using System.Text.RegularExpressions;
using Azure.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Freeside.Infrastructure.Database;

/// <summary>The <c>Migrations</c> section, read only by the worker's <c>migrate</c> command.</summary>
public sealed class MigrationOptions
{
    public const string SectionName = "Migrations";

    /// <summary>
    /// The database roles of the web and worker hosts (their managed identities' names in Azure).
    /// Each is made a member of <c>freeside_app</c>, and created first as an Entra principal when
    /// the migrator itself signs in with Entra.
    /// </summary>
    public List<string> AppPrincipals { get; set; } = [];
}

/// <summary>
/// The worker's <c>migrate</c> command (#40), run as a Container Apps job under the migrator
/// identity, which is a Postgres Entra administrator. In order, and safe to run again:
/// <list type="number">
/// <item>with Entra, creates each app principal's role in the <c>postgres</c> database
/// (<c>pgaadauth_create_principal</c>, no admin rights for it);</item>
/// <item>runs <see cref="DatabaseBootstrap.RolesSql"/> and makes the migrator a member of
/// <c>freeside_migrator</c> and each app principal a member of <c>freeside_app</c>;</item>
/// <item>applies the pending EF Core migrations, which take EF's migration lock.</item>
/// </list>
/// The web and worker hosts never migrate (<see cref="DatabaseServiceCollectionExtensions.AddFreesideDatabase"/>).
/// </summary>
public sealed partial class DatabaseMigrator
{
    public const string CommandName = "migrate";

    private readonly IServiceProvider _services;
    private readonly DatabaseOptions _database;
    private readonly MigrationOptions _migrations;
    private readonly ILoggerFactory? _loggerFactory;

    public DatabaseMigrator(IServiceProvider services, IOptions<DatabaseOptions> database, IOptions<MigrationOptions> migrations)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(migrations);
        _services = services;
        _database = database.Value;
        _migrations = migrations.Value;
        _loggerFactory = services.GetService<ILoggerFactory>();
    }

    /// <summary>Runs every step and writes one line per change. Returns 0 on success.</summary>
    public async Task<int> RunAsync(TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        foreach (var principal in _migrations.AppPrincipals)
        {
            if (!RoleName().IsMatch(principal))
            {
                await output.WriteLineAsync("FAIL  Migrations:AppPrincipals holds a name that isn't a plain role name").ConfigureAwait(false);
                return 1;
            }
        }

        if (_database.GetAuthentication() == DatabaseAuthentication.EntraManagedIdentity)
        {
            await CreateEntraPrincipalsAsync(output, cancellationToken).ConfigureAwait(false);
        }

        var dataSource = _services.GetRequiredService<NpgsqlDataSource>();
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await ExecuteAsync(connection, DatabaseBootstrap.RolesSql, cancellationToken).ConfigureAwait(false);
            if (!await IsMemberAsync(connection, null, DatabaseBootstrap.MigratorRole, cancellationToken).ConfigureAwait(false))
            {
                await ExecuteAsync(connection, $"GRANT {DatabaseBootstrap.MigratorRole} TO CURRENT_USER WITH INHERIT TRUE, SET TRUE", cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync($"ok    joined {DatabaseBootstrap.MigratorRole}").ConfigureAwait(false);
            }

            foreach (var principal in _migrations.AppPrincipals)
            {
                if (!await IsMemberAsync(connection, principal, DatabaseBootstrap.AppRole, cancellationToken).ConfigureAwait(false))
                {
                    await ExecuteAsync(connection, $"GRANT {DatabaseBootstrap.AppRole} TO {Quote(principal)} WITH INHERIT TRUE", cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync($"ok    {principal} joined {DatabaseBootstrap.AppRole}").ConfigureAwait(false);
                }
            }
        }

        var scope = _services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var db = scope.ServiceProvider.GetRequiredService<FreesideDbContext>();
            var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList();
            await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            await output.WriteLineAsync(pending.Count == 0
                ? "ok    no pending migrations"
                : $"ok    applied {pending.Count} migration(s): {string.Join(", ", pending)}").ConfigureAwait(false);
        }

        return 0;
    }

    // Azure's principal function lives in the maintenance database only.
    private async Task CreateEntraPrincipalsAsync(TextWriter output, CancellationToken cancellationToken)
    {
        var maintenance = new DatabaseOptions
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(_database.ConnectionString) { Database = "postgres" }.ConnectionString,
            Authentication = _database.Authentication,
            ManagedIdentityClientId = _database.ManagedIdentityClientId,
        };
        var dataSource = FreesideDataSource.Create(
            maintenance,
            () => _services.GetRequiredKeyedService<TokenCredential>(DatabaseServiceCollectionExtensions.TokenCredentialKey),
            _loggerFactory);
        await using (dataSource.ConfigureAwait(false))
        {
            var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                foreach (var principal in _migrations.AppPrincipals)
                {
                    if (await RoleExistsAsync(connection, principal, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    await using var create = new NpgsqlCommand("SELECT * FROM pgaadauth_create_principal($1, false, false)", connection);
                    create.Parameters.AddWithValue(principal);
                    await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync($"ok    created Entra principal {principal}").ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task<bool> RoleExistsAsync(NpgsqlConnection connection, string role, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT FROM pg_roles WHERE rolname = $1)", connection);
        command.Parameters.AddWithValue(role);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private static async Task<bool> IsMemberAsync(NpgsqlConnection connection, string? member, string group, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            // SET for the migrator (it changes table owners), USAGE (inherited privileges) for the
            // apps. A role's creator holds only ADMIN on it, which is neither.
            member is null ? "SELECT pg_has_role(current_user, $1, 'SET')" : "SELECT pg_has_role($2, $1, 'USAGE')",
            connection);
        command.Parameters.AddWithValue(group);
        if (member is not null)
        {
            command.Parameters.AddWithValue(member);
        }

        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Names are checked against RoleName first; quoting keeps the hyphens in identity names.
    private static string Quote(string role) => "\"" + role + "\"";

    [GeneratedRegex("^[A-Za-z0-9_-]{1,63}$")]
    private static partial Regex RoleName();
}
