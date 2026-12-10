using System.Net;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.VoiceStudio.Exceptions;
using Lari.AI.Providers.VoiceStudio.VoiceCloning;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests;

/// <summary>The service status and profile removal that the voice-cloning client offers beyond the generic contract.</summary>
public sealed class VoiceStudioServiceOperationsTests
{
    private const string Health = "{\"status\":\"ok\",\"device\":\"cuda\",\"version\":\"0.5.6\"}";
    private const string Engines = "{\"active\":\"omnivoice\",\"active_model\":\"k2-fsa/OmniVoice\",\"backends\":[{\"id\":\"omnivoice\"}]}";
    private const string Loading = "{\"status\":\"loading\",\"sub_stage\":\"loading_weights\",\"loaded\":false,\"loading\":true}";
    private const string Ready = "{\"status\":\"ready\",\"loaded\":true,\"loading\":false}";

    private static HttpResponseMessage Answer(HttpRequestMessage request, string model)
    {
        var path = request.RequestUri!.AbsolutePath;
        return HttpResponses.Json(HttpStatusCode.OK, path.EndsWith("/health", StringComparison.Ordinal) ? Health
            : path.EndsWith("/model/status", StringComparison.Ordinal) ? model
            : Engines);
    }

    [Fact]
    public async Task TheStatusReadsTheActiveEngineAndModelAndTheServiceVersion()
    {
        var handler = new FakeHttpMessageHandler(request => Answer(request, Ready));
        IVoiceStudioServiceOperations client = Support.Cloning(handler, o => o.ApiKey = "k-123");

        var status = await client.GetServiceStatusAsync();

        Assert.Equal(new VoiceStudioServiceStatus("omnivoice", "k2-fsa/OmniVoice", "0.5.6", true), status);
        Assert.Equal(
            ["http://localhost:3900/health", "http://localhost:3900/engines/tts", "http://localhost:3900/model/status"],
            handler.Requests.Select(r => r.Uri!.ToString()));
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.All(handler.Requests, r => Assert.Equal("Bearer k-123", r.Header("Authorization")));
    }

    [Fact]
    public async Task TheActiveEngineIsReportedWhileTheWeightsAreStillLoading_SoTheStatusSaysSo()
    {
        var loading = await ((IVoiceStudioServiceOperations)Support.Cloning(new FakeHttpMessageHandler(r => Answer(r, Loading)))).GetServiceStatusAsync();
        Assert.Equal("omnivoice", loading.ActiveEngine);
        Assert.False(loading.ModelLoaded);

        var noRoute = new FakeHttpMessageHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/model/status", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : Answer(r, Ready));
        Assert.Null((await ((IVoiceStudioServiceOperations)Support.Cloning(noRoute)).GetServiceStatusAsync()).ModelLoaded);
    }

    [Fact]
    public async Task AStatusWithoutTheFieldsHasNulls_AndAFailedReadThrows()
    {
        var empty = await ((IVoiceStudioServiceOperations)Support.Cloning(Support.JsonHandler("{}"))).GetServiceStatusAsync();
        Assert.Equal(new VoiceStudioServiceStatus(null, null, null), empty);

        var down = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<VoiceStudioException>(() => ((IVoiceStudioServiceOperations)Support.Cloning(down)).GetServiceStatusAsync());
    }

    [Fact]
    public async Task DeleteSendsTheEscapedIdAndReportsSuccess()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "{\"deleted\":true}"));

        Assert.True(await ((IVoiceStudioServiceOperations)Support.Cloning(handler)).DeleteProfileAsync(" a b/c "));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("http://localhost:3900/profiles/a%20b%2Fc", request.Uri!.AbsoluteUri);
    }

    [Fact]
    public async Task DeleteOfAMissingProfileIsFalse_AndAnyOtherFailureThrows()
    {
        var missing = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.False(await ((IVoiceStudioServiceOperations)Support.Cloning(missing)).DeleteProfileAsync("gone"));

        var broken = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        await Assert.ThrowsAsync<VoiceStudioException>(() => ((IVoiceStudioServiceOperations)Support.Cloning(broken)).DeleteProfileAsync("x"));
        await Assert.ThrowsAsync<ArgumentException>(() => ((IVoiceStudioServiceOperations)Support.Cloning(broken)).DeleteProfileAsync(" "));
    }

    [Fact]
    public void TheFactoryClientOffersTheOperations()
    {
        var client = new VoiceStudioVoiceCloningClientFactory(
                new StubFactory(), Microsoft.Extensions.Options.Options.Create(new Configuration.VoiceStudioHostPolicy
                {
                    AllowedBaseHosts = ["localhost"], AllowInsecureLoopback = true
                }))
            .CreateClient("voicestudio-media", new Dictionary<string, string>());

        Assert.IsAssignableFrom<IVoiceCloningClient>(client);
        Assert.IsAssignableFrom<IVoiceStudioServiceOperations>(client);
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
    }
}
