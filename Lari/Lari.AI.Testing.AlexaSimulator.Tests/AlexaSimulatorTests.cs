using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Lari.AI.Testing.AlexaSimulator.Tests;

public sealed class AlexaSimulatorTests : IDisposable
{
    private readonly FixedTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly AlexaRequestSimulator _simulator;
    private readonly AlexaTestCertificates _untrusted;

    public AlexaSimulatorTests()
    {
        _simulator = new AlexaRequestSimulator(timeProvider: _time);
        _untrusted = new AlexaTestCertificates(_time);
    }

    public void Dispose()
    {
        _simulator.Dispose();
        _untrusted.Dispose();
    }

    [Fact]
    public async Task EachScenario_FailsAtItsOwnCheckAndNowhereElse()
    {
        using var stub = new AlexaAmazonStub(_simulator, _untrusted);
        using var client = new HttpClient(stub, disposeHandler: false);

        foreach (var scenario in AlexaScenarios.All(_simulator, _untrusted))
        {
            var verifier = new ReferenceVerifier(_simulator.Options, _simulator.Certificates.Root, client, _time);
            foreach (var earlier in scenario.Requests.SkipLast(1))
            {
                Assert.Equal(
                    AlexaCheck.None,
                    await verifier.VerifyAsync(earlier, TestContext.Current.CancellationToken));
            }

            var check = await verifier.VerifyAsync(scenario.Requests[^1], TestContext.Current.CancellationToken);

            Assert.True(check == scenario.FailedCheck, $"{scenario.Name}: failed at {check}");
            Assert.Equal(scenario.Outcome == AlexaExpectedOutcome.Accepted, check == AlexaCheck.None);
        }
    }

    [Fact]
    public void Scenarios_CoverEveryCheck()
    {
        var covered = AlexaScenarios.All(_simulator, _untrusted).Select(scenario => scenario.FailedCheck).ToHashSet();

        Assert.All(Enum.GetValues<AlexaCheck>(), check => Assert.Contains(check, covered));
    }

    [Fact]
    public void TestChains_AreNotTrustedByTheMachine()
    {
        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPem(_simulator.Certificates.Valid.ChainPem);

        Assert.True(ReferenceVerifier.ChainsTo(certificates, _simulator.Certificates.Root, _time.GetUtcNow()));
        Assert.False(ReferenceVerifier.ChainsTo(certificates, null, _time.GetUtcNow()));
        Assert.False(_simulator.Certificates.Root.HasPrivateKey);
    }

    [Fact]
    public void Ask_CarriesTheQueryAndThePerson()
    {
        var request = _simulator.Create(_simulator.Ask("apaga a luz da sala") with { PersonId = "person-1" });

        using var body = JsonDocument.Parse(request.Body);
        var content = body.RootElement.GetProperty("request");
        var intent = content.GetProperty("intent");
        var system = body.RootElement.GetProperty("context").GetProperty("System");
        Assert.Equal("AskIntent", intent.GetProperty("name").GetString());
        Assert.Equal(
            "apaga a luz da sala",
            intent.GetProperty("slots").GetProperty("query").GetProperty("value").GetString());
        Assert.Equal("person-1", system.GetProperty("person").GetProperty("personId").GetString());
        Assert.Equal(request.RequestId, content.GetProperty("requestId").GetString());
    }

    [Fact]
    public async Task Stub_RecordsProgressiveResponsesAndRefusesEverythingElse()
    {
        using var stub = new AlexaAmazonStub(_simulator, _untrusted);
        using var client = new HttpClient(stub, disposeHandler: false);

        using var sent = await client.PostAsync(
            new Uri(_simulator.Options.ApiEndpoint, "/v1/directives"),
            new StringContent("{}"),
            TestContext.Current.CancellationToken);
        using var other = await client.GetAsync(
            new Uri("https://s3.amazonaws.com/echo.api/unknown.pem"),
            TestContext.Current.CancellationToken);

        Assert.True(sent.IsSuccessStatusCode);
        Assert.False(other.IsSuccessStatusCode);
        Assert.Equal("{}", Assert.Single(stub.Directives).Body);
        Assert.Empty(stub.Downloads);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
