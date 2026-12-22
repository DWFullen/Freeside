using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Payments;
using Freeside.Core.Payments.Fakes;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Tests.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Freeside.Infrastructure.Tests.Catalog;

/// <summary>The developer's side of the catalog (#68): ownership, store page, pricing, changelogs, listing and delisting.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class TitleManagementTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ServiceProvider _services = null!;

    public ValueTask InitializeAsync()
    {
        var options = new PaymentOptions();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new RailHealth(TimeProvider.System, new OptionsBox<PaymentOptions>(options)));
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<PaymentOptions>>(new OptionsBox<PaymentOptions>(options));
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<PlatformPaymentOptions>>(new OptionsBox<PlatformPaymentOptions>(new PlatformPaymentOptions()));
        services.AddSingleton<IRateSource>(new FakeRateSource(TimeProvider.System));
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped(p => new PaymentService(
            p.GetRequiredService<FreesideDbContext>(), p.GetRequiredService<IUnitOfWork>(), p.GetRequiredService<ILedgerWriter>(),
            [], [], TimeProvider.System, NullLogger<PaymentService>.Instance));
        services.AddFreesideMessaging();
        services.AddScoped<CheckoutRails>();
        services.AddScoped<FeeAccounts>();
        services.AddScoped<PlatformPayments>();
        services.AddScoped<TitleListing>();
        services.AddScoped<TitleManagement>();
        _services = services.BuildServiceProvider(validateScopes: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task A_developer_creates_and_edits_their_own_title()
    {
        var account = await SeedDeveloperAsync();

        var created = await Titles(t => t.CreateAsync(account, "Star-Drift", "Star Drift", Ct));
        Assert.Equal("star-drift", created.Slug);
        await Titles(t => t.UpdateStorePageAsync(account, created.Id, "Star Drift", "A space game.", "# Fly\n\nFar.", "Any 64-bit CPU", "Violence, strong language, violence", Ct));

        var managed = await Titles(t => t.GetAsync(account, created.Id, Ct));
        Assert.Equal("A space game.", managed.Title.Summary);
        Assert.Equal(["strong language", "violence"], managed.Title.ContentDescriptors);
        await Assert.ThrowsAsync<TitleEditRefusedException>(() => Titles(t => t.CreateAsync(account, "star-drift", "Again", Ct)));
    }

    [Fact]
    public async Task Another_developer_cannot_see_or_change_a_title()
    {
        var owner = await SeedDeveloperAsync();
        var other = await SeedDeveloperAsync();
        var title = await Titles(t => t.CreateAsync(owner, "mine", "Mine", Ct));

        await Assert.ThrowsAsync<TitleNotFoundException>(() => Titles(t => t.GetAsync(other, title.Id, Ct)));
        await Assert.ThrowsAsync<TitleNotFoundException>(() => Titles(t => t.UpdateStorePageAsync(other, title.Id, "Hijacked", null, null, null, null, Ct)));
        await Assert.ThrowsAsync<TitleNotFoundException>(() => Titles(t => t.SetPriceAsync(other, title.Id, TitlePrice.Free, Ct)));
        await Assert.ThrowsAsync<TitleNotFoundException>(() => Titles(t => t.DelistAsync(other, title.Id, Ct)));
        await Assert.ThrowsAsync<TitleNotFoundException>(() => Titles(t => t.ListAsync(other, title.Id, "c", ownershipAttested: true, Ct)));
        await Assert.ThrowsAsync<TitleNotFoundException>(() => Titles(t => t.MineAsync(Guid.NewGuid(), Ct)));
        Assert.Equal("Mine", (await Titles(t => t.GetAsync(owner, title.Id, Ct))).Title.Name);
    }

    [Fact]
    public async Task Every_pricing_mode_is_stored_and_changes_are_in_the_ledger()
    {
        var account = await SeedDeveloperAsync();
        var title = await Titles(t => t.CreateAsync(account, "priced", "Priced", Ct));

        foreach (var price in new[] { TitlePrice.Fixed(PriceAmount.Usd(999)), TitlePrice.Fixed(PriceAmount.InSats(21_000)), TitlePrice.PayWhatYouWant(PriceAmount.Usd(100), PriceAmount.Usd(500)), TitlePrice.Free })
        {
            await Titles(t => t.SetPriceAsync(account, title.Id, price, Ct));
            Assert.Equal(price, (await Titles(t => t.GetAsync(account, title.Id, Ct))).Title.Price);
        }

        Assert.Equal(4L, await PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString, $"SELECT count(*) FROM ledger_entries WHERE subject_id = '{title.Id:D}' AND entry_type = 'title.price'"));
    }

    [Fact]
    public async Task Listing_needs_the_listing_fee()
    {
        var account = await SeedDeveloperAsync();
        var title = await Titles(t => t.CreateAsync(account, "unpaid", "Unpaid", Ct));
        await Titles(t => t.SetPriceAsync(account, title.Id, TitlePrice.Fixed(PriceAmount.Usd(500)), Ct));

        var refused = await Assert.ThrowsAsync<TitleEditRefusedException>(() => Titles(t => t.ListAsync(account, title.Id, "c", ownershipAttested: true, Ct)));
        Assert.Contains("listing fee", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delisting_stops_sales_and_leaves_builds_and_entitlements_alone()
    {
        var account = await SeedDeveloperAsync();
        var title = await Titles(t => t.CreateAsync(account, "delist-me", "Delist Me", Ct));
        await Titles(t => t.SetPriceAsync(account, title.Id, TitlePrice.Fixed(PriceAmount.Usd(500)), Ct));
        await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString, $"UPDATE titles SET status = 'Listed', first_listed_at = now() WHERE id = '{title.Id:D}'");
        await AddBuildAsync(title.Id, "1.0");
        var builds = await CountAsync($"SELECT count(*) FROM builds WHERE title_id = '{title.Id:D}'");

        await Titles(t => t.DelistAsync(account, title.Id, Ct));

        var managed = await Titles(t => t.GetAsync(account, title.Id, Ct));
        Assert.Equal(TitleStatus.Delisted, managed.Title.Status);
        Assert.False(managed.Title.IsOnSale);
        Assert.Equal(builds, await CountAsync($"SELECT count(*) FROM builds WHERE title_id = '{title.Id:D}'"));
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE subject_id = '{title.Id:D}' AND entry_type = 'title.status' AND next_state = 'Delisted'"));
    }

    [Fact]
    public async Task An_adult_rating_moves_a_listed_title_to_the_holding_queue_without_rejecting_it()
    {
        var account = await SeedDeveloperAsync();
        var title = await Titles(t => t.CreateAsync(account, "rated", "Rated", Ct));
        await Titles(t => t.SetPriceAsync(account, title.Id, TitlePrice.Fixed(PriceAmount.Usd(500)), Ct));
        await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString, $"UPDATE titles SET status = 'Listed', first_listed_at = now() WHERE id = '{title.Id:D}'");

        await Titles(t => t.ClassifyAsync(account, title.Id, ContentClassification.Adult, Ct));

        Assert.Equal(TitleStatus.Held, (await Titles(t => t.GetAsync(account, title.Id, Ct))).Title.Status);
    }

    [Fact]
    public async Task Changelogs_belong_to_versions_with_builds()
    {
        var account = await SeedDeveloperAsync();
        var title = await Titles(t => t.CreateAsync(account, "logged", "Logged", Ct));
        await Assert.ThrowsAsync<TitleEditRefusedException>(() => Titles(t => t.SetChangelogAsync(account, title.Id, "1.0", "First.", Ct)));

        await AddBuildAsync(title.Id, "1.0");
        await Titles(t => t.SetChangelogAsync(account, title.Id, "1.0", "First.", Ct));
        await Titles(t => t.SetChangelogAsync(account, title.Id, "1.0", "First release.", Ct));

        var managed = await Titles(t => t.GetAsync(account, title.Id, Ct));
        Assert.Equal("First release.", Assert.Single(managed.Versions).Changelog);
    }

    [Theory]
    [InlineData("")]
    [InlineData("No Spaces")]
    [InlineData("-dash")]
    public async Task Bad_addresses_are_refused(string slug)
    {
        var account = await SeedDeveloperAsync();

        await Assert.ThrowsAsync<TitleEditRefusedException>(() => Titles(t => t.CreateAsync(account, slug, "Name", Ct)));
    }

    private async Task<T> Titles<T>(Func<TitleManagement, Task<T>> action)
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TitleManagement>());
    }

    private async Task Titles(Func<TitleManagement, Task> action)
    {
        await using var scope = _services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<TitleManagement>());
    }

    private Task<long> CountAsync(string sql) => PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString, sql);

    private async Task AddBuildAsync(Guid titleId, string version)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        db.Builds.Add(new Build(Guid.NewGuid(), titleId, BuildOs.Linux, version, Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), 10, "game.zip", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(Ct);
    }

    private async Task<Guid> SeedDeveloperAsync()
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var now = DateTimeOffset.UtcNow;
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
        db.Users.Add(user);
        db.Developers.Add(new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", now));
        await db.SaveChangesAsync(Ct);
        return user.Id;
    }
}
