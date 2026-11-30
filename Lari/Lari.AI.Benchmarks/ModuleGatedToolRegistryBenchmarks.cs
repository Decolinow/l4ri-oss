using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
public class ModuleGatedToolRegistryBenchmarks
{
    private ModuleGatedToolRegistry _registry = null!;
    private const string EnabledToolName = "enabled-tool";
    private const string DisabledToolName = "disabled-tool";

    [Params(1, 50, 500)]
    public int ToolCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var tools = new List<ToolDescriptor>();
        for (var i = 0; i < ToolCount; i++)
        {
            var name = i == 0 ? EnabledToolName : i == 1 ? DisabledToolName : $"tool-{i}";
            var module = i == 0 ? "enabled-module" : i == 1 ? "disabled-module" : "test-module";
            tools.Add(new ToolDescriptor(name, "test", [])
            {
                OwnerModule = module
            });
        }

        var inner = new FakeToolRegistry(tools);
        var store = new InMemoryModuleEnablementStore();
        store.UpsertAsync(new ModuleEnablementRecord("tenant-1", "enabled-module", true, DateTimeOffset.UtcNow, "test")).AsTask().Wait();
        store.UpsertAsync(new ModuleEnablementRecord("tenant-1", "disabled-module", false, DateTimeOffset.UtcNow, "test")).AsTask().Wait();

        _registry = new ModuleGatedToolRegistry(inner, store);
    }

    [Benchmark(Baseline = true)]
    public async Task<ToolDescriptor?> GetDescriptor_EnabledTool()
        => await _registry.GetDescriptorAsync(EnabledToolName, "tenant-1");

    [Benchmark]
    public async Task<ToolDescriptor?> GetDescriptor_DisabledTool()
        => await _registry.GetDescriptorAsync(DisabledToolName, "tenant-1");

    private sealed class FakeToolRegistry(IReadOnlyList<ToolDescriptor> tools) : IToolRegistry
    {
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, string tenantId, CancellationToken cancellationToken = default)
            => ListAsync(query, cancellationToken);

        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(tools);

        public ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(tools.FirstOrDefault(t => t.Name == name));

        public ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, string tenantId, CancellationToken cancellationToken = default)
            => GetDescriptorAsync(name, cancellationToken);
    }
}
