using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Agents.Files;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiUploadKestrelTests
{
    private const long MaxUploadBytes = 25L * 1024 * 1024;

    [Fact]
    public async Task FileUpload_RejectsRequestBodyAbove25MiBBeforeParsing()
    {
        var workingDirectory = Path.Combine(
            Path.GetTempPath(),
            "l4ri-core-upload-kestrel",
            Guid.NewGuid().ToString("N"));
        var extractor = new RecordingDocumentContentExtractor();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services
            .AddControllers()
            .AddApplicationPart(typeof(Lari.AI.Api.Controllers.FileUploadController).Assembly);
        builder.Services
            .AddAuthentication(UploadTestAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, UploadTestAuthenticationHandler>(
                UploadTestAuthenticationHandler.SchemeName,
                _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddLariCoreRateLimiting();
        builder.Services.AddSingleton<IDocumentContentExtractor>(extractor);
        builder.Services.AddSingleton<IAgentFileStore>(
            _ => new LocalAgentFileStore(workingDirectory));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseRateLimiter();
        app.UseAuthorization();
        app.MapControllers();

        var serverStarted = false;
        try
        {
            await app.StartAsync(TestContext.Current.CancellationToken);
            serverStarted = true;
            var server = app.Services.GetRequiredService<IServer>();
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
            Assert.NotNull(addresses);
            var address = Assert.Single(addresses);

            using var client = new HttpClient { BaseAddress = new Uri(address) };
            using var multipart = new MultipartFormDataContent();
            using var payload = new ByteArrayContent(new byte[checked((int)MaxUploadBytes + 1)]);
            payload.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            multipart.Add(payload, "file", "over-limit.txt");
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                "/api/FileUpload/parse")
            {
                Content = multipart
            };
            request.Headers.ExpectContinue = true;

            HttpResponseMessage? response = null;
            var connectionClosedDuringUpload = false;
            try
            {
                response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    TestContext.Current.CancellationToken);
            }
            catch (HttpRequestException exception) when (IsOversizedUploadConnectionClose(exception))
            {
                // Kestrel can close HTTP/1.1 while HttpClient is still writing the
                // over-limit body, before HttpClient exposes the 413 response.
                connectionClosedDuringUpload = true;
            }

            if (response is not null)
            {
                using (response)
                {
                    Assert.True(
                        response.StatusCode is HttpStatusCode.BadRequest
                            or HttpStatusCode.RequestEntityTooLarge,
                        $"Kestrel did not reject the oversized upload; received {(int)response.StatusCode} {response.StatusCode}.");
                }
            }
            else
            {
                Assert.True(connectionClosedDuringUpload, "Kestrel did not return a response or close the over-limit upload.");
            }

            Assert.Equal(0, extractor.InvocationCount);
            Assert.False(Directory.Exists(workingDirectory));
        }
        finally
        {
            if (serverStarted)
            {
                await app.StopAsync(CancellationToken.None);
            }

            if (Directory.Exists(workingDirectory))
            {
                Directory.Delete(workingDirectory, recursive: true);
            }
        }
    }

    private static bool IsOversizedUploadConnectionClose(HttpRequestException exception)
        => exception.GetBaseException() is SocketException
        {
            SocketErrorCode: SocketError.Shutdown or SocketError.ConnectionReset or SocketError.ConnectionAborted
        };

    private sealed class RecordingDocumentContentExtractor : IDocumentContentExtractor
    {
        private int _invocationCount;

        public int InvocationCount => Volatile.Read(ref _invocationCount);

        public Task<DocumentContent> ExtractAsync(
            Stream stream,
            string fileName,
            string? contentType,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _invocationCount);
            return Task.FromResult(new DocumentContent(string.Empty));
        }
    }

    private sealed class UploadTestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "upload-test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "upload-user"),
                new Claim(ClaimTypes.Role, LariRoles.Administrator),
                new Claim(LariClaimTypes.TenantId, "upload-tenant")
            ],
            Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
