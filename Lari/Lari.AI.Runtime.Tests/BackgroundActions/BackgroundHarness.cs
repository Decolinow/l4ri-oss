using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Pipeline;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

/// <summary>A clock whose <see cref="GetUtcNow"/> the test sets; timers and delays still run in real time.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => System.CreateTimer(callback, state, dueTime, period);
}

internal sealed class FakeToolRegistry : IToolRegistry
{
    public Dictionary<string, ToolDescriptor> Tools { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tools a tenant cannot see (a disabled tool or module).</summary>
    public HashSet<(string Tenant, string Tool)> Hidden { get; } = [];

    public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>(Tools.Values.ToList());

    public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>(Tools.Values.Where(t => !Hidden.Contains((tenantId, t.Name))).ToList());

    public ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Tools.GetValueOrDefault(name));

    public ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Hidden.Contains((tenantId, name)) ? null : Tools.GetValueOrDefault(name));
}

internal sealed class ScriptedInvoker : IToolInvoker
{
    private readonly object _gate = new();

    public Dictionary<string, Func<ToolInvocationContext, CancellationToken, Task<ToolInvocationResult>>> Handlers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<ToolInvocationContext> Calls { get; } = [];

    public int CountFor(string tool)
    {
        lock (_gate)
        {
            return Calls.Count(c => c.ToolName == tool);
        }
    }

    public async ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Calls.Add(context);
        }

        if (Handlers.TryGetValue(context.ToolName, out var handler))
        {
            return await handler(context, cancellationToken).ConfigureAwait(false);
        }

        return new ToolInvocationResult(context.ToolUseId, "done") { ToolName = context.ToolName };
    }
}

internal sealed class FakeEncryption : ISecretEncryptionService
{
    public (string EncryptedValue, string Iv) Encrypt(string plainText)
        => (Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(new string(plainText.Reverse().ToArray()))), "iv-1");

    public string Decrypt(string encryptedValue, string iv)
        => new(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encryptedValue)).Reverse().ToArray());
}

/// <summary>
/// Everything a background action touches, wired with in-memory parts and fakes the test can steer: the tool registry, the tool
/// invoker, the user's permissions, the tenant status and the budget.
/// </summary>
internal sealed class BackgroundHarness
{
    public const string Tenant = "tenant-1";
    public const string User = "user-1";
    public static readonly DateTimeOffset Start = new(2026, 5, 1, 9, 0, 0, TimeSpan.Zero);

    public ManualClock Clock { get; } = new(Start);
    public InMemoryBackgroundActionStore Store { get; } = new();
    public InMemoryRunEventBus Bus { get; } = new();
    public InMemoryAgentRunEventStore EventStore { get; } = new();
    public InMemorySecurityAuditStore Audit { get; } = new();
    public FakeToolRegistry Registry { get; } = new();
    public ScriptedInvoker Invoker { get; } = new();
    public InMemoryAgentRegistry Agents { get; } = new();
    public InMemoryRunStore Runs { get; } = new();
    public FakeEncryption Encryption { get; } = new();
    public Mock<ITenantStore> Tenants { get; } = new();
    public Mock<IBudgetService> Budgets { get; } = new();
    public Mock<IUserAccessStore> Users { get; } = new();
    /// <summary>The effective access of the background action owner: <see cref="UserPermissions"/> unless <see cref="UserActive"/> is false (then none).</summary>
    public Mock<IEffectiveAccessResolver> Access { get; } = new();
    public List<string> UserPermissions { get; } = [LariPermissions.ToolsExecute];
    public bool UserActive { get; set; } = true;
    public TenantStatus TenantStatus { get; set; } = TenantStatus.Active;
    public bool BudgetExceeded { get; set; }
    public AgentDefinition Agent { get; }
    public BackgroundActionOptions Options { get; }
    public BackgroundActionNotifier Notifier { get; }
    public BackgroundActionService Service { get; }
    public DefaultToolCallPipeline Pipeline { get; }
    public BackgroundActionExecutor Executor { get; }

    public BackgroundHarness(Action<BackgroundActionOptions>? configure = null, bool encrypt = true)
    {
        Options = new BackgroundActionOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(20),
            LeaseDuration = TimeSpan.FromSeconds(30),
            ExecutionTimeout = TimeSpan.FromSeconds(10),
            RetryBackoff = TimeSpan.FromSeconds(10)
        };
        configure?.Invoke(Options);

