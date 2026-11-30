using System.Net;
using System.Net.Sockets;
using Azure.Storage.Blobs;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Testcontainers.Azurite;
using Xunit;

[assembly: AssemblyFixture(typeof(Lari.AI.Storage.Integration.Tests.StorageIntegrationInfrastructureFixture))]

namespace Lari.AI.Storage.Integration.Tests;

/// <summary>Selects external or disposable infrastructure for cloud storage contract tests.</summary>
/// <remarks>
/// <c>LARI_TEST_INFRA_MODE</c> accepts <c>auto</c> (default), <c>external</c>,
/// or <c>testcontainers</c>. The latter requires a Docker-compatible runtime.
/// External services are used only when their <c>LARI_TEST_*</c> variable is set
/// explicitly; there are no built-in endpoints.
/// </remarks>
public sealed class StorageIntegrationInfrastructureFixture : IAsyncLifetime
{
    private const string S3MockImage = "adobe/s3mock:5.2.3";
    private const int S3MockPort = 9090;
    private const string FakeGcsServerImage = "fsouza/fake-gcs-server:1.54.0";
    private const int FakeGcsServerPort = 4443;

    private IContainer? _s3Mock;
    private AzuriteContainer? _azurite;
    private IContainer? _fakeGcs;

    public async ValueTask InitializeAsync()
    {
        var mode = StorageIntegrationInfrastructureMode.Parse(
            Environment.GetEnvironmentVariable("LARI_TEST_INFRA_MODE"));

        try
        {
            await ConfigureS3Async(mode);
            await ConfigureAzureBlobAsync(mode);
            await ConfigureGcsAsync(mode);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_s3Mock is not null)
        {
            await _s3Mock.DisposeAsync();
        }

        if (_azurite is not null)
        {
            await _azurite.DisposeAsync();
        }

        if (_fakeGcs is not null)
        {
            await _fakeGcs.DisposeAsync();
        }
    }

    private async Task ConfigureS3Async(StorageIntegrationInfrastructureMode mode)
    {
        if (mode.UsesExternal && await IsExternalS3AvailableAsync())
        {
            return;
        }

        if (!mode.UsesContainers)
        {
            return;
        }

        try
        {
            _s3Mock = new ContainerBuilder(S3MockImage)
                .WithPortBinding(S3MockPort, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(
                    request => request.ForPort(S3MockPort).ForPath("/favicon.ico")))
                .Build();
            await _s3Mock.StartAsync();
            StorageIntegrationInfrastructure.UseS3(
                $"http://{_s3Mock.Hostname}:{_s3Mock.GetMappedPublicPort(S3MockPort)}",
                StorageIntegrationInfrastructure.ContainerS3AccessKey,
                StorageIntegrationInfrastructure.ContainerS3SecretKey);
        }
        catch when (!mode.RequiresContainers)
        {
            _s3Mock = null;
        }
    }

    private async Task ConfigureAzureBlobAsync(StorageIntegrationInfrastructureMode mode)
    {
        if (mode.UsesExternal && await IsExternalAzureBlobAvailableAsync())
        {
            return;
        }

        if (!mode.UsesContainers)
        {
            return;
        }

        try
        {
            _azurite = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:3.37.0")
                .WithEnvironment("AZURITE_SKIP_API_VERSION_CHECK", "true")
                .Build();
            await _azurite.StartAsync();
            var blobEndpoint = new UriBuilder(
                Uri.UriSchemeHttp,
                "127.0.0.1",
                _azurite.GetMappedPublicPort(AzuriteBuilder.BlobPort),
                AzuriteBuilder.AccountName)
                .Uri
                .GetLeftPart(UriPartial.Path)
                .TrimEnd('/');
            var connectionString = string.Join(
                ";",
                "DefaultEndpointsProtocol=http",
                $"AccountName={AzuriteBuilder.AccountName}",
                $"AccountKey={AzuriteBuilder.AccountKey}",
                $"BlobEndpoint={blobEndpoint}");
            StorageIntegrationInfrastructure.UseAzureBlob(connectionString);

            if (mode.RequiresContainers)
            {
                var client = new BlobServiceClient(connectionString);
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await foreach (var _ in client.GetBlobContainersAsync(cancellationToken: cancellation.Token))
                {
                    break;
                }
            }
        }
        catch when (!mode.RequiresContainers)
        {
            _azurite = null;
        }
    }

    private async Task ConfigureGcsAsync(StorageIntegrationInfrastructureMode mode)
    {
        if (mode.UsesExternal && await StorageIntegrationInfrastructure.TryConnectGcsAsync())
        {
            return;
        }

        if (!mode.UsesContainers)
        {
            return;
        }

        try
        {
            var hostPort = FindAvailableTcpPort();
            _fakeGcs = new ContainerBuilder(FakeGcsServerImage)
                .WithCommand(
                    "-scheme", "http",
                    "-port", FakeGcsServerPort.ToString(),
                    "-external-url", $"http://127.0.0.1:{hostPort}")
                .WithPortBinding((ushort)hostPort, (ushort)FakeGcsServerPort)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(FakeGcsServerPort))
                .Build();
            await _fakeGcs.StartAsync();
            StorageIntegrationInfrastructure.UseGcs(
                "127.0.0.1",
                hostPort);
        }
        catch when (!mode.RequiresContainers)
        {
            _fakeGcs = null;
        }
    }

    private static async Task<bool> IsExternalS3AvailableAsync()
    {
        var client = await StorageIntegrationInfrastructure.TryConnectS3Async();
        if (client is null)
        {
            return false;
        }

        client.Dispose();
        return true;
    }

    private static async Task<bool> IsExternalAzureBlobAvailableAsync()
    {
        var client = await StorageIntegrationInfrastructure.TryConnectAzureBlobAsync();
        if (client is null)
        {
            return false;
        }

        return true;
    }

    private static int FindAvailableTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

internal readonly record struct StorageIntegrationInfrastructureMode(
    bool UsesExternal,
    bool UsesContainers,
    bool RequiresContainers)
{
    public static StorageIntegrationInfrastructureMode Parse(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "auto" => new(true, true, false),
            "external" => new(true, false, false),
            "testcontainers" => new(false, true, true),
            _ => throw new InvalidOperationException(
                "LARI_TEST_INFRA_MODE must be 'auto', 'external', or 'testcontainers'.")
        };
}
