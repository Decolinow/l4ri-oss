using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Documents;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Tenant enablement of the "tesseract" module decides whether /api/fileupload/parse runs OCR.
/// The host uses the real document services, an in-memory enablement store and a counting OCR double.
/// </summary>
public sealed class CoreApiUploadOcrTenantTests
{
    private const string TenantHeader = "X-Test-Tenant";

    [Fact]
    public async Task FileUploadParse_RunsOcrOnlyForTenantsThatEnabledTesseract()
    {
        var workingDirectory = Path.Combine(
            Path.GetTempPath(),
            "l4ri-core-upload-ocr",
            Guid.NewGuid().ToString("N"));
        var ocr = new CountingOcrService();
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "tesseract", true, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services
            .AddControllers()
            .AddApplicationPart(typeof(Lari.AI.Api.Controllers.FileUploadController).Assembly);
        builder.Services
            .AddAuthentication(TenantAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TenantAuthenticationHandler>(
                TenantAuthenticationHandler.SchemeName,
                _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddLariCoreRateLimiting();
        builder.Services.AddSingleton<IModuleEnablementStore>(enablement);
        builder.Services.AddSingleton<IOcrService>(ocr);
        builder.Services.AddLariDocumentServices();
        builder.Services.AddSingleton<IAgentFileStore>(_ => new LocalAgentFileStore(workingDirectory));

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
            var address = Assert.Single(
                app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            var enabledBody = await UploadAsync(client, "tenant-a");
            var disabledBody = await UploadAsync(client, "tenant-b");

            Assert.Contains("--- OCR Extracted Text ---", enabledBody.GetProperty("content").GetString());
            var disabledContent = disabledBody.GetProperty("content").GetString();
            Assert.DoesNotContain("--- OCR Extracted Text ---", disabledContent);
            Assert.Contains("Body text", disabledContent);
            Assert.Equal(
                "skipped_module_disabled",
                disabledBody.GetProperty("metadata").GetProperty("ocr").GetString());
            Assert.Equal(1, ocr.Calls);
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

    private static async Task<JsonElement> UploadAsync(HttpClient client, string tenantId)
    {
        using var multipart = new MultipartFormDataContent();
        using var payload = new ByteArrayContent(CreateDocxWithImage());
        payload.Headers.ContentType = new MediaTypeHeaderValue(
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        multipart.Add(payload, "file", "image.docx");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/FileUpload/parse")
        {
            Content = multipart
        };
        request.Headers.Add(TenantHeader, tenantId);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static byte[] CreateDocxWithImage()
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text("Body text")))));
            var image = main.AddImagePart(ImagePartType.Png);
            using var pixels = new MemoryStream([0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
            image.FeedData(pixels);
        }

        return stream.ToArray();
    }

    private sealed class CountingOcrService : IOcrService
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<string> ExtractTextAsync(
            byte[] imageBytes,
            string? contentType = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult("recognised text");
        }
    }

    private sealed class TenantAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "upload-ocr-test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var tenant = Request.Headers[TenantHeader].ToString();
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "upload-user"),
                new Claim(ClaimTypes.Role, LariRoles.Administrator),
                new Claim(LariClaimTypes.TenantId, tenant)
            ],
            Scheme.Name);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
