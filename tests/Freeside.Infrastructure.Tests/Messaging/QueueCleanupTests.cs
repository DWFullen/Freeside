using Freeside.Infrastructure.Messaging;
using Npgsql;

namespace Freeside.Infrastructure.Tests.Messaging;

/// <summary>What queue_cleanup() keeps and removes, run as the app would run it (#135).</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class QueueCleanupTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource = NpgsqlDataSource.Create(postgres.AppConnectionString);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    private Task<long> RunAsync(int batchSize = QueueCleanup.BatchSize) => new QueueCleanup(_dataSource).RunAsync(Ct, batchSize);

    private async Task<long> JobAsync(string type, string status, int ageDays, string? dedupeKey = null)
    {
        var completed = status is "Succeeded" or "Dead" ? $"now() - interval '{ageDays} days'" : "NULL";
        return await Queues.ScalarAsync<long>(postgres, $"""
            INSERT INTO jobs (job_type, payload, dedupe_key, status, completed_at, created_at, last_error, max_attempts)
            VALUES (@type, '{"{"}"order":"x"{"}"}'::jsonb, @key, @status, {completed}, now() - interval '{ageDays} days', 'boom', 10)
            RETURNING id
            """, ("type", type), ("key", (object?)dedupeKey ?? DBNull.Value), ("status", status));
    }

    private async Task<long> InboxAsync(string source, string status, int ageDays)
    {
        var completed = status is "Succeeded" or "Dead" ? $"now() - interval '{ageDays} days'" : "NULL";
        return await Queues.ScalarAsync<long>(postgres, $"""
            INSERT INTO inbox_messages (source, dedupe_key, message_type, payload, status, completed_at, created_at, max_attempts)
            VALUES (@source, @key, 'test', 'raw body', @status, {completed}, now() - interval '{ageDays} days', 10)
            RETURNING id
            """, ("source", source), ("key", Guid.NewGuid().ToString("N")), ("status", status));
    }

    private async Task<long> OutboxAsync(string type, string status, int ageDays)
    {
        var completed = status is "Succeeded" or "Dead" ? $"now() - interval '{ageDays} days'" : "NULL";
        return await Queues.ScalarAsync<long>(postgres, $"""
            INSERT INTO outbox_messages (message_type, payload, status, completed_at, created_at, max_attempts)
            VALUES (@type, '{"{"}"to":"x"{"}"}'::jsonb, @status, {completed}, now() - interval '{ageDays} days', 10)
            RETURNING id
            """, ("type", type), ("status", status));
    }

    private Task<long> CountAsync(string table, long id) => Queues.CountAsync(postgres, $"{table} WHERE id = @id", ("id", id));

    private Task<string> TextAsync(string sql, long id) => Queues.ScalarAsync<string>(postgres, sql, ("id", id));

    [Fact]
    public async Task Jobs_without_a_key_go_after_30_days_or_90_when_dead()
    {
        var type = Queues.UniqueKey("test.cleanup");
        var oldDone = await JobAsync(type, "Succeeded", 31);
        var newDone = await JobAsync(type, "Succeeded", 29);
        var oldDead = await JobAsync(type, "Dead", 91);
        var newDead = await JobAsync(type, "Dead", 60);

        await RunAsync();

        Assert.Equal(0, await CountAsync("jobs", oldDone));
        Assert.Equal(1, await CountAsync("jobs", newDone));
        Assert.Equal(0, await CountAsync("jobs", oldDead));
        Assert.Equal(1, await CountAsync("jobs", newDead));
    }

    [Fact]
    public async Task Keyed_jobs_keep_their_key_without_the_body_until_400_days()
    {
        var type = Queues.UniqueKey("test.cleanup");
        var cleared = await JobAsync(type, "Succeeded", 31, dedupeKey: Queues.UniqueKey("key"));
        var gone = await JobAsync(type, "Succeeded", 401, dedupeKey: Queues.UniqueKey("key"));

        await RunAsync();

        Assert.Equal("{}", await TextAsync("SELECT payload::text FROM jobs WHERE id = @id", cleared));
        Assert.Equal(0L, await Queues.CountAsync(postgres, "jobs WHERE id = @id AND last_error IS NOT NULL", ("id", cleared)));
        Assert.Equal(0, await CountAsync("jobs", gone));
    }

    [Fact]
    public async Task Pending_and_running_rows_are_never_touched_however_old()
    {
        var type = Queues.UniqueKey("test.cleanup");
        var pending = await JobAsync(type, "Pending", 1000);
        var running = await JobAsync(type, "Running", 1000);
        var source = Queues.UniqueKey("test");
        var inboxPending = await InboxAsync(source, "Pending", 1000);
        var outboxRunning = await OutboxAsync(type, "Running", 1000);

        await RunAsync();

        Assert.Equal(1, await CountAsync("jobs", pending));
        Assert.Equal(1, await CountAsync("jobs", running));
        Assert.Equal("{\"order\": \"x\"}", await TextAsync("SELECT payload::text FROM jobs WHERE id = @id", pending));
        Assert.Equal("raw body", await TextAsync("SELECT payload FROM inbox_messages WHERE id = @id", inboxPending));
        Assert.Equal(1, await CountAsync("outbox_messages", outboxRunning));
    }

    [Fact]
    public async Task Outbox_rows_go_after_7_days_or_90_when_dead()
    {
        var type = Queues.UniqueKey("test.cleanup");
        var oldSent = await OutboxAsync(type, "Succeeded", 8);
        var newSent = await OutboxAsync(type, "Succeeded", 6);
        var oldDead = await OutboxAsync(type, "Dead", 91);
        var newDead = await OutboxAsync(type, "Dead", 30);

        await RunAsync();

        Assert.Equal(0, await CountAsync("outbox_messages", oldSent));
        Assert.Equal(1, await CountAsync("outbox_messages", newSent));
        Assert.Equal(0, await CountAsync("outbox_messages", oldDead));
        Assert.Equal(1, await CountAsync("outbox_messages", newDead));
    }

    [Fact]
    public async Task Inbox_bodies_clear_after_35_days_and_the_dedupe_key_stays_for_400()
    {
        var source = Queues.UniqueKey("test");
        var recent = await InboxAsync(source, "Succeeded", 30);
        var cleared = await InboxAsync(source, "Succeeded", 36);
        var deadRecent = await InboxAsync(source, "Dead", 60);
        var gone = await InboxAsync(source, "Succeeded", 401);

        await RunAsync();

        Assert.Equal("raw body", await TextAsync("SELECT payload FROM inbox_messages WHERE id = @id", recent));
        Assert.Equal("", await TextAsync("SELECT payload FROM inbox_messages WHERE id = @id", cleared));
        Assert.Equal("raw body", await TextAsync("SELECT payload FROM inbox_messages WHERE id = @id", deadRecent));
        Assert.Equal(0, await CountAsync("inbox_messages", gone));

        // The cleared row still blocks a replay of the same delivery.
        var key = await TextAsync("SELECT dedupe_key FROM inbox_messages WHERE id = @id", cleared);
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var replay = await new EfInbox(db, Queues.Settings()).AcceptAsync(source, key, "test", "raw body", cancellationToken: Ct);
        Assert.False(replay);
    }

    [Fact]
    public async Task Small_batches_clear_a_backlog_over_several_calls()
    {
        var type = Queues.UniqueKey("test.cleanup");
        var ids = new List<long>();
        for (var i = 0; i < 25; i++)
        {
            ids.Add(await JobAsync(type, "Succeeded", 40));
        }

        Assert.True(await RunAsync(batchSize: 3) >= 25);
        Assert.Equal(0L, await Queues.CountAsync(postgres, "jobs WHERE job_type = @type", ("type", type)));
    }

    [Fact]
    public async Task The_app_can_call_cleanup_but_still_cannot_delete()
    {
        await using var delete = _dataSource.CreateCommand("DELETE FROM jobs WHERE id = -1");
        var denied = await Assert.ThrowsAsync<PostgresException>(() => delete.ExecuteNonQueryAsync(Ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);

        await using var badBatch = _dataSource.CreateCommand("SELECT queue_cleanup(0)");
        await Assert.ThrowsAsync<PostgresException>(() => badBatch.ExecuteScalarAsync(Ct));

        Assert.Equal("freeside_queue_cleanup", await Queues.ScalarAsync<string>(postgres,
            "SELECT pg_get_userbyid(proowner) FROM pg_proc WHERE proname = 'queue_cleanup'"));
        Assert.False(await Queues.ScalarAsync<bool>(postgres,
            "SELECT has_function_privilege('public', 'queue_cleanup(integer)', 'EXECUTE')"));
    }
}
