using System.Reflection;
using Xunit;

namespace Lari.AI.Observability.Contract.Tests;

/// <summary>
/// Proves the default run cannot touch Docker or the network: every test of the contract and live categories carries
/// a gate attribute that skips it unless the operator switched the category on, and the gate is closed by default.
/// </summary>
public class DefaultRunGuardTests
{
    private static readonly Type[] GatedClasses =
    [
        typeof(LokiContractTests),
        typeof(TempoAndAlloyContractTests),
        typeof(LiveTests),
    ];

    private static IEnumerable<(MethodInfo Method, FactAttribute Fact)> Tests() =>
        typeof(DefaultRunGuardTests).Assembly.GetTypes()
            .Where(static t => t != typeof(DefaultRunGuardTests))
            .SelectMany(static t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .SelectMany(static m => m.GetCustomAttributes<FactAttribute>(inherit: true).Select(f => (m, f)));

    [Fact]
    public void Gates_AreClosedUnlessTheCategoryIsExplicitlyEnabled()
    {
        Assert.NotNull(ObsGate.ContractSkipReason(_ => null));
        Assert.NotNull(ObsGate.ContractSkipReason(_ => string.Empty));
        Assert.NotNull(ObsGate.ContractSkipReason(_ => "true"));
        Assert.NotNull(ObsGate.ContractSkipReason(_ => "0"));
        Assert.Null(ObsGate.ContractSkipReason(name => name == ObsGate.ContractVariable ? "1" : null));

        Assert.NotNull(ObsGate.LiveSkipReason(_ => null));
        Assert.NotNull(ObsGate.LiveSkipReason(name => name == ObsGate.ContractVariable ? "1" : null));
        Assert.Null(ObsGate.LiveSkipReason(name => name == ObsGate.LiveVariable ? "1" : null));
    }

    [Fact]
    public void EveryContractAndLiveTest_UsesAGateAttributeAndACategoryTrait()
    {
        var gated = Tests().Where(static t => GatedClasses.Contains(t.Method.DeclaringType)).ToList();

        Assert.NotEmpty(gated);
        foreach (var (method, fact) in gated)
        {
            Assert.True(
                fact is ContractFactAttribute or LiveFactAttribute,
                $"{method.DeclaringType!.Name}.{method.Name} must use [ContractFact] or [LiveFact], not a plain fact");

            var category = method.DeclaringType!.GetCustomAttributes<TraitAttribute>()
                .Where(static t => t.Name == "Category").Select(static t => t.Value).Single();
            Assert.Equal(fact is ContractFactAttribute ? ObsGate.ContractCategory : ObsGate.LiveCategory, category);
        }
    }

    [Fact]
    public void NoTestOutsideTheGuardRunsWithoutAGate()
    {
        var ungated = Tests().Where(static t => t.Fact is not (ContractFactAttribute or LiveFactAttribute)).ToList();

        Assert.Empty(ungated);
    }

    [Fact]
    public void WithTheSwitchesUnset_EveryGatedTestIsSkippedWithAReason()
    {
        var contractOn = ObsGate.ContractSkipReason(ObsGate.FromEnvironment) is null;
        var liveOn = ObsGate.LiveSkipReason(ObsGate.FromEnvironment) is null;

        foreach (var (method, fact) in Tests().Where(static t => GatedClasses.Contains(t.Method.DeclaringType)))
        {
            var enabled = fact is ContractFactAttribute ? contractOn : liveOn;
            if (enabled) Assert.Null(fact.Skip);
            else Assert.False(string.IsNullOrWhiteSpace(fact.Skip), $"{method.Name} must be skipped by default");
        }
    }
}
