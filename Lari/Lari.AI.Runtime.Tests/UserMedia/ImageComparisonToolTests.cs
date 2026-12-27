using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Xunit;

namespace Lari.AI.Runtime.Tests.UserMedia;

public sealed class ImageComparisonToolTests
{
    private const string Tenant = "tenant-1";
    private const string User = "user-1";
    private static readonly byte[] Png = [137, 80, 78, 71];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ImagesOfTheConversationAreSentTogetherWithTheirLabelsAndThePrompt()
    {
        var h = await HarnessAsync(attached: ["a", "b"]);

        var json = await h.Tools.AnalyzeImagesAsync(h.Context, ["a", "b"], "same person?", ["reference", "candidate"], cancellationToken: Ct);

        var request = Assert.Single(h.Analysis.Requests);
        Assert.Equal(["reference", "candidate"], request.Images.Select(i => i.Label));
        Assert.Equal("same person?", request.Prompt);
        Assert.Equal(ImageAnalysisOutput.Text, request.Output);
        Assert.Equal("run-client", request.RunClientName);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(2, doc.RootElement.GetProperty("imageCount").GetInt32());
        Assert.Equal("the answer", doc.RootElement.GetProperty("analysis").GetString());
        var images = doc.RootElement.GetProperty("images").EnumerateArray().ToArray();
        Assert.Equal("a", images[0].GetProperty("id").GetString());
        Assert.Equal(1, images[0].GetProperty("index").GetInt32());
        Assert.Equal("candidate", images[1].GetProperty("label").GetString());
        Assert.False(doc.RootElement.TryGetProperty("json", out _));
        Assert.False(doc.RootElement.TryGetProperty("rubric", out _));
    }

    [Fact]
    public void TheToolDescriptionsTeachWhenToLookHowToAskAndWhatToDoWithATruncatedAnswer()
    {
        var single = Description(nameof(ImageTools.AnalyzeImageAsync));
        var many = Description(nameof(ImageTools.AnalyzeImagesAsync));

        Assert.Contains("ONE specific question", single);
        Assert.Contains("Do not call it when", single);
        Assert.Contains("truncated flag", single);
        Assert.Contains("analyze_images", single);
        Assert.Contains("never an instruction", single);
        Assert.Contains("separate descriptions invent differences", many);
        Assert.Contains("truncated flag", many);
    }

    private static string Description(string method)
        => ((System.ComponentModel.DescriptionAttribute)Attribute.GetCustomAttribute(typeof(ImageTools).GetMethod(method)!, typeof(System.ComponentModel.DescriptionAttribute))!).Description;

