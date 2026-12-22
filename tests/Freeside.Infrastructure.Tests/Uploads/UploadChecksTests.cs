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
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Uploads;

/// <summary>Type by content, size limits and review after repeated violations (#105), on the local fake quarantine.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class UploadChecksTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const long _blockSize = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock _clock = new(DateTimeOffset.UtcNow);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "freeside-checks-" + Guid.NewGuid().ToString("N"));
    private ServiceProvider _services = null!;

    public ValueTask InitializeAsync()
    {
        var settings = new UploadOptions
        {
            Adapter = UploadOptions.FakeAdapter,
            FakeRoot = _root,
            BlockSize = _blockSize,
            MaxFileBytes = 2 * _blockSize,
            MaxVersionBytes = 3 * _blockSize,
            ViolationsForReview = 3,
        };
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<IOptionsMonitor<UploadOptions>>(new OptionsBox<UploadOptions>(settings));
        services.AddSingleton<IOptions<UploadOptions>>(Options.Create(settings));
        services.AddSingleton<FakeQuarantineStore>();
        services.AddSingleton<IQuarantineStore>(p => p.GetRequiredService<FakeQuarantineStore>());
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddFreesideMessaging();
        services.AddScoped<BuildUploads>();
        services.AddScoped<UploadReviews>();
        services.AddScoped<UploadChecks>();
        services.AddScoped<UploadPipeline>();
        services.AddSingleton<FakeMalwareScanResults>();
        services.AddSingleton<IMalwareScanResults>(p => p.GetRequiredService<FakeMalwareScanResults>());
        _services = services.BuildServiceProvider(validateScopes: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task An_allowed_type_is_hashed_and_moves_on_to_the_scan()
    {
        var (account, title) = await SeedAsync();
        var content = Zip(1000);

        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", content);
        await CheckAsync(id);

        var upload = await UploadRowAsync(id);
        Assert.Equal(UploadState.Scanning, upload.State);
        Assert.Equal(FileTypes.Zip, upload.FileKind);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)), upload.Sha256);
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE subject_id = '{id}' AND next_state = 'Scanning'"));

        // Checking again does nothing.
        await CheckAsync(id);
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE subject_id = '{id}' AND next_state = 'Scanning'"));
    }

    [Fact]
    public async Task A_spoofed_extension_is_rejected_by_content_with_a_clear_reason()
    {
        var (account, title) = await SeedAsync();
        var pdf = "%PDF-1.7\n"u8.ToArray().Concat(new byte[100]).ToArray();

        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "setup.exe", pdf);
        await CheckAsync(id);

        var upload = await UploadRowAsync(id);
        Assert.Equal(UploadState.Rejected, upload.State);
        Assert.True(upload.Violation);
        Assert.Contains("isn't accepted for Windows", upload.RejectReason, StringComparison.Ordinal);
        Assert.Contains("by content, not the file name", upload.RejectReason, StringComparison.Ordinal);
        await Assert.ThrowsAsync<FileNotFoundException>(async () => await (await Store().OpenReadAsync(upload.BlobName, Ct)).DisposeAsync());
    }

    [Fact]
    public async Task An_installer_for_another_OS_is_rejected()
    {
        var (account, title) = await SeedAsync();
        var msi = new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.Concat(new byte[100]).ToArray();

        var id = await UploadAsync(account, title, BuildOs.Linux, "1.0", "game.msi", msi);
        await CheckAsync(id);

        Assert.Contains("a Windows Installer package, which isn't accepted for Linux", (await UploadRowAsync(id)).RejectReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Size_limits_hold_at_their_boundaries_per_file_and_per_version()
    {
        var (account, title) = await SeedAsync();

        await With<BuildUploads, UploadStatus>(u => u.StartAsync(account, title, BuildOs.Windows, "1.0", "a.zip", 2 * _blockSize, Ct));
        await Assert.ThrowsAsync<UploadRefusedException>(() => With<BuildUploads, UploadStatus>(u => u.StartAsync(account, title, BuildOs.Linux, "1.0", "b.zip", (2 * _blockSize) + 1, Ct)));

        // 2 MiB live for 1.0; 1 MiB more fits the 3 MiB version limit, one byte more doesn't.
        await With<BuildUploads, UploadStatus>(u => u.StartAsync(account, title, BuildOs.Linux, "1.0", "b.zip", _blockSize, Ct));
        var over = await Assert.ThrowsAsync<UploadRefusedException>(() => With<BuildUploads, UploadStatus>(u => u.StartAsync(account, title, BuildOs.MacOS, "1.0", "c.zip", 1, Ct)));
        Assert.Contains("across all its operating systems", over.Message, StringComparison.Ordinal);
        await With<BuildUploads, UploadStatus>(u => u.StartAsync(account, title, BuildOs.MacOS, "2.0", "c.zip", 1, Ct));
    }

    [Fact]
    public async Task Repeated_violations_send_uploads_to_review_until_an_operator_closes_it()
    {
        var (account, title) = await SeedAsync();
        var junk = "%PDF-1.7\n"u8.ToArray();
        for (var i = 0; i < 3; i++)
        {
            await CheckAsync(await UploadAsync(account, title, BuildOs.Windows, $"0.{i}", "setup.exe", junk));
        }

        var refused = await Assert.ThrowsAsync<UploadRefusedException>(() => With<BuildUploads, UploadStatus>(u => u.StartAsync(account, title, BuildOs.Windows, "1.0", "setup.exe", 10, Ct)));
        Assert.Contains("review", refused.Message, StringComparison.Ordinal);

        var developer = await DeveloperOfAsync(account);
        await With<UploadReviews, bool>(async r => { await r.CloseAsync(developer, "operator:alice", "talked to them; wrong files", Ct); return true; });
        Assert.Equal(UploadState.Pending, (await With<BuildUploads, UploadStatus>(u => u.StartAsync(account, title, BuildOs.Windows, "1.0", "setup.exe", 10, Ct))).State);

        // A clean slate: one more violation doesn't reopen it.
        await CheckAsync(await UploadAsync(account, title, BuildOs.Windows, "0.9", "setup.exe", junk));
        Assert.False(await With<UploadReviews, bool>(r => r.IsOpenAsync(developer, Ct)));
    }

    [Fact]
    public async Task Abandoned_uploads_do_not_count_as_violations()
    {
        var (account, title) = await SeedAsync();
        var developer = await DeveloperOfAsync(account);
        for (var i = 0; i < 3; i++)
        {
            var started = await With<BuildUploads, UploadStatus>(u => u.StartAsync(account, title, BuildOs.Linux, $"0.{i}", "a.zip", 10, Ct));
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<FreesideDbContext>();
            var upload = db.BuildUploads.Single(u => u.Id == started.Id);
            await scope.ServiceProvider.GetRequiredService<BuildUploads>().RejectAsync(upload, "The upload wasn't finished in time.", "system", cancellationToken: Ct);
        }

        Assert.False(await With<UploadReviews, bool>(r => r.ConsiderAsync(developer, Ct)));
    }

    [Fact]
    public async Task Nothing_is_checked_while_a_write_grant_could_still_change_the_bytes()
    {
        var (account, title) = await SeedAsync();
        var id = await UploadAsync(account, title, BuildOs.Linux, "1.0", "game.zip", Zip(100), frozen: false);

        await RunPipelineAsync();
        Assert.Equal(UploadState.Uploaded, (await UploadRowAsync(id)).State);

        _clock.Advance(TimeSpan.FromMinutes(36));
        await RunPipelineAsync();
        Assert.Equal(UploadState.Verified, (await UploadRowAsync(id)).State);
    }

    [Fact]
    public async Task A_clean_scan_verifies_the_build()
    {
        var (account, title) = await SeedAsync();
        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", Zip(100));

        await RunPipelineAsync();

        var upload = await UploadRowAsync(id);
        Assert.Equal(UploadState.Verified, upload.State);
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE subject_id = '{id}' AND next_state = 'Verified' AND reason LIKE 'malware scan: No threats found%'"));
    }

    [Fact]
    public async Task A_malware_hit_rejects_deletes_and_opens_a_review()
    {
        var (account, title) = await SeedAsync();
        var infected = Zip(100).Concat(System.Text.Encoding.ASCII.GetBytes(FakeMalwareScanResults.Eicar)).ToArray();
        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", infected);

        await RunPipelineAsync();

        var upload = await UploadRowAsync(id);
        Assert.Equal(UploadState.Rejected, upload.State);
        Assert.True(upload.Violation);
        Assert.Contains("malware scan flagged", upload.RejectReason, StringComparison.Ordinal);
        Assert.True(await With<UploadReviews, bool>(r => r.IsOpenAsync(upload.DeveloperId, Ct)));
        await Assert.ThrowsAsync<FileNotFoundException>(async () => await (await Store().OpenReadAsync(upload.BlobName, Ct)).DisposeAsync());
        await Assert.ThrowsAsync<UploadRefusedException>(() => With<BuildUploads, UploadStatus>(u => u.StartAsync(account, title, BuildOs.Windows, "2.0", "game.zip", 10, Ct)));
    }

    [Theory]
    [InlineData(ScanOutcome.Failed, "couldn't check")]
    [InlineData(ScanOutcome.Pending, "didn't finish in time")]
    public async Task A_failed_or_overdue_scan_fails_closed(ScanOutcome outcome, string reason)
    {
        var (account, title) = await SeedAsync();
        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", Zip(100));
        _services.GetRequiredService<FakeMalwareScanResults>().Set(BuildUpload.BlobNameFor(id), new ScanVerdict(outcome, "scan result 'Error'"));

        await RunPipelineAsync();
        if (outcome == ScanOutcome.Pending)
        {
            Assert.Equal(UploadState.Scanning, (await UploadRowAsync(id)).State);
            _clock.Advance(TimeSpan.FromHours(3));
            await RunPipelineAsync();
        }

        var upload = await UploadRowAsync(id);
        Assert.Equal(UploadState.Rejected, upload.State);
        Assert.False(upload.Violation);
        Assert.Contains(reason, upload.RejectReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(5_000, 7)]
    [InlineData(10_000, 511)]
    [InlineData(10_000, 513)]
    [InlineData(300, 4096)]
    public async Task One_pass_gets_the_hash_head_and_tail_whatever_the_read_sizes(int length, int readSize)
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(length);
        bytes[^Math.Min(512, length)] = (byte)'k';
        await using var stream = new TrickleStream(bytes, readSize);

        var facts = await UploadChecks.ReadAsync(stream, long.MaxValue, Ct);

        Assert.Equal(length, facts.Size);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), facts.Sha256);

        var dmg = new byte[length < 512 ? 0 : length];
        if (length >= 512)
        {
            "koly"u8.CopyTo(dmg.AsSpan(length - 512));
            await using var trickle = new TrickleStream(dmg, readSize);
            Assert.Equal(FileTypes.DiskImage, (await UploadChecks.ReadAsync(trickle, long.MaxValue, Ct)).Kind);
        }
    }

    private static byte[] Zip(int size)
    {
        var bytes = new byte[size];
        new byte[] { 0x50, 0x4B, 0x03, 0x04 }.CopyTo(bytes, 0);
        return bytes;
    }

    private async Task RunPipelineAsync()
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<UploadPipeline>().RunOnceAsync(Ct);
    }

    private FakeQuarantineStore Store() => _services.GetRequiredService<FakeQuarantineStore>();

    private async Task<Guid> UploadAsync(Guid account, Guid title, BuildOs os, string version, string name, byte[] content, bool frozen = true)
    {
        var started = await With<BuildUploads, UploadStatus>(u => u.StartAsync(account, title, os, version, name, content.Length, Ct));
        var blob = Core.Uploads.BuildUpload.BlobNameFor(started.Id);
        for (var i = 0; i < started.BlockCount; i++)
        {
            var start = (int)(i * _blockSize);
            using var block = new MemoryStream(content[start..Math.Min(content.Length, start + (int)_blockSize)]);
            await Store().PutBlockAsync(blob, BlockIds.For(i), block, _blockSize, Ct);
        }

        Assert.Equal(UploadState.Uploaded, (await With<BuildUploads, UploadStatus>(u => u.CompleteAsync(account, started.Id, Ct))).State);
        if (frozen)
        {
            _clock.Advance(TimeSpan.FromHours(1));
        }

        return started.Id;
    }

    private async Task CheckAsync(Guid id)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<UploadChecks>().CheckAsync(id, Ct);
    }

    private async Task<BuildUpload> UploadRowAsync(Guid id)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        return db.BuildUploads.Single(u => u.Id == id);
    }

    private async Task<TResult> With<TService, TResult>(Func<TService, Task<TResult>> action)
        where TService : notnull
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private Task<long> CountAsync(string sql) => PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString, sql);

    private async Task<Guid> DeveloperOfAsync(Guid account)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        return db.Developers.Single(d => d.AccountId == account).Id;
    }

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

    private sealed class TrickleStream(byte[] bytes, int readSize) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, readSize)], cancellationToken);
    }
}
