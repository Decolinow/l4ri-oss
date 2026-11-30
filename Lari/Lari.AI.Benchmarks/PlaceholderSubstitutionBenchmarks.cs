using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;

namespace Lari.AI.Benchmarks;

/// <summary>
/// Placeholder substitution runs on every tool invocation and MCP server
/// launch (spec §18.6). System placeholders (userid/tenantid/runid/...)
/// never touch the registry or a resolver; an unknown name always does a
/// registry lookup that misses. Both are realistic steady-state shapes for
/// an admin-authored template.
/// </summary>
[MemoryDiagnoser]
public class PlaceholderSubstitutionBenchmarks
{
    private const string SystemOnlyTemplate =
        "tenant={{tenantId}} user={{userId}} session={{sessionId}} run={{runId}} agent={{agentId}} at {{utcNow}}";
    private const string MixedTemplate =
        "Authorization: Bearer ${{secret:api-key}}\nX-Tenant: ${{tenantId}}\nX-Custom: ${{custom-header-value}}";
    private const string NoPlaceholdersTemplate =
        "A plain string with no placeholder syntax at all, representative of most template fields in practice.";

    private DefaultPlaceholderTextSubstitutionService _service = null!;

    [GlobalSetup]
    public void Setup()
    {
        _service = DefaultPlaceholderTextSubstitutionService.CreateDefault(
            new InMemoryPlaceholderRegistry(),
            toolPipeline: null);
    }

    private PlaceholderResolutionContext NewContext() => new()
    {
        RunId = AgentRunId.Create(),
        AgentId = AgentId.Create(),
        AgentName = "benchmark-agent",
        TenantId = "tenant-1",
        UserId = "user-1",
        SessionId = "session-1",
        Trust = PlaceholderTrust.OperatorTemplate
    };

    [Benchmark(Baseline = true)]
    public async Task<string> NoPlaceholders()
        => await _service.SubstituteAsync(NoPlaceholdersTemplate, NewContext());

    [Benchmark]
    public async Task<string> SystemPlaceholders_ColdContext()
        => await _service.SubstituteAsync(SystemOnlyTemplate, NewContext());

    [Benchmark]
    public async Task<string> SystemPlaceholders_WarmContext()
    {
        var context = NewContext();
        await _service.SubstituteAsync(SystemOnlyTemplate, context);
        return await _service.SubstituteAsync(SystemOnlyTemplate, context);
    }

    [Benchmark]
    public async Task<string> UnknownPlaceholder_RegistryMiss()
        => await _service.SubstituteAsync(MixedTemplate, NewContext());
}
