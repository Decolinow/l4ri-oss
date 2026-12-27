using System.Reflection;
using System.Security.Claims;
using System.Text;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Agents.Files;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// <c>POST api/FileUpload/parse</c> against hostile input: a type that lies, a name with a path, the size cap, and a file that
/// another user or tenant tries to reach.
/// </summary>
public sealed class FileUploadSecurityTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lari-upload-security-{Guid.NewGuid():N}");
    private readonly LocalAgentFileStore _store;

    public FileUploadSecurityTests()
    {
        Directory.CreateDirectory(_root);
        _store = new LocalAgentFileStore(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class Extractor(Exception? failure = null, string text = "text") : IDocumentContentExtractor
    {
        public Task<DocumentContent> ExtractAsync(Stream stream, string fileName, string? contentType, CancellationToken cancellationToken = default)
            => failure is null ? Task.FromResult(new DocumentContent(text)) : Task.FromException<DocumentContent>(failure);
    }

    private FileUploadController Controller(Exception? failure = null, string tenant = "tenant-a", string? user = "alice", string text = "text")
    {
        var claims = new List<Claim> { new(LariClaimTypes.TenantId, tenant) };
        if (user is not null)
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, user));
        }

        return new FileUploadController(new Extractor(failure, text), _store, NullLogger<FileUploadController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) },
            },
        };
    }

    private static FormFile Form(string name, string contentType = "text/plain", string content = "hello")
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType,
        };
    }

    private static string Value(IActionResult result, string property)
    {
        var value = Assert.IsAssignableFrom<ObjectResult>(result).Value!;
        return (string)value.GetType().GetProperty(property)!.GetValue(value)!;
    }

    private string[] StoredFiles() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories);

    [Theory]
    [InlineData("../../../escape.txt")]
    [InlineData("..\\..\\escape.txt")]
    [InlineData("/etc/cron.d/escape")]
    [InlineData("C:\\Windows\\System32\\escape.dll")]
    [InlineData("name.tx/../../t")]
    public async Task ANameWithAPathNeverChoosesWhereTheFileIsWritten(string name)
    {
        var result = await Controller().UploadAndParse(Form(name), Ct);

        var id = Value(Assert.IsType<OkObjectResult>(result), "FileId");
        var relative = Value(result, "RelativePath");
        Assert.DoesNotContain("..", relative, StringComparison.Ordinal);
        Assert.DoesNotContain("escape", relative, StringComparison.Ordinal);
        Assert.StartsWith("uploads/", relative, StringComparison.Ordinal);
        Assert.All(StoredFiles(), path => Assert.StartsWith(id, Path.GetFileName(path), StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFileWhoseContentDoesNotMatchItsType_IsRefusedAndNothingStays()
    {
        var controller = Controller(new InvalidDataException("The file is not a text file: its content is binary."));

        var result = await controller.UploadAndParse(Form("report.pdf", "application/pdf", "not a pdf"), Ct);

        Assert.Equal("document_malformed", Value(Assert.IsType<BadRequestObjectResult>(result), "code"));
        Assert.Empty(StoredFiles());
    }

    [Fact]
    public async Task AnUnexpectedFailureTellsTheCallerNothingAboutItAndLeavesNoFile()
    {
        var controller = Controller(new IOException("C:\\private\\path\\detail"));

        var result = await controller.UploadAndParse(Form("notes.txt"), Ct);

        var error = Assert.IsType<ObjectResult>(result);
        Assert.Equal(500, error.StatusCode);
        Assert.DoesNotContain("private", Value(error, "message"), StringComparison.Ordinal);
        Assert.Empty(StoredFiles());
    }

    [Theory]
    [InlineData("pt-BR,pt;q=0.9", "Não há texto neste arquivo")]
    [InlineData("en-US", "No text could be extracted")]
    public async Task AFileWithoutText_WarnsInTheLanguageOfTheRequest(string acceptLanguage, string start)
    {
        var controller = Controller(text: "");
        controller.HttpContext.Request.Headers.AcceptLanguage = acceptLanguage;

        var result = await controller.UploadAndParse(Form("scan.pdf", "application/pdf"), Ct);

        Assert.StartsWith(start, Value(Assert.IsType<OkObjectResult>(result), "Warning"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEmptyOrMissingFileIsRefused()
    {
        Assert.IsType<BadRequestObjectResult>(await Controller().UploadAndParse(null!, Ct));
        Assert.IsType<BadRequestObjectResult>(await Controller().UploadAndParse(Form("empty.txt", content: ""), Ct));
        Assert.Empty(StoredFiles());
    }

    [Fact]
    public void TheRouteCapsTheRequestSizeAndNeedsASignedInCallerWithATenant()
    {
        var action = typeof(FileUploadController).GetMethod(nameof(FileUploadController.UploadAndParse))!;
        var limit = Assert.IsAssignableFrom<IRequestSizeLimitMetadata>(action.GetCustomAttribute<RequestSizeLimitAttribute>());

        Assert.Equal(25L * 1024 * 1024, limit.MaxRequestBodySize);
        Assert.NotNull(typeof(FileUploadController).GetCustomAttribute<AuthorizeAttribute>());
        Assert.NotNull(typeof(FileUploadController).GetCustomAttribute<RequireTenantClaimAttribute>());
    }

    [Theory]
    [InlineData("tenant-a", "bob")]
    [InlineData("tenant-b", "alice")]
    public async Task AFileOfOneCallerCannotBeReadOrDeletedByAnotherUserOrTenant(string tenant, string user)
    {
        var id = Value(await Controller().UploadAndParse(Form("notes.txt"), Ct), "FileId");

        Assert.Null(await _store.GetAsync(id, tenant, user, Ct));
        Assert.Null(await _store.OpenReadAsync(id, tenant, user, Ct));
        Assert.Null(await _store.ReadTextAsync(id, tenant, user, 100, Ct));
        Assert.Null(await _store.AttachToSessionAsync(id, tenant, user, "session-1", Ct));
        Assert.False(await _store.DeleteAsync(id, tenant, user, Ct));
        Assert.NotNull(await _store.GetAsync(id, "tenant-a", "alice", Ct));
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("..\\..\\x")]
    [InlineData("*")]
    public async Task AFileIdThatIsNotAnIdFindsNothing(string id)
    {
        await Controller().UploadAndParse(Form("notes.txt"), Ct);

        Assert.Null(await _store.GetAsync(id, "tenant-a", "alice", Ct));
        Assert.False(await _store.DeleteAsync(id, "tenant-a", "alice", Ct));
    }

    [Fact]
    public async Task ACallerWithoutAUserIdIsRefusedInsteadOfSharingOneFolder()
    {
        var result = await Controller(user: null).UploadAndParse(Form("notes.txt"), Ct);

        Assert.IsType<UnauthorizedResult>(result);
        Assert.Empty(StoredFiles());
    }
}
