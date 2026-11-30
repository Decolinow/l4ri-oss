using System.Net;
using Lari.AI.Providers.VoiceStudio.Exceptions;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests.Live;

/// <summary>
/// Offline tests of the live suite itself. They always run (no service, no network): the dry run executes every
/// scenario against a fake HTTP handler, and the gate and the failure messages are checked directly.
/// </summary>
public sealed class VoiceStudioLiveHarnessTests
{
    private const string TestKey = "vs-test-key-0123456789";
    private static readonly byte[] Wav = [82, 73, 70, 70, 1, 2, 3, 4];

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    [Fact]
    public async Task TheDryRunPassesEveryScenarioOverFakeHttp()
    {
        var profiles = new List<string> { "saved" };
        FakeHttpMessageHandler? handler = null;
        handler = new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/profiles")
            {
                var items = string.Join(",", profiles.Select(name => $$"""{"id":"id-{{name}}","name":"{{name}}","kind":"clone"}"""));
                return HttpResponses.Json(HttpStatusCode.OK, $$"""{"profiles":[{{items}}]}""");
            }

            if (request.Method == HttpMethod.Post && path == "/profiles")
            {
                // The handler records the multipart body before this runs; the clone name is in it.
                var body = handler!.Requests[^1].Body;
                var marker = body.IndexOf(VoiceStudioLiveScenarios.CloneNamePrefix, StringComparison.Ordinal);
                var name = body.Substring(marker, VoiceStudioLiveScenarios.CloneNamePrefix.Length + 32);
                profiles.Add(name);
                return HttpResponses.Json(HttpStatusCode.OK, $$"""{"id":"id-{{name}}","name":"{{name}}"}""");
            }

            return path == "/v1/audio/speech" || path.EndsWith("/audio", StringComparison.Ordinal)
                ? HttpResponses.Bytes(Wav, "audio/wav")
                : HttpResponses.Status(HttpStatusCode.NotFound);
        });
        var reference = Path.Combine(Path.GetTempPath(), $"l4ri-vs-dry-{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(reference, Wav, TestContext.Current.CancellationToken);
        try
        {
            var run = new VoiceStudioLiveRun(
                Env(
                    (VoiceStudioLiveVariables.Enable, "1"),
                    (VoiceStudioLiveVariables.ApiKey, TestKey),
                    (VoiceStudioLiveVariables.BaseUrl, "http://localhost:3900"),
                    (VoiceStudioLiveVariables.ProfileId, "id-saved"),
                    (VoiceStudioLiveVariables.ReferenceFile, reference),
                    (VoiceStudioLiveVariables.AllowClone, "1")),
                new PlainHttpClientFactory(handler));
            var token = TestContext.Current.CancellationToken;

            Assert.Null(run.SkipReason);
            await VoiceStudioLiveScenarios.ListsProfiles(run, token);
            await VoiceStudioLiveScenarios.SynthesizesAShortPhraseWithAnExistingProfile(run, token);
            await VoiceStudioLiveScenarios.ReadsReferenceAudio(run, token);
            await VoiceStudioLiveScenarios.ClonesAndLeavesOneRecord(run, token);

            Assert.Equal(1, profiles.Count(name => name.StartsWith(VoiceStudioLiveScenarios.CloneNamePrefix, StringComparison.Ordinal)));
            Assert.All(handler.Requests, r => Assert.Equal("localhost", r.Uri!.Host));
            Assert.All(handler.Requests, r => Assert.Equal($"Bearer {TestKey}", r.Header("Authorization")));
            Assert.Contains(handler.Requests, r => r.Uri!.AbsolutePath == "/v1/audio/speech");
        }
        finally
        {
            File.Delete(reference);
        }
    }

    [Fact]
    public void WithoutTheSwitchTheRunIsSkippedAndNoCallIsMade()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.OK));
        var run = new VoiceStudioLiveRun(Env((VoiceStudioLiveVariables.ApiKey, TestKey)), new PlainHttpClientFactory(handler));

        Assert.NotNull(run.SkipReason);
        Assert.Contains(VoiceStudioLiveVariables.Enable, run.SkipReason);
        Assert.DoesNotContain(TestKey, run.SkipReason);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void TheBaseUrlDefaultsToTheLocalServiceAndTheKeyIsOptional()
    {
        var run = new VoiceStudioLiveRun(
            Env((VoiceStudioLiveVariables.Enable, "1")), new PlainHttpClientFactory(new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.OK))));

        Assert.Null(run.SkipReason);
        Assert.Equal("http://localhost:3900", run.BaseUrl);
        Assert.Null(run.ProfileId);
        Assert.False(run.CloneAllowed);
    }

    [Fact]
    public async Task AnUnexpectedAnswerFailsWithTheHttpStatusAndNeverTheKey()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.Unauthorized, """{"detail":"bad credentials"}"""));
        var run = new VoiceStudioLiveRun(
            Env((VoiceStudioLiveVariables.Enable, "1"), (VoiceStudioLiveVariables.ApiKey, TestKey)),
            new PlainHttpClientFactory(handler));

        var failure = await Assert.ThrowsAsync<VoiceStudioException>(
            () => VoiceStudioLiveScenarios.ListsProfiles(run, TestContext.Current.CancellationToken));

        Assert.Contains("401", failure.Message);
        Assert.DoesNotContain(TestKey, failure.Message);
    }
}
