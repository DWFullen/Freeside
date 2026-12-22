using System.Net;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Freeside.Core.Uploads;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Tests.Payments;
using Freeside.Infrastructure.Uploads;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Uploads;

/// <summary>Upload state, ownership and resume against Azurite and Postgres (#104).</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class BuildUploadsTests(PostgresFixture postgres, AzuriteFixture azurite) : IClassFixture<AzuriteFixture>, IAsyncLifetime
{
    private const long _blockSize = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly HttpClient _http = new();

    private readonly Clock _clock = new(DateTimeOffset.UtcNow);
    private ServiceProvider _services = null!;

    public ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IOptionsMonitor<UploadOptions>>(new OptionsBox<UploadOptions>(new UploadOptions
        {
            Adapter = UploadOptions.AzureAdapter,
            BlockSize = _blockSize,
            MaxFileBytes = 8 * _blockSize,
            MaxVersionBytes = 16 * _blockSize,
            Azure = new() { ConnectionString = azurite.ConnectionString, Container = "quarantine-tests" },
        }));
        services.AddSingleton<IOptions<UploadOptions>>(p => Options.Create(p.GetRequiredService<IOptionsMonitor<UploadOptions>>().CurrentValue));
        services.AddSingleton<IQuarantineStore, AzureQuarantineStore>();
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddFreesideMessaging();
        services.AddScoped<BuildUploads>();
        services.AddScoped<UploadReviews>();
        _services = services.BuildServiceProvider(validateScopes: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task An_upload_goes_pending_then_resumes_then_commits_as_uploaded()
    {
        var (account, title) = await SeedAsync();
        var content = AzureQuarantineStoreTests.RandomBytes((int)(2 * _blockSize) + 10);

        var started = await With(u => u.StartAsync(account, title, BuildOs.Linux, "1.0", "game-1.0.tar.gz", content.Length, Ct));
        Assert.Equal(UploadState.Pending, started.State);
        Assert.Equal(3, started.BlockCount);
        Assert.Empty(started.UploadedBlocks);

        await PutAsync(started.Target!, 0, content.AsSpan(0, (int)_blockSize).ToArray());

        // The page comes back: one block is there, and a fresh grant.
        var status = await With(u => u.StatusAsync(account, started.Id, Ct));
        Assert.Equal([BlockIds.For(0)], status.UploadedBlocks);
        await Assert.ThrowsAsync<UploadRefusedException>(() => With(u => u.CompleteAsync(account, started.Id, Ct)));

        await PutAsync(status.Target!, 1, content.AsSpan((int)_blockSize, (int)_blockSize).ToArray());
        await PutAsync(status.Target!, 2, content.AsSpan((int)(2 * _blockSize)).ToArray());
        var done = await With(u => u.CompleteAsync(account, started.Id, Ct));

        Assert.Equal(UploadState.Uploaded, done.State);
        Assert.Null(done.Target);
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM outbox_messages WHERE message_type = '{BuildUploads.UploadedMessageType}' AND payload::text LIKE '%{started.Id}%'"));
        Assert.Equal(2L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE subject_type = 'build-upload' AND subject_id = '{started.Id}'"));

        // Completing twice changes nothing.
        Assert.Equal(UploadState.Uploaded, (await With(u => u.CompleteAsync(account, started.Id, Ct))).State);
    }

    [Fact]
    public async Task A_block_of_the_wrong_size_must_be_sent_again()
    {
        var (account, title) = await SeedAsync();
        var started = await With(u => u.StartAsync(account, title, BuildOs.Windows, "1.0", "setup.exe", 2 * _blockSize, Ct));

        await PutAsync(started.Target!, 0, new byte[_blockSize]);
        await PutAsync(started.Target!, 1, new byte[_blockSize - 1]);

        var refused = await Assert.ThrowsAsync<UploadRefusedException>(() => With(u => u.CompleteAsync(account, started.Id, Ct)));
        Assert.Contains("1 of 2 blocks", refused.Message, StringComparison.Ordinal);
        Assert.Equal([BlockIds.For(0)], (await With(u => u.StatusAsync(account, started.Id, Ct))).UploadedBlocks);
    }

    [Fact]
    public async Task Only_the_titles_developer_can_start_or_see_an_upload()
    {
        var (account, title) = await SeedAsync();
        var (stranger, _) = await SeedAsync();

        await Assert.ThrowsAsync<UploadRefusedException>(() => With(u => u.StartAsync(stranger, title, BuildOs.Linux, "1.0", "a.zip", 10, Ct)));
        await Assert.ThrowsAsync<UploadRefusedException>(() => With(u => u.StartAsync(Guid.NewGuid(), title, BuildOs.Linux, "1.0", "a.zip", 10, Ct)));
        var started = await With(u => u.StartAsync(account, title, BuildOs.Linux, "1.0", "a.zip", 10, Ct));
        await Assert.ThrowsAsync<UploadRefusedException>(() => With(u => u.StatusAsync(stranger, started.Id, Ct)));
        await Assert.ThrowsAsync<UploadRefusedException>(() => With(u => u.CompleteAsync(stranger, started.Id, Ct)));
    }

    [Fact]
    public async Task A_version_is_never_uploaded_twice_and_a_bad_name_or_size_is_refused()
    {
        var (account, title) = await SeedAsync();
        await With(u => u.StartAsync(account, title, BuildOs.MacOS, "2.0", "game.dmg", 10, Ct));

        await Assert.ThrowsAsync<UploadRefusedException>(() => With(u => u.StartAsync(account, title, BuildOs.MacOS, "2.0", "other.dmg", 10, Ct)));
        Assert.Equal(UploadState.Pending, (await With(u => u.StartAsync(account, title, BuildOs.Linux, "2.0", "game.tar.gz", 10, Ct))).State);
        await Assert.ThrowsAsync<UploadRefusedException>(() => With(u => u.StartAsync(account, title, BuildOs.MacOS, "3.0", "../etc/passwd", 10, Ct)));
        await Assert.ThrowsAsync<UploadRefusedException>(() => With(u => u.StartAsync(account, title, BuildOs.MacOS, "3.0", "big.dmg", (8 * _blockSize) + 1, Ct)));
        await Assert.ThrowsAsync<UploadRefusedException>(() => With(u => u.StartAsync(account, title, BuildOs.MacOS, "3.0", "empty.dmg", 0, Ct)));
    }

    [Fact]
    public async Task An_abandoned_upload_is_rejected_and_frees_its_version()
    {
        var (account, title) = await SeedAsync();
        var started = await With(u => u.StartAsync(account, title, BuildOs.Linux, "0.9", "old.zip", 10, Ct));

        _clock.Advance(TimeSpan.FromDays(8));
        await With(u => u.AbandonStaleAsync(Ct));

        var status = await With(u => u.StatusAsync(account, started.Id, Ct));
        Assert.Equal(UploadState.Rejected, status.State);
        Assert.Contains("in time", status.RejectReason, StringComparison.Ordinal);
        Assert.Equal(UploadState.Pending, (await With(u => u.StartAsync(account, title, BuildOs.Linux, "0.9", "old.zip", 10, Ct))).State);
    }

    [Fact]
    public void States_only_move_forward_and_a_rejection_is_final()
    {
        var upload = new BuildUpload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), BuildOs.Linux, "1.0", "a.zip", 10, DateTimeOffset.UtcNow);
        Assert.Throws<InvalidOperationException>(() => upload.MarkVerified(DateTimeOffset.UtcNow));
        upload.MarkUploaded(DateTimeOffset.UtcNow);
        Assert.Throws<InvalidOperationException>(() => upload.MarkUploaded(DateTimeOffset.UtcNow));
        upload.Reject("no", DateTimeOffset.UtcNow);
        Assert.Throws<InvalidOperationException>(() => upload.Reject("again", DateTimeOffset.UtcNow));
        Assert.Throws<InvalidOperationException>(() => upload.MarkChecked(new string('a', 64), "zip", DateTimeOffset.UtcNow));
        Assert.Equal(UploadState.Rejected, upload.State);
    }

    private static async Task PutAsync(UploadTarget target, int index, byte[] bytes)
    {
        using var content = new ByteArrayContent(bytes);
        using var response = await _http.PutAsync(new Uri(target.BlobUrl + "&comp=block&blockid=" + Uri.EscapeDataString(BlockIds.For(index))), content, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task<T> With<T>(Func<BuildUploads, Task<T>> action)
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<BuildUploads>());
    }

    private Task<long> CountAsync(string sql) => PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString, sql);

    private async Task<(Guid Account, Guid Title)> SeedAsync()
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var now = DateTimeOffset.UtcNow;
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", now);
        var title = new Title(Guid.NewGuid(), developer.Id, "game-" + Guid.NewGuid().ToString("N")[..8], "Game", now);
        db.Users.Add(user);
        db.Developers.Add(developer);
        db.Titles.Add(title);
        await db.SaveChangesAsync(Ct);
        return (user.Id, title.Id);
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
