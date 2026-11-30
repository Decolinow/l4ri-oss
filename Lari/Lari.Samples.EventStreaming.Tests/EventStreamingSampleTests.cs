using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.Samples.Common;
using Lari.Samples.EventStreaming;
using Lari.Samples.EventStreaming.Consumer;

namespace Lari.Samples.EventStreaming.Tests;

/// <summary>Runs the whole offline scenario once; the facts below assert different parts of it.</summary>
public sealed class OfflineRunFixture : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lari-samples-tests", Guid.NewGuid().ToString("N"));

    public string Output { get; private set; } = string.Empty;

    public int ExitCode { get; private set; } = -1;

    public ScenarioResult Result { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var writer = new StringWriter();
        // The offline mode ignores the broker variable: the lookup below would name one if it were read.
        var (exit, result) = await EventStreamingApp.RunWithResultAsync(
            [], writer, SampleMode.Offline,
            name => name == EventStreamingApp.KafkaBootstrapVariable ? "broker.invalid:9092" : null,
            _directory, TestContext.Current.CancellationToken);
        ExitCode = exit;
        Output = writer.ToString();
        Result = result!;
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }

        return ValueTask.CompletedTask;
    }
}

public sealed class EventStreamingSampleTests(OfflineRunFixture run) : IClassFixture<OfflineRunFixture>
{
    [Fact(Timeout = 120000)]
    public void The_offline_run_succeeds_and_prints_the_stable_lines()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Mode: offline", run.Output);
        Assert.Contains("route  kafka            7 event types; TenantId=tenant-a", run.Output);
        Assert.Contains("The replay equals the live tail: same ids, no duplicate, no gap, last sequence 26.", run.Output);
        Assert.Contains("The same decision sent a second time was refused by the hub.", run.Output);
        Assert.Contains("A user of another tenant is refused", run.Output);
        Assert.DoesNotContain("broker.invalid", run.Output);
    }

    [Fact(Timeout = 120000)]
    public void Sequences_of_the_run_are_strictly_increasing_and_the_run_has_the_rich_event_mix()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var sequences = run.Result.LiveEvents.Select(e => e.Sequence).ToList();
        Assert.Equal(sequences.Order().ToList(), sequences);
        Assert.Equal(sequences.Count, sequences.Distinct().Count());
        var types = run.Result.LiveEvents.Select(e => e.Type).ToHashSet();
        foreach (var expected in new[]
        {
            "OutputDeltaProduced", "ToolCallRequested", "ToolCallCompleted", "ApprovalRequested",
            "DelegationStarted", "DelegationCompleted", "UsageRecorded", "RunCompleted"
        })
        {
            Assert.Contains(expected, types);
        }
    }

    [Fact(Timeout = 120000)]
    public void A_late_consumer_replays_the_full_history_and_the_tail_from_a_saved_sequence_without_gaps()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var live = run.Result.LiveEvents;
        Assert.Equal(live.Select(e => e.EventId), run.Result.ReplayAll.Select(e => e.EventId));
        AssertContiguous(run.Result.ReplayAll);

        var tail = run.Result.ReplayTail;
        Assert.NotEmpty(tail);
        Assert.Equal(run.Result.Checkpoint + 1, tail[0].Sequence);
        Assert.Equal(live[^1].Sequence, tail[^1].Sequence);
        AssertContiguous(tail);
        Assert.Equal(live.Where(e => e.Sequence > run.Result.Checkpoint).Select(e => e.EventId), tail.Select(e => e.EventId));
    }

    [Fact(Timeout = 120000)]
    public void The_approval_round_trip_resumes_the_run_and_a_repeated_decision_is_refused()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var types = run.Result.LiveEvents.Select(e => e.Type).ToList();
        Assert.Equal(1, types.Count(t => t == nameof(AgentRunEventType.ApprovalRequested)));
        Assert.True(types.IndexOf(nameof(AgentRunEventType.ApprovalRequested)) < types.LastIndexOf(nameof(AgentRunEventType.RunCompleted)));
        Assert.Equal(nameof(AgentRunEventType.RunCompleted), types[^1]);
        Assert.Contains("is not awaiting a decision", run.Result.RepeatedDecisionRefusal);
        Assert.NotNull(run.Result.LiveEvents.Single(e => e.Type == nameof(AgentRunEventType.ApprovalRequested)).ToolCallId);
    }

    [Fact(Timeout = 120000)]
    public void Another_tenant_cannot_subscribe_to_the_run()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Contains("Run not found or access denied.", run.Result.ForeignTenantRefusal);
    }

    [Fact(Timeout = 120000)]
    public void The_tenant_filter_keeps_other_tenants_out_of_the_kafka_sink_but_not_out_of_the_console_sink()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var kafkaTenants = JsonlConsumer.Consume(run.Result.Records, Enum.GetNames<AgentRunEventType>())
            .SelectMany(r => r.Events).Select(e => e.TenantId).Distinct().ToList();
        Assert.Equal([StreamingNames.TenantA], kafkaTenants);
        Assert.Contains(run.Result.ConsoleEvents, e => e.TenantId == StreamingNames.TenantB);
        Assert.Contains(run.Result.ConsoleEvents, e => e.TenantId == StreamingNames.TenantA);
    }

    [Fact(Timeout = 120000)]
    public void IncludedEventTypes_limits_the_kafka_sink_to_the_listed_types()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var names = Enum.GetNames<AgentRunEventType>();
        var types = run.Result.Records
            .Select(record => { using var doc = JsonDocument.Parse(record.Value); return RunEventView.FromJson(doc.RootElement, names).Type; })
            .Distinct().ToList();
        Assert.NotEmpty(types);
        Assert.All(types, type => Assert.Contains(type, StreamingNames.KafkaEventTypes));
        Assert.DoesNotContain("ModelRequestStarted", types);
        Assert.Contains(run.Result.ConsoleEvents, e => e.Type == AgentRunEventType.ModelRequestStarted);
    }

    [Fact(Timeout = 120000)]
    public void Records_carry_the_event_id_and_schema_version_headers_and_the_topic_map_splits_tool_calls()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        foreach (var record in run.Result.Records)
        {
            using var doc = JsonDocument.Parse(record.Value);
            var view = RunEventView.FromJson(doc.RootElement, Enum.GetNames<AgentRunEventType>());
            Assert.Equal(view.EventId.ToString(), record.EventIdHeader);
            Assert.Equal("1", record.SchemaVersionHeader);
            Assert.Equal(view.Type == "ToolCallRequested" ? "lari-tool-calls" : "lari-events", record.Topic);
        }
    }

    [Fact(Timeout = 120000)]
    public void The_hub_and_the_kafka_value_describe_the_same_event_in_their_own_json_shapes()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        // The hub sends camel-case members and string enums; the Kafka value is the plain serialization with a numeric type.
        var names = Enum.GetNames<AgentRunEventType>();
        var hubById = run.Result.LiveEvents.ToDictionary(e => e.EventId);
        foreach (var record in run.Result.Records.Where(r => r.RunKey == run.Result.RunA.ToString()))
        {
            using var doc = JsonDocument.Parse(record.Value);
            Assert.Equal(JsonValueKind.Number, doc.RootElement.GetProperty("Type").ValueKind);
            var fromKafka = RunEventView.FromJson(doc.RootElement, names);
            var fromHub = hubById[fromKafka.EventId];
            Assert.Equal(fromHub.Type, fromKafka.Type);
            Assert.Equal(fromHub.Sequence, fromKafka.Sequence);
        }
    }

    [Fact(Timeout = 120000)]
    public void The_kafka_key_is_the_bare_run_id()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        // The streaming guide says the key is the run id: the guid text, not the text of the AgentRunId record.
        Assert.All(run.Result.Records, record => Assert.True(Guid.TryParse(record.Key, out _), record.Key));
        Assert.Contains(run.Result.Records, record => record.Key == run.Result.RunA.ToString());
    }

    [Fact(Timeout = 120000)]
    public void The_file_consumer_reorders_by_sequence_and_drops_the_duplicates()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var restored = run.Result.RunARecords!;
        var scrambled = run.Result.ScrambledRunA!;
        Assert.Equal(restored.Events.Select(e => e.Sequence).Order(), restored.Events.Select(e => e.Sequence));
        Assert.Equal(2, scrambled.DuplicatesDropped);
        Assert.Equal(restored.Events.Select(e => e.EventId), scrambled.Events.Select(e => e.EventId));
        Assert.NotEmpty(restored.Gaps);
        Assert.Contains("lari-tool-calls", restored.Topics);
    }

    [Fact(Timeout = 120000)]
    public void The_records_file_and_the_output_hold_no_secret_and_no_content_beyond_the_scripted_text()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        foreach (var text in new[] { run.Result.RecordsText, run.Output })
        {
            Assert.DoesNotContain("Sample-password", text);
            Assert.DoesNotContain("access_token", text);
            Assert.DoesNotContain("Bearer", text);
            Assert.DoesNotContain("eyJ", text);
        }
    }

    private static void AssertContiguous(IReadOnlyList<RunEventView> events)
    {
        for (var i = 1; i < events.Count; i++)
        {
            Assert.Equal(events[i - 1].Sequence + 1, events[i].Sequence);
        }
    }
}