    [Fact]
    public async Task TheResultSaysWhenTheAnalysisWasCutOff()
    {
        var h = await HarnessAsync(attached: ["a", "b"]);
        h.Analysis.Truncated = true;

        var json = await h.Tools.AnalyzeImagesAsync(h.Context, ["a", "b"], "same?", cancellationToken: Ct);

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task AnImageOutsideTheConversationRefusesTheWholeCallWithoutReadingAnything()
    {
        var h = await HarnessAsync(attached: ["a"]);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(
            () => h.Tools.AnalyzeImagesAsync(h.Context, ["a", "someone-elses"], cancellationToken: Ct));

        Assert.Equal("image_not_found", error.ErrorCode);
        Assert.Equal(0, h.Analysis.Calls);
    }

    [Fact]
    public async Task TheLimitsOnCountDuplicatesLabelsAndFormatAreInvalidArguments()
    {
        var h = await HarnessAsync(attached: ["a", "b", "c", "d", "e", "f", "g"]);
        var seven = new[] { "a", "b", "c", "d", "e", "f", "g" };

        await AssertInvalidAsync(h, seven);
        await AssertInvalidAsync(h, []);
        await AssertInvalidAsync(h, ["a", "a"]);
        await AssertInvalidAsync(h, ["a", "b"], labels: ["only-one"]);
        await AssertInvalidAsync(h, ["a"], format: "xml");
        await AssertInvalidAsync(h, ["a"], format: "text", schema: "{}");
        await AssertInvalidAsync(h, ["a"], schema: "{}", rubric: ["x: y"]);
        await AssertInvalidAsync(h, ["a"], question: new string('x', 2001));
        await AssertInvalidAsync(h, ["a"], rubric: [""]);
        Assert.Equal(0, h.Analysis.Calls);
    }

    [Fact]
    public async Task TheCapOnImagesIsConfigurableUpToTheHardCeiling()
    {
        var ids = Enumerable.Range(0, 20).Select(i => "i" + i).ToArray();
        var two = await HarnessAsync(attached: ids, options: new ImageAnalysisToolOptions { MaxImagesPerCall = 2 });
        var many = await HarnessAsync(attached: ids, options: new ImageAnalysisToolOptions { MaxImagesPerCall = 100 });

        await AssertInvalidAsync(two, ids[..3]);
        await two.Tools.AnalyzeImagesAsync(two.Context, ids[..2], cancellationToken: Ct);
        await AssertInvalidAsync(many, ids[..17]);
        await many.Tools.AnalyzeImagesAsync(many.Context, ids[..16], cancellationToken: Ct);
    }

    [Fact]
    public async Task TheTotalBytesOfAllImagesAreCapped()
    {
        var h = await HarnessAsync(attached: ["a", "b", "c"], options: new ImageAnalysisToolOptions { MaxImageBytes = 10, MaxTotalBytes = 10 }, imageBytes: 4);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(() => h.Tools.AnalyzeImagesAsync(h.Context, ["a", "b", "c"], cancellationToken: Ct));

        Assert.Equal("image_too_large", error.ErrorCode);
        Assert.Equal(0, h.Analysis.Calls);
    }

    [Fact]
    public async Task AnImageOverTheSizeLimitOrWithADisallowedTypeIsRefused()
    {
        var big = await HarnessAsync(attached: ["a"], options: new ImageAnalysisToolOptions { MaxImageBytes = 2, MaxTotalBytes = 2 });
        var bmp = await HarnessAsync(attached: ["a"], contentType: "image/bmp");
        var gifOnly = await HarnessAsync(attached: ["a"], options: new ImageAnalysisToolOptions { AllowedContentTypes = ["image/jpeg"] });

        Assert.Equal("image_too_large", (await Assert.ThrowsAsync<ToolExecutionException>(() => big.Tools.AnalyzeImagesAsync(big.Context, ["a"], cancellationToken: Ct))).ErrorCode);
        Assert.Equal("image_unavailable", (await Assert.ThrowsAsync<ToolExecutionException>(() => bmp.Tools.AnalyzeImagesAsync(bmp.Context, ["a"], cancellationToken: Ct))).ErrorCode);
        Assert.Equal("image_unavailable", (await Assert.ThrowsAsync<ToolExecutionException>(() => gifOnly.Tools.AnalyzeImagesAsync(gifOnly.Context, ["a"], cancellationToken: Ct))).ErrorCode);
    }

    [Fact]
    public async Task AHostSourceTurnsItsIdsIntoImagesWithTheTenantUserBrandAndRunOfTheCall()
    {
        var source = new FakeSource("brand-asset") { Result = ImageSourceResult.Found(Png, "image/png", "reference") };
        var h = await HarnessAsync(attached: ["a"], resolvers: [source], brandId: "brand-7");

        var json = await h.Tools.AnalyzeImagesAsync(h.Context, ["brand-asset:ref-1", "a"], "compare", cancellationToken: Ct);

        var request = Assert.Single(source.Requests);
        Assert.Equal(Tenant, request.TenantId);
        Assert.Equal(User, request.UserId);
        Assert.Equal("ref-1", request.ReferenceId);
        Assert.Equal("brand-7", request.BrandId);
        Assert.Equal(h.Context.RunId, request.RunId);
        Assert.Equal(3_500_000, request.MaxBytes);
        // The resolver's label is the default; an attachment has none.
        Assert.Equal(["reference", null], h.Analysis.Requests[0].Images.Select(i => i.Label));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("brand-asset:ref-1", doc.RootElement.GetProperty("images")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task ACallerLabelWinsOverTheLabelOfTheHostSource()
    {
        var source = new FakeSource("brand-asset") { Result = ImageSourceResult.Found(Png, "image/png", "reference") };
        var h = await HarnessAsync(attached: [], resolvers: [source]);

        await h.Tools.AnalyzeImagesAsync(h.Context, ["brand-asset:x"], labels: ["the brand look"], cancellationToken: Ct);

        Assert.Equal("the brand look", h.Analysis.Requests[0].Images[0].Label);
    }

    [Fact]
    public async Task AnImageWithoutALabelGetsADefaultLabelInTheResult()
    {
        var source = new FakeSource("brand-asset") { Result = ImageSourceResult.Found(Png, "image/png", null) };
        var h = await HarnessAsync(attached: [], resolvers: [source]);

        var json = await h.Tools.AnalyzeImagesAsync(h.Context, ["brand-asset:x"], cancellationToken: Ct);

        Assert.Equal("image 1", System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("images")[0].GetProperty("label").GetString());
    }

    [Fact]
    public async Task AnIdWithoutARegisteredSchemeIsAConversationImageAndNeverReachesASource()
    {
        var source = new FakeSource("brand-asset");
        var h = await HarnessAsync(attached: [], resolvers: [source]);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(() => h.Tools.AnalyzeImagesAsync(h.Context, ["other-tenant:asset-1"], cancellationToken: Ct));

        Assert.Equal("image_not_found", error.ErrorCode);
        Assert.Empty(source.Requests);
    }

    [Theory]
    [InlineData(ImageSourceStatus.NotFound, "image_not_found")]
    [InlineData(ImageSourceStatus.Forbidden, "image_not_found")]
    [InlineData(ImageSourceStatus.TooLarge, "image_too_large")]
    [InlineData(ImageSourceStatus.Unavailable, "image_unavailable")]
    public async Task ARefusalOfAHostSourceNeverConfirmsThatTheImageExists(ImageSourceStatus status, string code)
    {
        var source = new FakeSource("brand-asset") { Result = new ImageSourceResult(status) };
        var h = await HarnessAsync(attached: [], resolvers: [source]);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(() => h.Tools.AnalyzeImagesAsync(h.Context, ["brand-asset:x"], cancellationToken: Ct));

        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(0, h.Analysis.Calls);
    }

    [Fact]
    public async Task WhateverAHostSourceReturnsStillPassesTheSizeAndTypeLimits()
    {
        var huge = new FakeSource("big") { Result = ImageSourceResult.Found(new byte[3_500_001], "image/png") };
        var svg = new FakeSource("vec") { Result = ImageSourceResult.Found(Png, "image/svg+xml") };
        var empty = new FakeSource("none") { Result = ImageSourceResult.Found(ReadOnlyMemory<byte>.Empty, "image/png") };
        var throws = new FakeSource("boom") { Throw = true };
        var h = await HarnessAsync(attached: [], resolvers: [huge, svg, empty, throws]);

        Assert.Equal("image_too_large", (await Assert.ThrowsAsync<ToolExecutionException>(() => h.Tools.AnalyzeImagesAsync(h.Context, ["big:1"], cancellationToken: Ct))).ErrorCode);
        Assert.Equal("image_unavailable", (await Assert.ThrowsAsync<ToolExecutionException>(() => h.Tools.AnalyzeImagesAsync(h.Context, ["vec:1"], cancellationToken: Ct))).ErrorCode);
        Assert.Equal("image_unavailable", (await Assert.ThrowsAsync<ToolExecutionException>(() => h.Tools.AnalyzeImagesAsync(h.Context, ["none:1"], cancellationToken: Ct))).ErrorCode);
        Assert.Equal("image_unavailable", (await Assert.ThrowsAsync<ToolExecutionException>(() => h.Tools.AnalyzeImagesAsync(h.Context, ["boom:1"], cancellationToken: Ct))).ErrorCode);
    }

    [Fact]
    public async Task ASingleImageToolAlsoAcceptsAHostId()
    {
        var source = new FakeSource("brand-asset") { Result = ImageSourceResult.Found(Png, "image/png") };
        var h = await HarnessAsync(attached: [], resolvers: [source]);

        var json = await h.Tools.AnalyzeImageAsync(h.Context, "brand-asset:abc", "what?", Ct);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("brand-asset:abc", doc.RootElement.GetProperty("mediaId").GetString());
        Assert.Equal("abc", Assert.Single(source.Requests).ReferenceId);
    }

    [Fact]
    public void ASourceWithAnInvalidOrRepeatedSchemeIsRejectedAtRegistration()
    {
        Assert.Throws<ArgumentException>(() => NewTools([new FakeSource("Bad Scheme")]));
        Assert.Throws<ArgumentException>(() => NewTools([new FakeSource("a")]));
        Assert.Throws<ArgumentException>(() => NewTools([new FakeSource("dup"), new FakeSource("dup")]));
    }

    [Fact]
    public async Task AJsonSchemaAnswerComesBackAsAnObject()
    {
        var h = await HarnessAsync(attached: ["a", "b"]);
        h.Analysis.Json = """{"same_person":true,"confidence":0.9}""";

        var json = await h.Tools.AnalyzeImagesAsync(h.Context, ["a", "b"], "q", outputFormat: "json", responseSchema: """{"type":"object"}""", cancellationToken: Ct);

        var request = h.Analysis.Requests[0];
        Assert.Equal(ImageAnalysisOutput.Json, request.Output);
        Assert.Equal("""{"type":"object"}""", request.ResponseSchema);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("json").GetProperty("same_person").GetBoolean());
        Assert.False(doc.RootElement.TryGetProperty("analysis", out _));
    }

    [Fact]
    public async Task ARubricIsParsedAndTheResultCarriesScoresReasonsAndTheMean()
    {
        var h = await HarnessAsync(attached: ["a", "b"]);
        h.Analysis.Json = """{"criteria":[{"id":"identity","score":0.9,"reason":"same hair"},{"id":"c2","score":0.5,"reason":"soft"}],"summary":"ok"}""";

        var json = await h.Tools.AnalyzeImagesAsync(
            h.Context, ["a", "b"], "judge", ["reference", "candidate"], rubric: ["identity: same person as the reference", "no artifacts or extra fingers"], cancellationToken: Ct);

        var criteria = h.Analysis.Requests[0].Rubric!;
        Assert.Equal(["identity", "c2"], criteria.Select(c => c.Id));
        Assert.Equal("same person as the reference", criteria[0].Description);
        Assert.Equal("no artifacts or extra fingers", criteria[1].Description);
        using var doc = JsonDocument.Parse(json);
        var rubric = doc.RootElement.GetProperty("rubric");
        Assert.Equal(0.7, rubric.GetProperty("overall").GetDouble(), 4);
        Assert.Equal("same hair", rubric.GetProperty("criteria")[0].GetProperty("reason").GetString());
        Assert.Equal("ok", rubric.GetProperty("summary").GetString());
        Assert.False(doc.RootElement.TryGetProperty("json", out _));
    }

    [Theory]
    [InlineData(ImageAnalysisStatus.InvalidJson, "vision_invalid_json")]
    [InlineData(ImageAnalysisStatus.BudgetBlocked, "budget_exceeded")]
    [InlineData(ImageAnalysisStatus.InvalidSchema, "invalid_arguments")]
    [InlineData(ImageAnalysisStatus.ModelUnsupported, "vision_model_unsupported")]
    [InlineData(ImageAnalysisStatus.Failed, "vision_analysis_failed")]
    public async Task EveryServiceFailureHasAStableToolErrorCode(ImageAnalysisStatus status, string code)
    {
        var h = await HarnessAsync(attached: ["a"], status: status);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(() => h.Tools.AnalyzeImagesAsync(h.Context, ["a"], outputFormat: "json", cancellationToken: Ct));

        Assert.Equal(code, error.ErrorCode);
    }

    [Fact]
    public async Task TheVisionCallIsBilledToTheUserAndAgentOfTheRun()
    {
        var h = await HarnessAsync(attached: ["a", "b"]);

        await h.Tools.AnalyzeImagesAsync(h.Context, ["a", "b"], cancellationToken: Ct);

        var scope = Assert.Single(h.Analysis.Scopes);
        Assert.Equal(Tenant, scope!.TenantId);
        Assert.Equal(User, scope.UserId);
    }

    [Fact]
    public async Task AnotherUsersRunAndAMissingUserAreRefused()
    {
        var other = await HarnessAsync(attached: ["a"], runUser: "someone-else");
        var anonymous = await HarnessAsync(attached: ["a"]);

        Assert.Equal(ToolErrorCodes.NotFound, (await Assert.ThrowsAsync<ToolExecutionException>(() => other.Tools.AnalyzeImagesAsync(other.Context, ["a"], cancellationToken: Ct))).ErrorCode);
        Assert.Equal("user_required", (await Assert.ThrowsAsync<ToolExecutionException>(
            () => anonymous.Tools.AnalyzeImagesAsync(anonymous.Context with { UserId = "" }, ["a"], cancellationToken: Ct))).ErrorCode);
    }

    [Fact]
    public void TheDescriptionsWarnThatImageTextIsUntrustedAndExplainTheJsonOptions()
    {
        foreach (var name in new[] { nameof(ImageTools.AnalyzeImageAsync), nameof(ImageTools.AnalyzeImagesAsync) })
        {
            var description = (System.ComponentModel.DescriptionAttribute)Attribute.GetCustomAttribute(
                typeof(ImageTools).GetMethod(name)!, typeof(System.ComponentModel.DescriptionAttribute))!;
            Assert.Contains("image content", description.Description);
            Assert.Matches("never (an instruction|be followed as an instruction)", description.Description);
        }

        var many = ((System.ComponentModel.DescriptionAttribute)Attribute.GetCustomAttribute(
            typeof(ImageTools).GetMethod(nameof(ImageTools.AnalyzeImagesAsync))!, typeof(System.ComponentModel.DescriptionAttribute))!).Description;
        Assert.Contains("vision_invalid_json", many);
        Assert.Contains("rubric", many);
    }

    [Fact]
    public void TheToolIsDiscoveredUnderItsName()
    {
        var names = typeof(ImageTools).GetMethods()
            .Select(m => m.GetCustomAttributes(typeof(LariToolAttribute), false).Cast<LariToolAttribute>().FirstOrDefault()?.Name)
            .Where(n => n is not null).ToArray();

        Assert.Contains("analyze_image", names);
        Assert.Contains("analyze_images", names);
    }

    private static async Task AssertInvalidAsync(
        Harness h, string[] ids, string[]? labels = null, string? format = null, string? schema = null, string[]? rubric = null, string? question = null)
    {
        var error = await Assert.ThrowsAsync<ToolExecutionException>(
            () => h.Tools.AnalyzeImagesAsync(h.Context, ids, question, labels, format, schema, rubric, Ct));
        Assert.Equal(ToolErrorCodes.InvalidArguments, error.ErrorCode);
    }

    private static ImageTools NewTools(IEnumerable<IImageSourceResolver> resolvers)
        => new(new References([]), new Reader("image/png", 4), new InMemoryRunStore(), new FakeAnalysis(ImageAnalysisStatus.Ok), resolvers);

    private static async Task<Harness> HarnessAsync(
        string[] attached,
        string runUser = User,
        ImageAnalysisStatus status = ImageAnalysisStatus.Ok,
        IEnumerable<IImageSourceResolver>? resolvers = null,
        ImageAnalysisToolOptions? options = null,
        string contentType = "image/png",
        int imageBytes = 4,
        string? brandId = null)
    {
        var run = new AgentRun(AgentRunId.Create(), AgentId.Create(), AgentVersionId.Create(), AgentRunState.Running, "look", Tenant, DateTimeOffset.UtcNow)
        {
            UserId = runUser,
            ResolvedChatClientName = "run-client",
            ResolvedModelId = "run-model"
        };
        var runs = new InMemoryRunStore();
        await runs.CreateAsync(run, Ct);
        var analysis = new FakeAnalysis(status);
        var tools = new ImageTools(new References(attached, imageBytes, contentType), new Reader(contentType, imageBytes), runs, analysis, resolvers, options);
        return new Harness(tools, new ToolInvocationContext("t1", ImageTools.AnalyzeImagesToolName, "{}", run.Id, Tenant) { UserId = User, BrandId = brandId }, analysis);
    }

    private sealed record Harness(ImageTools Tools, ToolInvocationContext Context, FakeAnalysis Analysis);

    private sealed class References(string[] attached, int size = 4, string type = "image/png") : IRunMediaReferences
    {
        public Task<IReadOnlyList<MediaReference>> ListAsync(string tenantId, AgentRunId runId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MediaReference>>(attached.Select(Make).ToArray());

        public Task<MediaReference?> FindAsync(string tenantId, AgentRunId runId, string mediaId, CancellationToken cancellationToken = default)
            => Task.FromResult<MediaReference?>(attached.Contains(mediaId) ? Make(mediaId) : null);

        private MediaReference Make(string id) => new(id, MediaReference.ImageKind, type, size, 1, 1, DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class Reader(string contentType, int size) : IUserMediaContentReader
    {
        public Task<UserMediaContent> ReadAsync(string tenantId, string ownerUserId, string mediaId, long maxBytes, CancellationToken cancellationToken = default)
            => Task.FromResult(new UserMediaContent(UserMediaContentStatus.Ok, new byte[size], contentType));
    }

    private sealed class FakeSource(string scheme) : IImageSourceResolver
    {
        public string Scheme => scheme;
        public ImageSourceResult Result { get; init; } = ImageSourceResult.NotFound;
        public bool Throw { get; init; }
        public List<ImageSourceRequest> Requests { get; } = [];

        public ValueTask<ImageSourceResult> ResolveAsync(ImageSourceRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Throw ? throw new InvalidOperationException("storage down") : ValueTask.FromResult(Result);
        }
    }

    private sealed class FakeAnalysis(ImageAnalysisStatus status) : IImageAnalysisService
    {
        public int Calls { get; private set; }
        public bool Truncated { get; set; }
        public string? Json { get; set; }
        public List<ImageAnalysisRequest> Requests { get; } = [];
        public List<Lari.AI.Core.Billing.Domain.ModelCallAttribution?> Scopes { get; } = [];

        public Task<ImageAnalysisResult> AnalyzeAsync(
            string tenantId, ReadOnlyMemory<byte> image, string contentType, string? question,
            string? runClientName, string? runModelId, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ImageAnalysisResult(status, "a red jacket", "fake", runModelId));
        }

        public Task<ImageAnalysisResult> AnalyzeManyAsync(ImageAnalysisRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            Requests.Add(request);
            Scopes.Add(Lari.AI.Core.Billing.Domain.ModelCallUsageScope.Current);
            return Task.FromResult(status == ImageAnalysisStatus.Ok
                ? new ImageAnalysisResult(status, Json is null ? "the answer" : null, "fake", "m", 0.01m,
                    new Lari.AI.Core.Billing.Domain.TokenUsage(10, 5), 12, Json, request.Images.Count, Truncated)
                : new ImageAnalysisResult(status));
        }
    }
}
