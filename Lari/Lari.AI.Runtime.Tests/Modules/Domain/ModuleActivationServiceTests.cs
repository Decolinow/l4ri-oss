using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.Domain;

/// <summary>
/// Covers <see cref="ModuleActivationService"/> — the hook that lets a
/// module run tenant-scoped setup (e.g. seeding agents) the moment it is
/// enabled, per the host's module lifecycle contract.
/// </summary>
public sealed class ModuleActivationServiceTests
{
    private sealed class RecordingHandler(string moduleName) : IModuleActivationHandler
    {
        public string ModuleName { get; } = moduleName;
        public List<string> EnabledCalls { get; } = [];
        public List<string> DisabledCalls { get; } = [];

        public Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken)
        {
            EnabledCalls.Add(tenantId);
            return Task.CompletedTask;
        }

        public Task OnDisabledAsync(string tenantId, CancellationToken cancellationToken)
        {
            DisabledCalls.Add(tenantId);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingChangeHandler : IModuleActivationHandler
    {
        public string ModuleName => "sample-module";
        public Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task OnConfigurationChangedAsync(string tenantId, CancellationToken cancellationToken)
            => throw new InvalidOperationException("boom");
    }

    private sealed class ChangeHandler(string moduleName) : IModuleActivationHandler
    {
        public string ModuleName { get; } = moduleName;
        public List<string> Changes { get; } = [];
        public Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task OnConfigurationChangedAsync(string tenantId, CancellationToken cancellationToken)
        {
            Changes.Add(tenantId);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task NotifyConfigurationChangedAsync_ReachesTheModulesHandlers_EvenAfterOneFails()
    {
        var matching = new ChangeHandler("sample-module");
        var other = new ChangeHandler("other");
        var service = CreateService(new InMemoryModuleEnablementStore(), new FailingChangeHandler(), matching, other);

        await service.NotifyConfigurationChangedAsync("tenant-a", "sample-module", TestContext.Current.CancellationToken);

        Assert.Equal(["tenant-a"], matching.Changes);
        Assert.Empty(other.Changes);
    }

    private static ModuleActivationService CreateService(
        IModuleEnablementStore store, params IModuleActivationHandler[] handlers)
        => new(store, handlers, NullLogger<ModuleActivationService>.Instance);

    [Fact]
    public async Task SetEnabledAsync_FirstEnable_InvokesMatchingHandlerOnce()
    {
        var store = new InMemoryModuleEnablementStore();
        var handler = new RecordingHandler("sample-module");
        var service = CreateService(store, handler);

        await service.SetEnabledAsync("tenant-a", "sample-module", true, "admin", TestContext.Current.CancellationToken);

        Assert.Equal(["tenant-a"], handler.EnabledCalls);
        Assert.Empty(handler.DisabledCalls);
        Assert.True((await store.GetAsync("tenant-a", "sample-module", TestContext.Current.CancellationToken)).IsEnabled);
    }

    [Fact]
    public async Task SetEnabledAsync_ReEnablingAlreadyEnabledModule_DoesNotInvokeHandlerAgain()
    {
        var store = new InMemoryModuleEnablementStore();
        var handler = new RecordingHandler("sample-module");
        var service = CreateService(store, handler);

        await service.SetEnabledAsync("tenant-a", "sample-module", true, "admin", TestContext.Current.CancellationToken);
        await service.SetEnabledAsync("tenant-a", "sample-module", true, "admin", TestContext.Current.CancellationToken);

        Assert.Single(handler.EnabledCalls);
    }

    [Fact]
    public async Task SetEnabledAsync_Disabling_InvokesOnDisabled()
    {
        var store = new InMemoryModuleEnablementStore();
        var handler = new RecordingHandler("sample-module");
        var service = CreateService(store, handler);

        await service.SetEnabledAsync("tenant-a", "sample-module", true, "admin", TestContext.Current.CancellationToken);
        await service.SetEnabledAsync("tenant-a", "sample-module", false, "admin", TestContext.Current.CancellationToken);

        Assert.Equal(["tenant-a"], handler.DisabledCalls);
    }

    [Fact]
    public async Task SetEnabledAsync_HandlerForDifferentModule_NeverInvoked()
    {
        var store = new InMemoryModuleEnablementStore();
        var handler = new RecordingHandler("other-module");
        var service = CreateService(store, handler);

        await service.SetEnabledAsync("tenant-a", "sample-module", true, "admin", TestContext.Current.CancellationToken);

        Assert.Empty(handler.EnabledCalls);
    }

    [Fact]
    public async Task SetEnabledAsync_ThrowingHandler_PropagatesButEnablementRecordAlreadyWritten()
    {
        var store = new InMemoryModuleEnablementStore();
        var service = CreateService(store, new ThrowingHandler("sample-module"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SetEnabledAsync("tenant-a", "sample-module", true, "admin", TestContext.Current.CancellationToken));

        Assert.True((await store.GetAsync("tenant-a", "sample-module", TestContext.Current.CancellationToken)).IsEnabled);
    }

    private sealed class ThrowingHandler(string moduleName) : IModuleActivationHandler
    {
        public string ModuleName { get; } = moduleName;

        public Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken)
            => throw new InvalidOperationException("seed failure");
    }

    [Fact]
    public async Task ReplayActivationAsync_InvokesHandlerUnconditionally()
    {
        var store = new InMemoryModuleEnablementStore();
        var handler = new RecordingHandler("sample-module");
        var service = CreateService(store, handler);

        await service.ReplayActivationAsync("tenant-a", "sample-module", TestContext.Current.CancellationToken);
        await service.ReplayActivationAsync("tenant-a", "sample-module", TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.EnabledCalls.Count);
    }
}
