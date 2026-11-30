using BenchmarkDotNet.Attributes;
using Lari.AI.Runtime.Integrations.ManagedApi;
using System.Text.Json.Nodes;

namespace Lari.AI.Benchmarks;

/// <summary>
/// <c>ApiToolTemplate.Render</c>/<c>RenderPlain</c> runs on every managed
/// API tool invocation (endpoint, headers, body) — a distinct regex
/// templating engine from <see cref="PlaceholderSubstitutionBenchmarks"/>'s
/// <c>${{...}}</c> syntax (this one is <c>{{...}}</c>, admin-authored
/// per-tool, spec §API tools). Internal type, exposed to this project via
/// <c>InternalsVisibleTo</c> in Lari.AI.Runtime's AssemblyInfo.
/// </summary>
[MemoryDiagnoser]
public class ApiToolTemplateBenchmarks
{
    private const string EndpointTemplate = "https://api.example.com/orders/{{orderId}}?verbose={{verbose}}";
    private const string BodyTemplate =
        """{"customer":"{{customer}}","message":"Hello, {{customer}}!","amount":{{amount}},"note":"{{note}}"}""";

    private JsonObject _arguments = null!;

    [GlobalSetup]
    public void Setup()
    {
        _arguments = new JsonObject
        {
            ["orderId"] = "ord_12345",
            ["verbose"] = true,
            ["customer"] = "Ada Lovelace",
            ["amount"] = 199.90,
            ["note"] = "Priority shipping, handle with care."
        };
    }

    [Benchmark(Baseline = true)]
    public string RenderEndpoint_UriEncoded()
        => ApiToolTemplate.Render(EndpointTemplate, _arguments, encodeForUri: true);

    [Benchmark]
    public string RenderJsonBody()
        => ApiToolTemplate.Render(BodyTemplate, _arguments, encodeForUri: false);

    [Benchmark]
    public string RenderPlain()
        => ApiToolTemplate.RenderPlain(BodyTemplate, _arguments);
}
