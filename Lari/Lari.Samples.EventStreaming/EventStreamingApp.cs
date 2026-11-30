using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.Samples.Common;
using Lari.Samples.EventStreaming.Consumer;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.EventStreaming;

/// <summary>What one run of the scenario produced, for the smoke test and for anyone embedding the sample.</summary>
/// <param name="RunA">The tenant A run (tool call, delegation, approval).</param>
/// <param name="RunB">The tenant B run.</param>
/// <param name="LiveEvents">What the live consumer received for run A.</param>
/// <param name="ReplayAll">What a late consumer received replaying run A from the start.</param>
/// <param name="ReplayTail">What a late consumer received replaying run A after <paramref name="Checkpoint"/>.</param>
/// <param name="Checkpoint">The saved sequence used for the tail replay (the approval request).</param>
/// <param name="ConsoleEvents">Every event the custom <c>console</c> sink received.</param>
/// <param name="Records">The records the Kafka sink wrote through the fake producer (empty in real mode).</param>
/// <param name="RecordsText">The raw text of the records file (empty in real mode).</param>
/// <param name="RunARecords">The file consumer's reconstruction of run A.</param>
/// <param name="ScrambledRunA">The same reconstruction from a reversed copy with two records written twice.</param>
/// <param name="ForeignTenantRefusal">The hub's error when a user of another tenant subscribed to run A.</param>
/// <param name="RepeatedDecisionRefusal">The hub's error when the same approval was sent again, or null if it was accepted.</param>
public sealed record ScenarioResult(
    Guid RunA,
    Guid RunB,
    IReadOnlyList<RunEventView> LiveEvents,
    IReadOnlyList<RunEventView> ReplayAll,
    IReadOnlyList<RunEventView> ReplayTail,
    long Checkpoint,
    IReadOnlyList<AgentRunEvent> ConsoleEvents,
    IReadOnlyList<KafkaShapedRecord> Records,
    string RecordsText,
    ConsumedRun? RunARecords,
    ConsumedRun? ScrambledRunA,
    string? ForeignTenantRefusal,
    string? RepeatedDecisionRefusal);

/// <summary>The scenario of the event streaming sample, separated from <c>Main</c> so a test can run it.</summary>
public static class EventStreamingApp
{
    /// <summary>The variable that holds the broker address in real mode. It has no default.</summary>
    public const string KafkaBootstrapVariable = "LARI_SAMPLE_KAFKA_BOOTSTRAP";

    // A synthetic value for the in-memory administrator of this process; nothing is persisted.
    private const string SamplePassword = "Sample-password-42!";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Decides whether the real mode may start. Offline returns <c>true</c> with no broker (a broker variable is ignored).
    /// Real mode needs <see cref="KafkaBootstrapVariable"/>: without it nothing starts and the method returns <c>false</c>;
    /// with it, the data-handling notice and the single-forwarder rule are printed.
    /// </summary>
    public static bool TryPrepare(SampleMode mode, Func<string, string?> readVariable, SampleConsole console, out string? bootstrap)
    {
        bootstrap = null;
        if (!mode.IsReal)
        {
            return true;
        }

        bootstrap = readVariable(KafkaBootstrapVariable);
        if (string.IsNullOrWhiteSpace(bootstrap))
        {
            bootstrap = null;
            console.Line($"Real mode needs {KafkaBootstrapVariable} (a broker address; there is no default).");
            console.Line("Nothing was started.");
            return false;
        }

        console.Line("Real mode: run events, which can contain user and tool content, are sent to the broker you named.");
        console.Line("Observer rule: run the streaming observer on exactly one instance (Lari:Streaming:ObserverEnabled=false on the others);");
        console.Line("with a shared event bus every enabled instance would forward each event once more.");
        return true;
    }

