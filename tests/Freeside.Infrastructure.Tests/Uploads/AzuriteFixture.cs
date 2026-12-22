using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Freeside.Infrastructure.Tests.Uploads;

/// <summary>Azurite's blob service (#104), the local stand-in for the quarantine account.</summary>
public sealed class AzuriteFixture : IAsyncLifetime
{
    /// <summary>Same image and digest as azurite in tools/regtest/compose.yml.</summary>
    public const string Image = "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec";

    // Azurite's published development key: not a secret.
    private const string _key = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";

    private readonly IContainer _container = new ContainerBuilder(Image)
        .WithCommand("azurite-blob", "--blobHost", "0.0.0.0", "--blobPort", "10000", "--skipApiVersionCheck", "--disableProductStyleUrl")
        .WithPortBinding(10000, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Azurite Blob service successfully listens"))
        .Build();

    public string ConnectionString =>
        $"DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey={_key};BlobEndpoint=http://{_container.Hostname}:{_container.GetMappedPublicPort(10000)}/devstoreaccount1;";

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

[CollectionDefinition(nameof(AzuriteStorage))]
public sealed class AzuriteStorage : ICollectionFixture<AzuriteFixture>;