        Agent = AgentDefinitions.CreateDefault("Mailer", "Sends mail", "System");
        Agents.Register(Agent);

        Tenants.Setup(t => t.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, CancellationToken>((id, _) => ValueTask.FromResult<Tenant?>(new Tenant(id, id, TenantStatus, false, Start, Start)));
        Budgets.Setup(b => b.GetStatusAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<string, string?, string?, CancellationToken>((_, _, _, _) => Task.FromResult(new BudgetStatus(
                new LariBudget(Guid.NewGuid(), Tenant, null, BudgetLimitType.Tokens, 10), BudgetExceeded ? 100 : 1, BudgetExceeded)));
        Users.Setup(u => u.GetByIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>((tenant, user, _) => ValueTask.FromResult<UserAccessAccount?>(new UserAccessAccount(
                new UserAccessProfile(user, tenant, "u@example.com", "U", [], UserPermissions.ToArray(), UserActive, Start, Start), "h", "s", 1)));

        Access.Setup(a => a.ResolveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>((tenant, user, _) => ValueTask.FromResult<EffectiveAccess?>(UserActive
                ? new EffectiveAccess(user, tenant, "u@example.com", "U", "u", [], [], [], UserPermissions.ToArray())
                : null));

        Notifier = new BackgroundActionNotifier(Bus, EventStore, Audit, Clock);
        Service = new BackgroundActionService(Store, Notifier, Options, encrypt ? Encryption : null, Clock);
        Pipeline = new DefaultToolCallPipeline(
            Invoker,
            Registry,
            new DefaultAuthorizationService(Access.Object),
            new InMemoryRunStepIdempotencyStore(),
            new DefaultToolOutputMaterializer(),
            RuntimeLimits.Default,
            Clock);
        Executor = NewExecutor();
    }

    public BackgroundActionExecutor NewExecutor(IBackgroundActionStore? store = null)
        => new(
            store ?? Store,
            Notifier,
            Options,
            Pipeline,
            Registry,
            Agents,
            new DefaultAgentAccessPolicy(),
            Tenants.Object,
            Budgets.Object,
            Encryption,
            Clock);

    /// <summary>Registers a tool the model can call.</summary>
    public ToolDescriptor AddTool(
        string name,
        ToolRisk risk = ToolRisk.Write,
        bool requiresApproval = true,
        ToolExecutionMode mode = ToolExecutionMode.Background,
        bool idempotent = false,
        TimeSpan? timeout = null,
        IReadOnlyList<string>? permissions = null)
    {
        var descriptor = new ToolDescriptor(name, "A tool.", [new ToolParameterDescriptor("to", null, "String", false)])
        {
            Risk = risk,
            RequiresApproval = requiresApproval,
            ExecutionMode = mode,
            IsIdempotent = idempotent,
            Timeout = timeout,
            RequiredPermissions = permissions ?? []
        };
        Registry.Tools[name] = descriptor;
        return descriptor;
    }

    public Task<(BackgroundAction Action, bool Created)> RequestAsync(
        string tool = "send_email",
        string arguments = """{"to":"a@b.c"}""",
        string? user = null,
        string? tenant = null,
        Guid? agentId = null,
        Guid? runId = null,
        string? toolCallId = null,
        string? sessionId = "session-1")
        => Service.RequestAsync(
            new BackgroundActionRequest(
                tenant ?? Tenant,
                user ?? User,
                agentId ?? Agent.Id.Value,
                Agent.Name,
                runId ?? Guid.NewGuid(),
                null,
                sessionId,
                toolCallId ?? "call-" + Guid.NewGuid().ToString("N"),
                tool,
                arguments,
                Registry.Tools[tool],
                Registry.Tools[tool].Annotation));

    public async Task<BackgroundAction> RequestApprovedAsync(string tool = "send_email", string arguments = """{"to":"a@b.c"}""")
    {
        var (action, _) = await RequestAsync(tool, arguments);
        if (action.Status == BackgroundActionStatus.PendingApproval)
        {
            var decision = await Service.ApproveAsync(Tenant, action.Id, "approver-1");
            Assert.True(decision.IsOk);
            return decision.Action!;
        }

        return action;
    }

    public async Task<BackgroundAction> ReloadAsync(BackgroundAction action)
        => (await Store.GetAsync(action.TenantId, action.Id))!;

    public async Task<IReadOnlyList<AgentRunEvent>> EventsOfAsync(Guid runId)
        => (await EventStore.GetByRunAsync(new AgentRunId(runId))).ToList();
}
