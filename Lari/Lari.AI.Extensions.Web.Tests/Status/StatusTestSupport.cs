using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Extensions.Web.Status;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Extensions.Web.Tests.Status;

/// <summary>A clock a test moves by hand.</summary>
internal sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>A contributor whose behaviour a test sets and whose calls it counts.</summary>
internal sealed class FakeContributor(string key, StatusScope scope, Func<StatusContext, CancellationToken, ValueTask<StatusSection>>? collect = null)
    : ISystemStatusContributor
{
    private int _calls;

    public string Key { get; } = key;

    public StatusScope Scope { get; } = scope;

    public int Calls => Volatile.Read(ref _calls);

    public ValueTask<StatusSection> CollectAsync(StatusContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return collect is null
            ? ValueTask.FromResult(new StatusSection(Key, StatusSeverity.Ok, null, new { value = Key }, []))
            : collect(context, cancellationToken);
    }
}

internal static class StatusTestHost
{
    public static ServiceProvider Build(
        IEnumerable<ISystemStatusContributor> contributors,
        Dictionary<string, string?>? configuration = null,
        TimeProvider? clock = null,
        Action<IServiceCollection>? more = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(configuration ?? []).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHealthChecks();
        services.AddSingleton<IModuleRegistry>(new InMemoryModuleRegistry(
            [new ModuleDescriptor("anthropic", ModuleCategory.ModelProvider, "Anthropic")]));
        services.AddSingleton<IModuleEnablementStore>(new InMemoryModuleEnablementStore());
        services.AddSingleton<IConfiguration>(config);
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        services.AddSingleton<IRunStore, InMemoryRunStore>();
        services.AddSingleton<IBackgroundActionStore, InMemoryBackgroundActionStore>();
        services.AddLariSystemStatus(config);
        foreach (var contributor in contributors)
        {
            services.AddSingleton(contributor);
        }

        more?.Invoke(services);
        return services.BuildServiceProvider();
    }
}