public sealed class EventStreamingRealModeAndConsumerTests
{
    [Fact(Timeout = 120000)]
    public async Task Real_mode_is_refused_without_a_broker_address_and_starts_nothing()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writer = new StringWriter();
        var (exit, result) = await EventStreamingApp.RunWithResultAsync(
            [], writer, SampleMode.Parse("real", null), _ => null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Null(result);
        Assert.Contains("Real mode needs LARI_SAMPLE_KAFKA_BOOTSTRAP", writer.ToString());
        Assert.Contains("Nothing was started.", writer.ToString());
        Assert.DoesNotContain("Start the host", writer.ToString());
    }

    [Fact(Timeout = 120000)]
    public void Real_mode_with_a_broker_address_prints_the_data_notice_and_the_single_forwarder_rule()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writer = new StringWriter();
        var console = new SampleConsole([], writer);

        var ready = EventStreamingApp.TryPrepare(
            SampleMode.Parse("real", null), name => name == EventStreamingApp.KafkaBootstrapVariable ? "broker.invalid:9092" : null,
            console, out var bootstrap);

        Assert.True(ready);
        Assert.Equal("broker.invalid:9092", bootstrap);
        var text = writer.ToString();
        Assert.Contains("can contain user and tool content", text);
        Assert.Contains("Lari:Streaming:ObserverEnabled=false", text);
        Assert.Contains("exactly one instance", text);
    }

    [Fact(Timeout = 120000)]
    public void Offline_mode_ignores_the_broker_variable()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var console = new SampleConsole([], new StringWriter());
        var ready = EventStreamingApp.TryPrepare(SampleMode.Offline, _ => "broker.invalid:9092", console, out var bootstrap);

        Assert.True(ready);
        Assert.Null(bootstrap);
    }

    [Fact(Timeout = 120000)]
    public void The_consumer_deduplicates_a_record_written_twice_and_reorders_a_shuffled_run()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var run = Guid.NewGuid();
        KafkaShapedRecord Record(long sequence, string topic)
        {
            var id = new Guid((int)sequence, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]);
            var value = JsonSerializer.Serialize(new
            {
                Type = 8, Message = "m", EventId = id, RunId = new { Value = run }, TenantId = "t", Sequence = sequence
            });
            return new KafkaShapedRecord(topic, run.ToString(), id.ToString(), "1", value);
        }

        var shuffled = new[] { Record(3, "b"), Record(1, "a"), Record(2, "a"), Record(1, "a"), Record(5, "b") };

        var consumed = Assert.Single(JsonlConsumer.Consume(shuffled));

        Assert.Equal(run.ToString(), consumed.RunId);
        Assert.Equal([1L, 2L, 3L, 5L], consumed.Events.Select(e => e.Sequence));
        Assert.Equal(1, consumed.DuplicatesDropped);
        Assert.Equal([4L], consumed.Gaps);
        Assert.Equal(["a", "b"], consumed.Topics);
    }

    [Fact(Timeout = 120000)]
    public async Task The_stand_alone_consumer_requires_its_token_from_the_environment_and_never_from_arguments()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writer = new StringWriter();
        var exit = await ConsumerApp.RunAsync(
            ["hub", "--url", "http://127.0.0.1:1/hubs/lari/runs", "--run", Guid.NewGuid().ToString()], writer, _ => null,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Contains(ConsumerApp.TokenVariable, writer.ToString());
        Assert.Equal(2, await ConsumerApp.RunAsync(["nonsense"], new StringWriter(), _ => null, TestContext.Current.CancellationToken));
    }
}