    /// <summary>Runs the scenario and prints it. Returns 0 on success, 2 when real mode was refused.</summary>
    /// <param name="args">Command-line arguments (<c>--json</c> prints one JSON object).</param>
    /// <param name="output">Where text goes.</param>
    /// <param name="mode">The run mode. Tests pass it explicitly.</param>
    /// <param name="readVariable">Environment lookup; tests substitute it.</param>
    /// <param name="workDirectory">Where the records file is written; a new temp folder when null.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        SampleMode mode,
        Func<string, string?> readVariable,
        string? workDirectory = null,
        CancellationToken cancellationToken = default)
        => (await RunWithResultAsync(args, output, mode, readVariable, workDirectory, cancellationToken)).ExitCode;

    /// <summary>Same as <see cref="RunAsync"/> and also returns what the run produced (null when real mode was refused).</summary>
    public static async Task<(int ExitCode, ScenarioResult? Result)> RunWithResultAsync(
        string[] args,
        TextWriter output,
        SampleMode mode,
        Func<string, string?> readVariable,
        string? workDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var console = new SampleConsole(args, output);
        console.Banner("Run event streaming and consumption", mode);
        if (!TryPrepare(mode, readVariable, console, out var bootstrap))
        {
            return (2, null);
        }

        workDirectory ??= Path.Combine(Path.GetTempPath(), "lari-samples", "event-streaming", Guid.NewGuid().ToString("N"));
        var recordsPath = Path.Combine(workDirectory, "kafka-records.jsonl");
        await using var host = await StreamingHost.StartAsync(
            new StreamingHostOptions { RecordsPath = recordsPath, KafkaBootstrap = bootstrap }, cancellationToken);

        console.Step("Start the host and show the routes");
        console.Line("Host: loopback only, run hub at /hubs/lari/runs");
        foreach (var route in host.DescribeRoutes())
        {
            console.Line("route  " + route);
        }

        console.Step("Sign in one synthetic administrator to two tenants (tokens are never printed)");
        using var http = new HttpClient { BaseAddress = host.BaseAddress };
        var tokenA = await SignInAsync(http, StreamingNames.TenantA, "alice", cancellationToken);
        await CreateSecondTenantAsync(http, tokenA, cancellationToken);
        var tokenB = await LoginAsync(http, StreamingNames.TenantB, "alice", cancellationToken);
        console.Line($"alice has a session in {StreamingNames.TenantA} and another in {StreamingNames.TenantB}");

        var eventStore = host.App.Services.GetRequiredService<IAgentRunEventStore>();

        console.Step("Run 1 (tenant-a): live consumer, tool call, delegation, approval");
        var runA = await StartRunAsync(http, tokenA, "ops-agent", "Please refund order ORD-1001.", cancellationToken);
        var live = new List<RunEventView>();
        var approval = new TaskCompletionSource<RunEventView>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? toolCallId;
        await using var liveClient = await HubClient.ConnectAsync(host.HubAddress, tokenA, evt =>
        {
            lock (live)
            {
                live.Add(evt);
            }

            if (evt.Type == nameof(AgentRunEventType.ApprovalRequested))
            {
                approval.TrySetResult(evt);
            }
        }, cancellationToken: cancellationToken);
        var subscription = liveClient.InvokeAsync("SubscribeRun", [runA, null], cancellationToken);
        var approvalEvent = await approval.Task.WaitAsync(Patience, cancellationToken);
        toolCallId = approvalEvent.ToolCallId;
        console.Line($"Approval requested for a Destructive tool; the consumer has seen {Snapshot(live).Count} events and the run is paused.");

        // SignalR runs one hub call per connection at a time, and SubscribeRun does not return until the run ends, so the
        // decision goes over a second connection.
        await using (var commands = await HubClient.ConnectAsync(host.HubAddress, tokenA, cancellationToken: cancellationToken))
        {
            await commands.InvokeAsync("ApproveTool", [runA.ToString(), toolCallId], cancellationToken);
        }

        await subscription.WaitAsync(Patience, cancellationToken);
        var liveEvents = Snapshot(live);
        console.Line("Approved over a second connection; the run resumed and the live tail ended at the terminal event.");
        console.Line($"live events ({liveEvents.Count}):");
        foreach (var evt in liveEvents)
        {
            console.Line($"  {evt.Sequence,3}  {evt.Type}");
        }

        string? repeated = null;
        await using (var again = await HubClient.ConnectAsync(host.HubAddress, tokenA, cancellationToken: cancellationToken))
        {
            try
            {
                await again.InvokeAsync("ApproveTool", [runA.ToString(), toolCallId], cancellationToken);
            }
            catch (HubInvocationException exception)
            {
                repeated = exception.Message;
            }
        }

        console.Line(repeated is null
            ? "The same decision sent a second time was accepted."
            : "The same decision sent a second time was refused by the hub.");

        console.Step("Run 2 (tenant-b): a second tenant, for the filter");
        var runB = await StartRunAsync(http, tokenB, "status-agent", "Status please.", cancellationToken);
        await WaitUntilAsync(async () => (await eventStore.GetByRunAsync(new AgentRunId(runB), cancellationToken: cancellationToken))
            .Any(e => e.Type == AgentRunEventType.RunCompleted), cancellationToken);
        console.Line("Run 2 completed.");

        console.Step("Replay after the run (from the durable history)");
        var replayAll = await ReplayAsync(host, tokenA, runA, null, cancellationToken);
        var checkpoint = approvalEvent.Sequence;
        var replayTail = await ReplayAsync(host, tokenA, runA, checkpoint, cancellationToken);
        console.Line($"From the start: {replayAll.Count} events, sequences {Describe(replayAll)}.");
        console.Line($"After sequence {checkpoint}: {replayTail.Count} events, sequences {Describe(replayTail)}.");
        console.Line(replayAll.Select(e => e.EventId).SequenceEqual(liveEvents.Select(e => e.EventId))
            ? $"The replay equals the live tail: same ids, no duplicate, no gap, last sequence {liveEvents[^1].Sequence}."
            : "The replay differs from the live tail.");

        string? foreign = null;
        try
        {
            await ReplayAsync(host, tokenB, runA, null, cancellationToken);
        }
        catch (HubInvocationException exception)
        {
            foreign = exception.Message;
        }

        console.Line(foreign is null
            ? "A user of another tenant could read the run."
            : "A user of another tenant is refused: the hub says the run is not found or access is denied.");

        console.Step("Route decisions");
        await WaitUntilAsync(() => Task.FromResult(
            host.Console.Events.Count(e => e.Type == AgentRunEventType.RunCompleted) >= 3
            && (host.Producer is null || KafkaHasTerminal(host.Producer, runA))), cancellationToken);
        var consoleEvents = host.Console.Events;
        console.Line($"console sink : {consoleEvents.Count(e => e.TenantId == StreamingNames.TenantA)} events of {StreamingNames.TenantA}, {consoleEvents.Count(e => e.TenantId == StreamingNames.TenantB)} events of {StreamingNames.TenantB} (catch-all)");

        IReadOnlyList<KafkaShapedRecord> records = [];
        var recordsText = string.Empty;
        ConsumedRun? runARecords = null;
        ConsumedRun? scrambledRunA = null;
        if (host.Producer is not null)
        {
            records = JsonlConsumer.ReadRecords(recordsPath);
            recordsText = await File.ReadAllTextAsync(recordsPath, cancellationToken);
            var typeNames = Enum.GetNames<AgentRunEventType>();
            var consumed = JsonlConsumer.Consume(records, typeNames);
            var tenants = consumed.SelectMany(r => r.Events).Select(e => e.TenantId).Distinct().Order(StringComparer.Ordinal).ToList();
            console.Line($"kafka sink   : {records.Count} records, tenants in the file: {string.Join(", ", tenants)}; only listed event types, only {StreamingNames.TenantA}");
            console.Line("record headers: lari-event-id and lari-schema-version on every record");

            console.Step("Consume the Kafka-shaped file: de-duplicate and reorder");
            runARecords = consumed.Single(r => r.RunId == runA.ToString());
            console.Line($"run 1 in the file: {runARecords.Events.Count} events on topics {string.Join(", ", runARecords.Topics)}");
            foreach (var evt in runARecords.Events)
            {
                console.Line($"  {evt.Sequence,3}  {evt.Type}");
            }

            console.Line($"Sequences the route did not forward (filtered by design): {runARecords.Gaps.Count}");
            var scrambled = records.Concat(records.Take(2)).Reverse().ToList();
            scrambledRunA = JsonlConsumer.Consume(scrambled, typeNames).Single(r => r.RunId == runA.ToString());
            var restored = scrambledRunA.Events.Select(e => e.EventId).SequenceEqual(runARecords.Events.Select(e => e.EventId));
            console.Line($"A scrambled copy (reversed, two records written twice): {scrambledRunA.DuplicatesDropped} duplicates dropped, order {(restored ? "restored by Sequence" : "NOT restored")}.");
            console.Result("kafkaRecords", records.Count);
        }
        else
        {
            console.Line("kafka sink   : real broker; records are not read back by this sample.");
        }

        console.Result("run1Sequences", liveEvents.Select(e => e.Sequence).ToArray());
        console.Result("replayAll", replayAll.Select(e => e.Sequence).ToArray());
        console.Result("replayTail", replayTail.Select(e => e.Sequence).ToArray());
        console.WriteResults();

        return (0, new ScenarioResult(
            runA, runB, liveEvents, replayAll, replayTail, checkpoint, consoleEvents, records, recordsText,
            runARecords, scrambledRunA, foreign, repeated));
    }

    private static bool KafkaHasTerminal(FileKafkaProducer producer, Guid runId)
        => producer.Records.Any(r => r.Key.Contains(runId.ToString(), StringComparison.OrdinalIgnoreCase) && IsRunCompleted(r.Value));

    private static bool IsRunCompleted(string value)
    {
        using var document = JsonDocument.Parse(value);
        var type = RunEventView.FromJson(document.RootElement, Enum.GetNames<AgentRunEventType>()).Type;
        return type == nameof(AgentRunEventType.RunCompleted);
    }

    private static string Describe(IReadOnlyList<RunEventView> events)
        => events.Count == 0 ? "none" : $"{events[0].Sequence}..{events[^1].Sequence}";

    private static List<RunEventView> Snapshot(List<RunEventView> list)
    {
        lock (list)
        {
            return [.. list];
        }
    }

    private static async Task<IReadOnlyList<RunEventView>> ReplayAsync(
        StreamingHost host, string token, Guid runId, long? after, CancellationToken cancellationToken)
    {
        var events = new List<RunEventView>();
        await using var client = await HubClient.ConnectAsync(host.HubAddress, token, evt =>
        {
            lock (events)
            {
                events.Add(evt);
            }
        }, cancellationToken: cancellationToken);
        await client.InvokeAsync("SubscribeRun", [runId, after], cancellationToken).WaitAsync(Patience, cancellationToken);
        return Snapshot(events);
    }

    private static async Task<string> SignInAsync(HttpClient http, string tenant, string user, CancellationToken cancellationToken)
    {
        var bootstrap = await http.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            tenantId = tenant,
            userName = user,
            email = $"{user}@example.test",
            displayName = user,
            password = SamplePassword
        }, cancellationToken);
        bootstrap.EnsureSuccessStatusCode();
        return await LoginAsync(http, tenant, user, cancellationToken);
    }

    private static async Task<string> LoginAsync(HttpClient http, string tenant, string user, CancellationToken cancellationToken)
    {
        var login = await http.PostAsJsonAsync(
            "/api/auth/login", new { tenantId = tenant, identifier = user, password = SamplePassword }, cancellationToken);
        login.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await login.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.GetProperty("accessToken").GetString()!;
    }

    // Only the first tenant can be bootstrapped; the administrator creates the second one and turns multi-tenant mode on,
    // as the reference host's tests do.
    private static async Task CreateSecondTenantAsync(HttpClient http, string adminToken, CancellationToken cancellationToken)
    {
        foreach (var (method, path, body) in new (HttpMethod, string, object)[]
        {
            (HttpMethod.Post, "/api/admin/tenants", new { tenantId = StreamingNames.TenantB, displayName = "Tenant B" }),
            (HttpMethod.Put, "/api/admin/tenants/mode", new { tenantMode = "MultiTenant" })
        })
        {
            using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
        }
    }

    private static async Task<Guid> StartRunAsync(
        HttpClient http, string token, string agentName, string input, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/lari/runs")
        {
            Content = JsonContent.Create(new { agentName, input })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.GetProperty("runId").GetGuid();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Patience);
        while (!await condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
