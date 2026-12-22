using Freeside.Core.Catalog;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Tests;
using Npgsql;

namespace Freeside.Web.Tests.Checkout;

/// <summary>A developer with a listed title and a watch-only store row, for checkout tests.</summary>
internal static class CheckoutSeed
{
    public sealed record SeededTitle(Guid DeveloperId, string DeveloperSlug, string Slug, string Name)
    {
        public Uri StartPage => new($"/checkout/{DeveloperSlug}/{Slug}", UriKind.Relative);
    }

    public static Task<SeededTitle> ListedTitleAsync(string connectionString, PriceAmount price, string storeId = "store-unconfigured") =>
        ListedTitleAsync(connectionString, TitlePrice.Fixed(price), storeId);

    public static async Task<SeededTitle> ListedTitleAsync(string connectionString, TitlePrice price, string storeId = "store-unconfigured")
    {
        var now = DateTimeOffset.UtcNow;
        var suffix = Guid.NewGuid().ToString("N")[..12];
        await using (var db = PostgresFixture.CreateContext(connectionString))
        {
            var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
            var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + suffix, "Studio " + suffix, now);
            var title = new Title(Guid.NewGuid(), developer.Id, "game-" + suffix, "Game " + suffix, now);
            title.SetPrice(price, now);
            title.List(adultTitlesOpen: false, now);
            db.Users.Add(user);
            db.Developers.Add(developer);
            db.Titles.Add(title);
            await db.SaveChangesAsync();
            await ExecuteAsync(connectionString, """
                INSERT INTO onchain_payout_stores (id, developer_id, btcpay_store_id, network, script_type, descriptor_protected, descriptor_sha256, correlation_id, created_at)
                VALUES (@id, @developer, @store, 'Regtest', 'P2wpkh', 'not-a-real-descriptor', @sha, 'seed', now())
                """, ("id", Guid.NewGuid()), ("developer", developer.Id), ("store", storeId + "-" + suffix), ("sha", new string('a', 52) + suffix));
            return new SeededTitle(developer.Id, developer.Slug, title.Slug, title.Name);
        }
    }

    public static async Task<Guid> AddBuildAsync(string connectionString, Guid titleId, BuildOs os, string version)
    {
        await using var db = PostgresFixture.CreateContext(connectionString);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var build = new Build(Guid.NewGuid(), titleId, os, version, sha, 123_456_789, $"game-{version}-{os}.zip".ToLowerInvariant(), DateTimeOffset.UtcNow);
        db.Builds.Add(build);
        await db.SaveChangesAsync();
        return build.Id;
    }

    /// <summary>A build whose artifact is <paramref name="sha256"/>, already in a store.</summary>
    public static async Task<Guid> AddBuildAsync(string connectionString, Guid titleId, string version, string sha256, long size, string fileName, string? manifestJson = null)
    {
        await using var db = PostgresFixture.CreateContext(connectionString);
        var build = new Build(Guid.NewGuid(), titleId, BuildOs.Linux, version, sha256, size, fileName, DateTimeOffset.UtcNow, manifestJson);
        db.Builds.Add(build);
        await db.SaveChangesAsync();
        return build.Id;
    }

    public static async Task<Guid> TitleIdAsync(string connectionString, SeededTitle title)
    {
        await using var db = PostgresFixture.CreateContext(connectionString);
        return db.Titles.Where(t => t.DeveloperId == title.DeveloperId && t.Slug == title.Slug).Select(t => t.Id).Single();
    }

    public static async Task<RailInvoiceRef> LatestInvoiceAsync(string connectionString, Guid developerId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT r.rail, r.account, r.external_id FROM rail_invoices r
            JOIN orders o ON replace(o.id::text, '-', '') = r.order_ref
            WHERE o.developer_id = @developer ORDER BY r.id DESC LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("developer", developerId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("No invoice.");
        }

        return new RailInvoiceRef(new RailId(reader.GetString(0)), reader.GetString(1), reader.GetString(2));
    }

    public static Task<long> OrderCountAsync(string connectionString, Guid developerId) =>
        Scalar<long>(connectionString, "SELECT count(*) FROM orders WHERE developer_id = @developer", developerId);

    public static Task<string> LatestOrderStateAsync(string connectionString, Guid developerId) =>
        Scalar<string>(connectionString, "SELECT state FROM orders WHERE developer_id = @developer ORDER BY created_at DESC LIMIT 1", developerId);

    public static Task<string> LatestHolderKindAsync(string connectionString, Guid developerId) =>
        Scalar<string>(connectionString, "SELECT holder_kind FROM orders WHERE developer_id = @developer ORDER BY created_at DESC LIMIT 1", developerId);

    private static async Task<T> Scalar<T>(string connectionString, string sql, Guid developerId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("developer", developerId);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
