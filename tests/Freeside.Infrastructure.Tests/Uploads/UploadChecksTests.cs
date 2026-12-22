using Freeside.Core.Artifacts;
using Freeside.Core.Bitcoin;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Freeside.Core.Uploads;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Artifacts;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Payouts;
using Freeside.Infrastructure.Payouts.Signed;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Tests.Payments;
using Freeside.Infrastructure.Tests.Payouts;
using Freeside.Infrastructure.Tests.Payouts.Signed;
using Freeside.Infrastructure.Uploads;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Uploads;

/// <summary>Type by content, size limits, review after repeated violations (#105), the malware scan (#106) and signed manifests (#107) and promotion (#108), on the local fake quarantine and artifact store.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class UploadChecksTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const long _blockSize = 1024 * 1024;
    private const string _host = "freesidegames.example";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock _clock = new(DateTimeOffset.UtcNow);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "freeside-checks-" + Guid.NewGuid().ToString("N"));
    private readonly Nip05Sites _sites = new();
    private readonly Dictionary<Guid, (string Nip05, byte[] Secret)> _keys = [];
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
        services.AddScoped<UploadPromotion>();
        services.AddSingleton(Options.Create(new ArtifactOptions { Adapter = ArtifactOptions.FakeAdapter, FakeRoot = Path.Combine(_root, "artifacts") }));
        services.AddSingleton<FakeArtifactStore>();
        services.AddSingleton<IArtifactPublisher>(p => p.GetRequiredService<FakeArtifactStore>());
        services.AddSingleton<FakeMalwareScanResults>();
        services.AddSingleton<IMalwareScanResults>(p => p.GetRequiredService<FakeMalwareScanResults>());
        services.AddSingleton(Options.Create(new BitcoinOptions { Network = "regtest" }));
        services.AddSingleton<IOptionsMonitor<SignedPayoutOptions>>(new OptionsBox<SignedPayoutOptions>(new SignedPayoutOptions { Host = _host, ChangeDelay = TimeSpan.FromHours(72), RelayAdapter = SignedPayoutOptions.FakeRelays }));
        services.AddSingleton<IHttpClientFactory>(_sites);
        services.AddSingleton<Nip05Resolver>();
        services.AddSingleton<INostrRelays>(new FakeNostrRelays());
        services.AddScoped<OnchainPayoutIntake>();
        services.AddScoped<PayoutConfigs>();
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
        await Assert.ThrowsAsync<UploadRefusedException>(() => With<BuildUploads, ManifestTemplate>(u => u.ManifestTemplateAsync(account, id, Ct)));

        _clock.Advance(TimeSpan.FromMinutes(36));
        await RunPipelineAsync();
        Assert.NotNull((await UploadRowAsync(id)).ScanCleanAt);
        await SignAsync(account, id);
        await RunPipelineAsync();
        Assert.Equal(UploadState.Verified, (await UploadRowAsync(id)).State);
    }

    [Fact]
    public async Task A_clean_scan_waits_for_the_signed_manifest_then_verifies()
    {
        var (account, title) = await SeedAsync();
        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", Zip(100));

        await RunPipelineAsync();
        var scanned = await UploadRowAsync(id);
        Assert.Equal(UploadState.Scanning, scanned.State);
        Assert.NotNull(scanned.ScanCleanAt);
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE subject_id = '{id}' AND entry_type = 'build-upload.scan-clean' AND reason LIKE 'malware scan: No threats found%'"));

        await SignAsync(account, id);
        await RunPipelineAsync();

        var upload = await UploadRowAsync(id);
        Assert.Equal(UploadState.Verified, upload.State);
        var manifest = NostrEvent.Parse(upload.ManifestJson!);
        Assert.Equal(BuildManifest.Sums(upload.Sha256!, "game.zip"), manifest.Content);
        Assert.Equal(PubKeyOf(account), manifest.PubKey);
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE subject_id = '{id}' AND entry_type = 'build-upload.manifest'"));
    }

    [Fact]
    public async Task A_manifest_signed_before_the_scan_finishes_is_kept_until_it_does()
    {
        var (account, title) = await SeedAsync();
        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", Zip(100));
        _services.GetRequiredService<FakeMalwareScanResults>().Set(BuildUpload.BlobNameFor(id), new ScanVerdict(ScanOutcome.Pending, "not yet"));

        await RunPipelineAsync();
        await SignAsync(account, id);
        await RunPipelineAsync();
        Assert.Equal(UploadState.Scanning, (await UploadRowAsync(id)).State);

        _services.GetRequiredService<FakeMalwareScanResults>().Set(BuildUpload.BlobNameFor(id), new ScanVerdict(ScanOutcome.Clean, "No threats found"));
        await RunPipelineAsync();
        Assert.Equal(UploadState.Verified, (await UploadRowAsync(id)).State);
    }

    [Fact]
    public async Task A_manifest_naming_other_bytes_rejects_the_upload_as_a_violation()
    {
        var (account, title) = await SeedAsync();
        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", Zip(100));
        await RunPipelineAsync();

        var other = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Zip(101)));
        var status = await SignAsync(account, id, tags => Replace(tags, "file", ["file", other, "100", "game.zip"]), content: BuildManifest.Sums(other, "game.zip"));

        Assert.Equal(UploadState.Rejected, status.State);
        var upload = await UploadRowAsync(id);
        Assert.True(upload.Violation);
        Assert.Contains("doesn't match the signed manifest", upload.RejectReason, StringComparison.Ordinal);
        await Assert.ThrowsAsync<FileNotFoundException>(async () => await (await Store().OpenReadAsync(upload.BlobName, Ct)).DisposeAsync());
    }

    [Theory]
    [InlineData("other-key", "isn't signed by your registered Nostr key")]
    [InlineData("bad-signature", "signature doesn't verify")]
    [InlineData("other-host", "different host")]
    [InlineData("other-title", "different title")]
    [InlineData("other-os", "different os")]
    [InlineData("other-version", "different version")]
    [InlineData("two-files", "exactly one file")]
    [InlineData("sums-mismatch", "checksum line doesn't match")]
    [InlineData("other-kind", "isn't a build manifest")]
    [InlineData("pin-gone", "doesn't serve your registered key")]
    public async Task A_manifest_that_isnt_for_this_build_from_this_developer_is_refused_and_changes_nothing(string attack, string reason)
    {
        var (account, title) = await SeedAsync();
        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", Zip(100));
        await RunPipelineAsync();

        var refusal = await Assert.ThrowsAsync<UploadRefusedException>(() => attack switch
        {
            "other-key" => SignAsync(account, id, secret: SignedConfigs.RandomSecret()),
            "bad-signature" => TamperedAsync(account, id),
            "other-host" => SignAsync(account, id, tags => Replace(tags, "host", ["host", "staging.example"])),
            "other-title" => SignAsync(account, id, tags => Replace(tags, "title", ["title", Guid.NewGuid().ToString("D")])),
            "other-os" => SignAsync(account, id, tags => Replace(tags, "os", ["os", "Linux"])),
            "other-version" => SignAsync(account, id, tags => Replace(tags, "version", ["version", "0.9"])),
            "two-files" => SignAsync(account, id, tags => [.. tags, tags.Single(t => t[0] == "file")]),
            "sums-mismatch" => SignAsync(account, id, content: "0000 *game.zip\n"),
            "other-kind" => SignAsync(account, id, kind: 1),
            "pin-gone" => PinGoneThenSignAsync(account, id),
            _ => throw new ArgumentOutOfRangeException(nameof(attack)),
        });

        Assert.Contains(reason, refusal.Message, StringComparison.Ordinal);
        var upload = await UploadRowAsync(id);
        Assert.Equal(UploadState.Scanning, upload.State);
        Assert.Null(upload.ManifestJson);
        Assert.False(upload.Violation);
    }

    [Fact]
    public async Task A_manifest_is_taken_once()
    {
        var (account, title) = await SeedAsync();
        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", Zip(100));
        await RunPipelineAsync();
        await SignAsync(account, id);

        await Assert.ThrowsAsync<UploadRefusedException>(() => SignAsync(account, id));
    }

    [Fact]
    public async Task Another_developer_cannot_sign_or_see_the_template()
    {
        var (account, title) = await SeedAsync();
        var (stranger, _) = await SeedAsync();
        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", Zip(100));
        await RunPipelineAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => With<BuildUploads, ManifestTemplate>(u => u.ManifestTemplateAsync(stranger, id, Ct)));
        Assert.Null((await UploadRowAsync(id)).ManifestJson);
    }

    [Fact]
    public async Task No_manifest_in_time_rejects_the_upload_without_a_violation()
    {
        var (account, title) = await SeedAsync();
        var id = await UploadAsync(account, title, BuildOs.Windows, "1.0", "game.zip", Zip(100));
        await RunPipelineAsync();

        _clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        await RunPipelineAsync();
        Assert.Equal(UploadState.Scanning, (await UploadRowAsync(id)).State);

        _clock.Advance(TimeSpan.FromMinutes(2));
        await RunPipelineAsync();
        var upload = await UploadRowAsync(id);
        Assert.Equal(UploadState.Rejected, upload.State);
        Assert.False(upload.Violation);
        Assert.Contains("No signed manifest arrived in time", upload.RejectReason, StringComparison.Ordinal);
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

    [Fact]
    public async Task A_verified_build_is_published_at_its_hash_with_its_manifest_and_leaves_quarantine()
    {
        var (account, title) = await SeedAsync();
        var content = Zip(300);
        var id = await VerifiedAsync(account, title, "1.0", content);

        Assert.True(await With<UploadPromotion, bool>(p => p.PromoteAsync(id, Ct)));

        var upload = await UploadRowAsync(id);
        Assert.Equal(UploadState.Promoted, upload.State);
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        var build = db.Builds.Single(b => b.Id == upload.BuildId);
        Assert.Equal((title, BuildOs.Windows, "1.0", upload.Sha256, 300L, "game.zip"), (build.TitleId, build.Os, build.Version, build.ArtifactSha256, build.SizeBytes, build.FileName));
        Assert.Equal(upload.ManifestJson, build.ManifestJson);
        Assert.Equal(BuildManifest.Sums(upload.Sha256!, "game.zip"), build.Sums);
        Assert.Equal(build.CreatedAt, db.Titles.Single(t => t.Id == title).LatestBuildAt);

        var published = ArtifactPath(upload.Sha256!);
        Assert.Equal(content, await File.ReadAllBytesAsync(published, Ct));
        Assert.True(File.GetAttributes(published).HasFlag(FileAttributes.ReadOnly));
        await Assert.ThrowsAsync<FileNotFoundException>(async () => await (await Store().OpenReadAsync(upload.BlobName, Ct)).DisposeAsync());
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE subject_id = '{id}' AND entry_type = 'build-upload.promoted' AND reason LIKE 'published at sha256/{upload.Sha256}%'"));

        Assert.False(await With<UploadPromotion, bool>(p => p.PromoteAsync(id, Ct)));
        Assert.Equal(1, db.Builds.Count(b => b.ArtifactSha256 == upload.Sha256));
    }

    [Fact]
    public async Task A_promotion_cut_off_after_publishing_finishes_on_retry()
    {
        var (account, title) = await SeedAsync();
        var content = Zip(301);
        var id = await VerifiedAsync(account, title, "1.0", content);
        var upload = await UploadRowAsync(id);

        // The earlier pass published and deleted quarantine, then stopped before recording the build.
        await using (var stream = new MemoryStream(content))
        {
            Assert.Equal(PublishOutcome.Published, (await Artifacts().PublishAsync(upload.Sha256!, content.Length, stream, Ct)).Outcome);
        }

        await Store().DeleteAsync(upload.BlobName, Ct);

        Assert.True(await With<UploadPromotion, bool>(p => p.PromoteAsync(id, Ct)));
        Assert.Equal(UploadState.Promoted, (await UploadRowAsync(id)).State);
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE subject_id = '{id}' AND entry_type = 'build-upload.promoted' AND reason LIKE 'reused the existing object%'"));
    }

    [Fact]
    public async Task The_same_bytes_in_two_versions_share_one_object_which_is_never_rewritten()
    {
        var (account, title) = await SeedAsync();
        var content = Zip(302);
        var first = await VerifiedAsync(account, title, "1.0", content);
        Assert.True(await With<UploadPromotion, bool>(p => p.PromoteAsync(first, Ct)));
        var sha = (await UploadRowAsync(first)).Sha256!;
        var written = File.GetLastWriteTimeUtc(ArtifactPath(sha));

        var second = await VerifiedAsync(account, title, "1.1", content);
        Assert.True(await With<UploadPromotion, bool>(p => p.PromoteAsync(second, Ct)));

        Assert.Equal(written, File.GetLastWriteTimeUtc(ArtifactPath(sha)));
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE subject_id = '{second}' AND reason LIKE 'reused the existing object%'"));
        await using var tampered = new MemoryStream(Zip(303));
        Assert.Equal(PublishOutcome.AlreadyPresent, (await Artifacts().PublishAsync(sha, 303, tampered, Ct)).Outcome);
        Assert.Equal(content, await File.ReadAllBytesAsync(ArtifactPath(sha), Ct));
    }

    [Fact]
    public async Task Bytes_blocked_as_malware_are_never_published_again()
    {
        var (account, title) = await SeedAsync();
        var content = Zip(305);
        var first = await VerifiedAsync(account, title, "1.0", content);
        Assert.True(await With<UploadPromotion, bool>(p => p.PromoteAsync(first, Ct)));
        var upload = await UploadRowAsync(first);
        Assert.Equal(1L, await CountAsync($"""
            WITH b AS (INSERT INTO artifact_blocks (artifact_sha256, build_id, action, code, operator_id, reason, at)
                VALUES ('{upload.Sha256}', '{upload.BuildId}', 'Placed', 'ConfirmedScanHit', 'operator:test', 'scan hit', now()) RETURNING 1)
            SELECT count(*) FROM b
            """));

        // ADR 0016: the same bytes uploaded again as a new version are rejected, not republished.
        var again = await VerifiedAsync(account, title, "1.1", content);
        Assert.False(await With<UploadPromotion, bool>(p => p.PromoteAsync(again, Ct)));
        var rejected = await UploadRowAsync(again);
        Assert.Equal(UploadState.Rejected, rejected.State);
        Assert.Contains("blocked as malware", rejected.RejectReason, StringComparison.Ordinal);
        Assert.Equal(0L, await CountAsync($"SELECT count(*) FROM builds WHERE title_id = '{title}' AND version = '1.1'"));
    }

    [Fact]
    public async Task Bytes_changed_after_the_checks_are_never_published()
    {
        var (account, title) = await SeedAsync();
        var id = await VerifiedAsync(account, title, "1.0", Zip(304));
        var upload = await UploadRowAsync(id);
        var blob = Path.Combine(_root, "blobs", Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(upload.BlobName)));
        Assert.True(File.Exists(blob));
        var swapped = Zip(304);
        swapped[^1] ^= 0xff;
        await File.WriteAllBytesAsync(blob, swapped, Ct);

        Assert.False(await With<UploadPromotion, bool>(p => p.PromoteAsync(id, Ct)));

        var rejected = await UploadRowAsync(id);
        Assert.Equal(UploadState.Rejected, rejected.State);
        Assert.Contains("changed after it was checked", rejected.RejectReason, StringComparison.Ordinal);
        Assert.False(File.Exists(ArtifactPath(upload.Sha256!)));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "artifacts", "sha256"), "*.partial"));
        Assert.False(File.Exists(blob));
    }

    [Fact]
    public async Task A_verified_upload_missing_from_quarantine_and_storage_is_rejected_not_published()
    {
        var (account, title) = await SeedAsync();
        var id = await VerifiedAsync(account, title, "1.0", Zip(305));
        await Store().DeleteAsync((await UploadRowAsync(id)).BlobName, Ct);

        Assert.False(await With<UploadPromotion, bool>(p => p.PromoteAsync(id, Ct)));
        Assert.Equal(UploadState.Rejected, (await UploadRowAsync(id)).State);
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

    private FakeArtifactStore Artifacts() => _services.GetRequiredService<FakeArtifactStore>();

    private string ArtifactPath(string sha256) => Path.Combine(_root, "artifacts", "sha256", sha256);

    private async Task<Guid> VerifiedAsync(Guid account, Guid title, string version, byte[] content)
    {
        var id = await UploadAsync(account, title, BuildOs.Windows, version, "game.zip", content);
        await RunPipelineAsync();
        await SignAsync(account, id);
        await RunPipelineAsync();
        Assert.Equal(UploadState.Verified, (await UploadRowAsync(id)).State);
        return id;
    }

    private string PubKeyOf(Guid account) => SignedConfigs.PubKeyOf(_keys[account].Secret);

    private Task<ManifestTemplate> SignedTemplate(Guid account, Guid id) => With<BuildUploads, ManifestTemplate>(u => u.ManifestTemplateAsync(account, id, Ct));

    private async Task<UploadStatus> SignAsync(
        Guid account,
        Guid id,
        Func<IReadOnlyList<IReadOnlyList<string>>, IReadOnlyList<IReadOnlyList<string>>>? tweak = null,
        string? content = null,
        int? kind = null,
        byte[]? secret = null)
    {
        var template = await SignedTemplate(account, id);
        var tags = tweak is null ? template.Tags : tweak(template.Tags);
        var signed = NostrEvent.Sign(secret ?? _keys[account].Secret, template.CreatedAt, kind ?? template.Kind, tags, content ?? template.Content);
        return await SubmitRawAsync(account, id, signed.ToJson());
    }

    private Task<UploadStatus> SubmitRawAsync(Guid account, Guid id, string json) =>
        With<BuildUploads, UploadStatus>(u => u.SubmitManifestAsync(account, id, json, Ct));

    private async Task<UploadStatus> TamperedAsync(Guid account, Guid id)
    {
        var template = await SignedTemplate(account, id);
        var signed = NostrEvent.Sign(_keys[account].Secret, template.CreatedAt, template.Kind, template.Tags, template.Content);
        return await SubmitRawAsync(account, id, signed.ToJson().Replace("game.zip", "game.ZIP", StringComparison.Ordinal));
    }

    private async Task<UploadStatus> PinGoneThenSignAsync(Guid account, Guid id)
    {
        _sites.Serve(_keys[account].Nip05, System.Net.HttpStatusCode.NotFound, "{}");
        return await SignAsync(account, id);
    }

    private static IReadOnlyList<IReadOnlyList<string>> Replace(IReadOnlyList<IReadOnlyList<string>> tags, string name, IReadOnlyList<string> with) =>
        [.. tags.Select(t => t[0] == name ? with : t)];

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

        var secret = SignedConfigs.RandomSecret();
        var nip05 = $"_@{developer.Id:N}.example";
        _sites.Pin(nip05, SignedConfigs.PubKeyOf(secret));
        await using (var scope = _services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<PayoutConfigs>().BindAsync(developer.Id, nip05, SignedConfigs.PubKeyOf(secret), "onboarding", "corr-bind", Ct);
        }

        _keys[user.Id] = (nip05, secret);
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
