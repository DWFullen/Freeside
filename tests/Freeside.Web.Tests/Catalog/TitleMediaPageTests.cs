using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Freeside.Core.Catalog;
using Freeside.Core.Media;
using Freeside.Infrastructure;
using Freeside.Infrastructure.Media;
using Freeside.Infrastructure.Tests;
using Freeside.Infrastructure.Tests.Media;
using Freeside.Web.Tests.Accounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Web.Tests.Catalog;

/// <summary>
/// Title media end to end (#205): the developer's form, the worker's pipeline, the pages that show
/// them, and <c>/media/{sha256}.webp</c> serving only what the viewer may see.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed partial class TitleMediaPageTests(AuthServices services)
{
    private static readonly string _root = Path.Combine(Path.GetTempPath(), "freeside-media-web-" + Guid.NewGuid().ToString("N"));

    private static readonly Dictionary<string, string?> _settings = new()
    {
        ["Uploads:Adapter"] = "Fake",
        ["Uploads:Scanner"] = "Fake",
        ["Uploads:FakeRoot"] = Path.Combine(_root, "quarantine"),
        ["Artifacts:Adapter"] = "Fake",
        ["Artifacts:FakeRoot"] = Path.Combine(_root, "artifacts"),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_cover_and_a_screenshot_go_from_the_form_to_every_page_that_shows_the_title()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var developer = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, developer);
        var developerId = await SignedIn.DeveloperAsync(services, accountId);
        var (titleId, developerSlug, titleSlug) = await SeedTitleAsync(developerId);
        var page = new Uri($"/developer/titles/{titleId}", UriKind.Relative);

        using (var cover = await UploadAsync(developer, page, "Cover", TestImages.JpegWithExif(1200, 600), "cover.png", "A knight on a cliff"))
        {
            Assert.Equal(HttpStatusCode.Redirect, cover.StatusCode);
        }

        using (var shot = await UploadAsync(developer, page, "Screenshot", TestImages.Png(1600, 900), "shot.png", "Fighting the first boss"))
        {
            Assert.Equal(HttpStatusCode.Redirect, shot.StatusCode);
        }

        var editing = await developer.GetStringAsync(page, Ct);
        Assert.Equal(2, CountOf(editing, "data-testid=\"media-scanning\""));

        Assert.Equal(2, await RunWorkerPassAsync());

        editing = await developer.GetStringAsync(page, Ct);
        var draftImage = ImageSrc().Match(editing).Groups[1].Value;
        Assert.StartsWith("/media/", draftImage, StringComparison.Ordinal);

        // A draft's images: its developer sees them, nobody else does, and nothing caches them.
        using var anonymous = factory.CreateClient();
        using (var mine = await developer.GetAsync(new Uri(draftImage, UriKind.Relative), Ct))
        using (var theirs = await anonymous.GetAsync(new Uri(draftImage, UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
            Assert.Equal("image/webp", mine.Content.Headers.ContentType?.MediaType);
            Assert.Contains("no-store", mine.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NotFound, theirs.StatusCode);
        }

        await ListAsync(titleId);

        var product = await anonymous.GetStringAsync(new Uri($"/{developerSlug}/{titleSlug}", UriKind.Relative), Ct);
        Assert.Contains("class=\"cover\"", product, StringComparison.Ordinal);
        Assert.Contains("alt=\"A knight on a cliff\"", product, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"screenshots\"", product, StringComparison.Ordinal);
        Assert.Contains("alt=\"Fighting the first boss\"", product, StringComparison.Ordinal);
        Assert.Contains("width=\"1200\" height=\"600\"", product, StringComparison.Ordinal);

        var storefront = await anonymous.GetStringAsync(new Uri($"/{developerSlug}", UriKind.Relative), Ct);
        Assert.Contains("alt=\"A knight on a cliff\"", storefront, StringComparison.Ordinal);
        var home = await anonymous.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Contains("alt=\"A knight on a cliff\"", home, StringComparison.Ordinal);

        // Every image on the page is served from this site, cacheable for good once the title is public.
        foreach (Match match in ImageSrc().Matches(product))
        {
            var src = match.Groups[1].Value;
            Assert.Matches("^/media/[0-9a-f]{64}\\.webp$", src);
            using var image = await anonymous.GetAsync(new Uri(src, UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, image.StatusCode);
            Assert.Equal("image/webp", image.Content.Headers.ContentType?.MediaType);
            Assert.Equal("public, max-age=31536000, immutable", image.Headers.CacheControl?.ToString());
            Assert.Equal("nosniff", string.Join(",", image.Headers.GetValues("X-Content-Type-Options")));
            var bytes = await image.Content.ReadAsByteArrayAsync(Ct);
            Assert.Equal(ImageTypes.Webp, ImageTypes.Read(bytes)?.Kind);
            Assert.True(bytes.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(TestImages.GpsMarker)) < 0);

            using var again = new HttpRequestMessage(HttpMethod.Get, new Uri(src, UriKind.Relative));
            again.Headers.IfNoneMatch.Add(image.Headers.ETag!);
            using var notModified = await anonymous.SendAsync(again, Ct);
            Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        }
    }

    [Fact]
    public async Task A_file_that_is_not_an_image_is_refused_on_the_form_with_the_reason()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        var (titleId, _, _) = await SeedTitleAsync(await SignedIn.DeveloperAsync(services, accountId));
        var page = new Uri($"/developer/titles/{titleId}", UriKind.Relative);

        using var response = await UploadAsync(client, page, "Screenshot", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray(), "shot.png", "Shot");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("must be PNG, JPEG or WebP", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        await using var db = PostgresFixture.CreateContext(services.AppConnectionString);
        Assert.False(await db.TitleMedia.AnyAsync(m => m.TitleId == titleId, Ct));
    }

    [Fact]
    public async Task Unknown_or_malformed_media_paths_are_not_found()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();

        foreach (var path in new[] { $"/media/{new string('a', 64)}.webp", "/media/..%2F..%2Fetc%2Fpasswd.webp", $"/media/{new string('a', 64)}.png", "/media/x" })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    // The worker's own composition, with the same fake stores as the web host, for one pipeline pass.
    private async Task<int> RunWorkerPassAsync()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(_settings)
        {
            ["Bitcoin:Network"] = "regtest",
            ["Database:ConnectionString"] = services.AppConnectionString,
            ["Database:Authentication"] = "Password",
        });
        Worker.WorkerServices.Configure(builder.Services, builder.Configuration);
        using var worker = builder.Build();
        await using var scope = worker.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TitleMediaPipeline>().RunOnceAsync(cancellationToken: Ct);
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, Uri page, string kind, byte[] bytes, string fileName, string alt)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, page);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(token), "__RequestVerificationToken" },
            { new StringContent(kind), "ImageKind" },
            { new StringContent(alt), "ImageAlt" },
        };
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "Image", fileName);
        return await client.PostAsync(new Uri(page + "?handler=Media", UriKind.Relative), form, Ct);
    }

    private async Task<(Guid TitleId, string DeveloperSlug, string TitleSlug)> SeedTitleAsync(Guid developerId)
    {
        await using var db = PostgresFixture.CreateContext(services.AppConnectionString);
        var title = new Title(Guid.NewGuid(), developerId, "game-" + Guid.NewGuid().ToString("N")[..8], "Media Game", DateTimeOffset.UtcNow);
        db.Titles.Add(title);
        await db.SaveChangesAsync(Ct);
        var slug = await db.Developers.Where(d => d.Id == developerId).Select(d => d.Slug).SingleAsync(Ct);
        return (title.Id, slug, title.Slug);
    }

    private async Task ListAsync(Guid titleId)
    {
        await using var db = PostgresFixture.CreateContext(services.AppConnectionString);
        var title = await db.Titles.SingleAsync(t => t.Id == titleId, Ct);
        title.SetPrice(TitlePrice.Free, DateTimeOffset.UtcNow);
        title.List(adultTitlesOpen: false, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(Ct);
    }

    private static int CountOf(string text, string value) => (text.Length - text.Replace(value, "", StringComparison.Ordinal).Length) / value.Length;

    [GeneratedRegex("<img[^>]* src=\"([^\"]+)\"")]
    private static partial Regex ImageSrc();
}
