namespace Freeside.Web.Tests.Accounts;

public sealed class MailpitImageTests
{
    [Fact]
    public void Tests_use_the_same_mailpit_image_as_the_regtest_stack()
    {
        var compose = File.ReadAllLines(Path.Combine(RepoRoot(), "tools", "regtest", "compose.yml"));
        var service = Array.FindIndex(compose, line => line.TrimEnd() == "  mailpit:");
        Assert.True(service >= 0, "mailpit service not found in tools/regtest/compose.yml");

        var image = compose.Skip(service + 1)
            .Select(line => line.Trim())
            .First(line => line.StartsWith("image:", StringComparison.Ordinal))["image:".Length..].Trim();

        Assert.Equal(AuthServices.MailpitImage, image);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Freeside.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Freeside.slnx not found above " + AppContext.BaseDirectory);
    }
}
