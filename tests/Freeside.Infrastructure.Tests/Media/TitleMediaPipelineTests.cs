using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Media;
using Freeside.Core.Persistence;
using Freeside.Core.Uploads;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Artifacts;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Media;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Tests.Payments;
using Freeside.Infrastructure.Uploads;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Media;

/// <summary>Title media from upload to the catalog (#205), on the fake quarantine, scanner and artifact store.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class TitleMediaPipelineTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock _clock = new(DateTimeOffset.UtcNow);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "freeside-media-" + Guid.NewGuid().ToString("N"));
    private ServiceProvider _services = null!;

    public ValueTask InitializeAsync()
    {
        var settings = new UploadOptions { Adapter = UploadOptions.FakeAdapter, FakeRoot = _root, ViolationsForReview = 2 };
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
        services.AddScoped<UploadReviews>();
        services.AddScoped<TitleMediaUploads>();
        services.AddScoped<TitleMediaPipeline>();
        services.AddScoped<TitleMediaServing>();
        services.AddSingleton(Options.Create(new ArtifactOptions { Adapter = ArtifactOptions.FakeAdapter, FakeRoot = Path.Combine(_root, "artifacts") }));
        services.AddSingleton<FakeArtifactStore>();
        services.AddSingleton<Core.Artifacts.IArtifactPublisher>(p => p.GetRequiredService<FakeArtifactStore>());
        services.AddSingleton<Core.Artifacts.IArtifactStore>(p => p.GetRequiredService<FakeArtifactStore>());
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
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task A_screenshot_is_scanned_re_encoded_published_and_shown()
    {
        var (account, title) = await SeedAsync();

        var uploaded = await UploadAsync(account, title, MediaKind.Screenshot, TestImages.JpegWithExif(1600, 900), "The first level");
        Assert.Equal(MediaState.Scanning, uploaded.State);
        await using (var quarantined = await Quarantine().OpenReadAsync(uploaded.BlobName, Ct))
        {
            Assert.True(quarantined.Length > 0);
        }

        Assert.True(await ProcessAsync(uploaded.Id));

        var media = await RowAsync(uploaded.Id);
        Assert.Equal(MediaState.Published, media.State);
        Assert.Equal((1600, 900, 640, 360), (media.Width, media.Height, media.ThumbWidth, media.ThumbHeight));
        await Assert.ThrowsAsync<FileNotFoundException>(async () => await (await Quarantine().OpenReadAsync(media.BlobName, Ct)).DisposeAsync());

        // Both renditions are at their content addresses, and they're the re-encoded bytes, not the original.
        var store = _services.GetRequiredService<FakeArtifactStore>();
        foreach (var sha in new[] { media.Sha256!, media.ThumbSha256! })
        {
            await using var published = await store.OpenReadAsync(sha, Ct);
            using var copy = new MemoryStream();
            await published!.CopyToAsync(copy, Ct);
            Assert.Equal(sha, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(copy.ToArray())));
            Assert.Equal(ImageTypes.Webp, ImageTypes.Read(copy.ToArray())?.Kind);
            Assert.True(copy.ToArray().AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(TestImages.GpsMarker)) < 0);
        }

        Assert.NotEqual(media.SourceSha256, media.Sha256);
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var gallery = await TitleMediaQueries.GalleryAsync(db, title, Ct);
        var shot = Assert.Single(gallery.Screenshots);
        Assert.Equal("The first level", shot.Full.AltText);
        Assert.Equal($"/media/{media.ThumbSha256}.webp", shot.Thumb.Url);
        Assert.Null(gallery.Cover);
        Assert.Equal(
            ["title-media.uploaded", "title-media.published"],
            await db.LedgerEntries.Where(e => e.SubjectType == "title-media" && e.SubjectId == media.Id.ToString("D")).OrderBy(e => e.Id).Select(e => e.EntryType).ToListAsync(Ct));

        // Processing again does nothing.
        Assert.False(await ProcessAsync(uploaded.Id));
    }

    [Fact]
    public async Task The_type_and_size_are_checked_from_the_bytes_before_anything_is_stored()
    {
        var (account, title) = await SeedAsync();

        var pdf = await Assert.ThrowsAsync<MediaRefusedException>(() => UploadAsync(account, title, MediaKind.Cover, "%PDF-1.7\nnot an image"u8.ToArray(), "Cover"));
        Assert.Contains("PNG, JPEG or WebP", pdf.Message, StringComparison.Ordinal);

        var small = await Assert.ThrowsAsync<MediaRefusedException>(() => UploadAsync(account, title, MediaKind.Cover, TestImages.Png(200, 100), "Cover"));
        Assert.Contains("at least 320 × 180", small.Message, StringComparison.Ordinal);

        var big = await Assert.ThrowsAsync<MediaRefusedException>(() => UploadAsync(account, title, MediaKind.Cover, new byte[TitleMedia.MaxSourceBytes + 1], "Cover"));
        Assert.Contains("at most 10 MB", big.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<MediaRefusedException>(() => UploadAsync(account, title, MediaKind.Cover, TestImages.Png(800, 450), " "));

        var (stranger, _) = await SeedAsync();
        await Assert.ThrowsAsync<MediaRefusedException>(() => UploadAsync(stranger, title, MediaKind.Cover, TestImages.Png(800, 450), "Cover"));

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        Assert.False(await db.TitleMedia.AnyAsync(m => m.TitleId == title, Ct));
    }

    [Fact]
    public async Task A_malware_hit_rejects_the_image_and_pauses_the_developers_uploads()
    {
        var (account, title) = await SeedAsync();
        var media = await UploadAsync(account, title, MediaKind.Screenshot, TestImages.Png(800, 450), "Shot");
        _services.GetRequiredService<FakeMalwareScanResults>().Set(media.BlobName, new ScanVerdict(ScanOutcome.Malicious, "Trojan:Test"));

        Assert.False(await ProcessAsync(media.Id));

        var row = await RowAsync(media.Id);
        Assert.Equal(MediaState.Rejected, row.State);
        Assert.True(row.Violation);
        Assert.Contains("malware scan flagged", row.RejectReason, StringComparison.Ordinal);
        var paused = await Assert.ThrowsAsync<MediaRefusedException>(() => UploadAsync(account, title, MediaKind.Screenshot, TestImages.Png(800, 450), "Shot"));
        Assert.Contains("review", paused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_image_that_does_not_decode_is_a_violation_and_two_send_uploads_to_review()
    {
        var (account, title) = await SeedAsync();
        byte[] fake = [.. TestImages.Png(800, 450).AsSpan(0, 33), .. new byte[5000]];

        var first = await UploadAsync(account, title, MediaKind.Screenshot, fake, "Shot");
        Assert.False(await ProcessAsync(first.Id));
        var row = await RowAsync(first.Id);
        Assert.Equal(MediaState.Rejected, row.State);
        Assert.True(row.Violation);

        var second = await UploadAsync(account, title, MediaKind.Screenshot, fake, "Shot");
        Assert.False(await ProcessAsync(second.Id));
        await Assert.ThrowsAsync<MediaRefusedException>(() => UploadAsync(account, title, MediaKind.Screenshot, TestImages.Png(800, 450), "Shot"));
    }

    [Fact]
    public async Task A_scan_that_never_comes_back_rejects_the_image()
    {
        var (account, title) = await SeedAsync();
        var media = await UploadAsync(account, title, MediaKind.Screenshot, TestImages.Png(800, 450), "Shot");
        _services.GetRequiredService<FakeMalwareScanResults>().Set(media.BlobName, new ScanVerdict(ScanOutcome.Pending, "waiting"));

        Assert.False(await ProcessAsync(media.Id));
        Assert.Equal(MediaState.Scanning, (await RowAsync(media.Id)).State);

        _clock.Advance(TimeSpan.FromHours(3));
        Assert.False(await ProcessAsync(media.Id));
        var row = await RowAsync(media.Id);
        Assert.Equal(MediaState.Rejected, row.State);
        Assert.False(row.Violation);
    }

    [Fact]
    public async Task A_new_cover_replaces_the_old_one_once_it_is_published()
    {
        var (account, title) = await SeedAsync();
        var first = await UploadAsync(account, title, MediaKind.Cover, TestImages.Png(1200, 600), "Old cover");
        await ProcessAsync(first.Id);

        var second = await UploadAsync(account, title, MediaKind.Cover, TestImages.Webp(1400, 700), "New cover");
        await Assert.ThrowsAsync<MediaRefusedException>(() => UploadAsync(account, title, MediaKind.Cover, TestImages.Png(1200, 600), "Third"));
        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            Assert.Equal("Old cover", (await TitleMediaQueries.CoverThumbsAsync(db, [title], Ct))[title].AltText);
        }

        await ProcessAsync(second.Id);

        Assert.Equal(MediaState.Removed, (await RowAsync(first.Id)).State);
        Assert.Equal(MediaState.Published, (await RowAsync(second.Id)).State);
        await using var check = PostgresFixture.CreateContext(postgres.AppConnectionString);
        Assert.Equal("New cover", (await TitleMediaQueries.GalleryAsync(check, title, Ct)).Cover?.AltText);
    }

    [Fact]
    public async Task A_title_has_at_most_ten_screenshots_which_the_developer_can_reorder_and_remove()
    {
        var (account, title) = await SeedAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < TitleMedia.MaxScreenshots; i++)
        {
            ids.Add((await UploadAsync(account, title, MediaKind.Screenshot, TestImages.Png(320 + i, 180), $"Shot {i}")).Id);
        }

        var full = await Assert.ThrowsAsync<MediaRefusedException>(() => UploadAsync(account, title, MediaKind.Screenshot, TestImages.Png(800, 450), "One more"));
        Assert.Contains("at most 10 screenshots", full.Message, StringComparison.Ordinal);

        await With<TitleMediaPipeline>(p => p.RunOnceAsync(cancellationToken: Ct));
        await With<TitleMediaUploads>(u => u.MoveAsync(account, ids[1], earlier: true, Ct));
        await With<TitleMediaUploads>(u => u.RemoveAsync(account, ids[2], Ct));
        await With<TitleMediaUploads>(u => u.SetAltTextAsync(account, ids[0], "The title screen", Ct));

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var shots = (await TitleMediaQueries.GalleryAsync(db, title, Ct)).Screenshots;
        Assert.Equal(9, shots.Count);
        Assert.Equal(["Shot 1", "The title screen", "Shot 3"], shots.Take(3).Select(s => s.Full.AltText));

        // Someone else can't touch them.
        var (stranger, _) = await SeedAsync();
        await Assert.ThrowsAsync<MediaRefusedException>(() => With<TitleMediaUploads>(u => u.RemoveAsync(stranger, ids[0], Ct)));
    }

    [Fact]
    public async Task Images_are_served_only_where_their_title_is_visible()
    {
        var (account, title) = await SeedAsync();
        var media = await UploadAsync(account, title, MediaKind.Cover, TestImages.Png(800, 450), "Cover");
        await ProcessAsync(media.Id);
        var sha = (await RowAsync(media.Id)).ThumbSha256!;
        var (stranger, _) = await SeedAsync();

        // A draft: only its developer, as a preview.
        Assert.Equal(MediaAccess.OwnerOnly, await AccessAsync(sha, account));
        Assert.Null(await AccessAsync(sha, stranger));
        Assert.Null(await AccessAsync(sha, null));

        await UpdateTitleAsync(title, t => { t.SetPrice(TitlePrice.Free, _clock.GetUtcNow()); t.List(adultTitlesOpen: false, _clock.GetUtcNow()); });
        Assert.Equal(MediaAccess.Public, await AccessAsync(sha, null));

        await UpdateTitleAsync(title, t => t.Classify(ContentClassification.Mature, adultTitlesOpen: false, _clock.GetUtcNow()));
        Assert.Equal(MediaAccess.AgeGated, await AccessAsync(sha, null));

        // Held adult titles show nothing to buyers.
        await UpdateTitleAsync(title, t => t.Classify(ContentClassification.Adult, adultTitlesOpen: false, _clock.GetUtcNow()));
        Assert.Null(await AccessAsync(sha, stranger));
        Assert.Equal(MediaAccess.OwnerOnly, await AccessAsync(sha, account));

        // Removed images aren't served at all.
        await With<TitleMediaUploads>(u => u.RemoveAsync(account, media.Id, Ct));
        Assert.Null(await AccessAsync(sha, account));
        Assert.Null(await AccessAsync(new string('0', 64), account));
        Assert.Null(await AccessAsync("../../etc/passwd", account));
    }

    private async Task<TitleMedia> UploadAsync(Guid account, Guid title, MediaKind kind, byte[] bytes, string alt)
    {
        await using var scope = _services.CreateAsyncScope();
        using var stream = new MemoryStream(bytes);
        return await scope.ServiceProvider.GetRequiredService<TitleMediaUploads>().UploadAsync(account, title, kind, alt, stream, Ct);
    }

    private async Task<bool> ProcessAsync(Guid id)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TitleMediaPipeline>().ProcessAsync(id, Ct);
    }

    private async Task<MediaAccess?> AccessAsync(string sha, Guid? account)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TitleMediaServing>().AccessAsync(sha, account, Ct);
    }

    private async Task With<T>(Func<T, Task> action)
        where T : notnull
    {
        await using var scope = _services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<T>());
    }

    private async Task<TitleMedia> RowAsync(Guid id)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        return await db.TitleMedia.AsNoTracking().SingleAsync(m => m.Id == id, Ct);
    }

    private IQuarantineStore Quarantine() => _services.GetRequiredService<IQuarantineStore>();

    private async Task UpdateTitleAsync(Guid id, Action<Title> change)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        change(await db.Titles.SingleAsync(t => t.Id == id, Ct));
        await db.SaveChangesAsync(Ct);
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
}
