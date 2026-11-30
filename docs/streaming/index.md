← [Documentation home](../README.md)

# Event streaming

`Lari.AI.Data.Streaming` routes Core `AgentRunEvent` records from the runtime event bus to registered sinks. `Lari.AI.Data.Streaming.Kafka` supplies one generic Kafka sink. These packages provide transport plumbing; consuming applications own business event schemas and workflows.

## Quick start

```csharp
// Durable run history only (no broker needed):
builder.Services.AddLariPersistentRunEventHistoryStreaming();

// Forward every run event to Kafka. The call registers the hosted service that starts the observer,
// so it also works on its own (the host must register IRunEventBus):
builder.Services.AddLariKafkaEventSink(kafka =>
{
    kafka.BootstrapServers = builder.Configuration["Kafka:BootstrapServers"]!;
    kafka.DefaultTopic = "lari-events";
    kafka.TopicMap["ToolCallRequested"] = "lari-tool-calls";   // event type -> topic
});
```

A runnable offline example of the routes, sinks, run hub and consumers is described in [Run event streaming and consumption](../examples/event-streaming.md).

With several replicas on a shared event bus, run the observer on one instance only (see [Event delivery and multi-instance behavior](#event-delivery-and-multi-instance-behavior)): set `Lari:Streaming:ObserverEnabled` to `false` on every other instance.

`AddLariKafkaEventSink` registers the sink, its default catch-all route, the `kafka` module descriptor and, through `AddLariEventStreamingObserverHost()`, the hosted service that starts and stops `LariEventStreamingObserver` with the application host, so a Kafka-only host needs no manual start. The host must still register an `IRunEventBus` (the observer resolves it when the host starts, so a missing bus fails at host start) and enable an event-bus module for the `kafka` module to be usable. `AddLariPersistentRunEventHistoryStreaming()` registers the same hosted service; calling both, in either order, yields one hosted service and one observer, and a host that already starts the observer itself only triggers a second `Start()`, which is a no-op.

## Packages

- `Lari.AI.Data.Streaming`: sink/router contracts, routing options, observer and durable history bridge.
- `Lari.AI.Data.Streaming.Kafka`: Kafka producer implementation and configuration binding.

## Configuration reference

`KafkaStreamingOptions` is configured in code through the `AddLariKafkaEventSink` callback (bind it from your own configuration section as shown above); nothing reads `Modules:kafka:*` into it. The module descriptor `kafka` (category Streaming) lists `BootstrapServers` and `DefaultTopic` in module administration for enablement only; editing them there does not change the producer. The `kafka` module requires an enabled event-bus module (for example `in-memory-eventbus` or `redis-eventbus`); enabling it without one is refused.

| Option | Default | Meaning |
| --- | --- | --- |
| `BootstrapServers` | `localhost:9092` | Broker addresses, comma separated `host:port`. |
| `DefaultTopic` | `lari-events` | Topic for event types without a mapping. |
| `TopicMap` | empty | Event type name to topic. |
| `SecurityProtocol`, `SaslMechanism` | null (Confluent client default) | Confluent.Kafka enum values, for example `SaslSsl` and `Plain` or `ScramSha512`. |
| `SaslUsername`, `SaslPassword` | null | Broker credentials; the password is a secret, see the security note below. |

The producer is created with `EnableIdempotence = true` and `Acks = All` (not configurable through `KafkaStreamingOptions`). This needs broker version 0.11 or newer and, on a secured cluster, an ACL that allows `IdempotentWrite` for the producer principal.

### Supplying your own producer

A host or a test can run the real `KafkaEventSink` against a producer it provides, for example a fake `IProducer<string, string>`, so no broker is needed. The seam is a public constructor and a DI overload; the Confluent `IProducer<string, string>` type is exposed on purpose, because a fake is the intended use and a second abstraction would only wrap it.

```csharp
// DI: the factory runs once, when the sink is first resolved.
services.AddLariKafkaEventSink(
    sp => sp.GetRequiredService<IProducer<string, string>>(),
    kafka => kafka.DefaultTopic = "lari-events");

// Direct use (tests):
var sink = new KafkaEventSink(new KafkaStreamingOptions(), fakeProducer);
```

- With an injected producer the broker and security options (`BootstrapServers`, `SecurityProtocol`, SASL) are not used; topic routing (`DefaultTopic`, `TopicMap`), the record key, value and headers are identical to the default path.
- Ownership is explicit. By default the sink never flushes or disposes an injected producer; its owner does. Pass `ownsProducer: true` (constructor or DI overload) to hand the lifetime to the sink, which then flushes for up to 10 seconds and disposes it when the sink is disposed. A producer the sink builds itself is always owned.
- A failed produce call surfaces from `WriteAsync` as the producer's exception.
- Without an injected producer the sink builds the producer from the options as described above.

`StreamingOptions.ObserverEnabled` (default `true`) decides whether an instance reads the event bus and routes events at all. When it is `false`, the hosted service logs once at Information that the observer is disabled and does not start the observer, so that instance routes no event to any sink. The reference API binds it from the configuration key `Lari:Streaming:ObserverEnabled` (environment variable `Lari__Streaming__ObserverEnabled`); a host that composes its own registration sets it with `services.Configure<StreamingOptions>(...)`. Because the durable run-history sink is also driven by the observer, a replica with the observer disabled writes no run history through it either; with a shared bus and a shared store the forwarder instance writes it for all.

`StreamingOptions.Routes` selects what each sink receives: a route has a `SinkName`, optional `IncludedEventTypes` (empty means all) and `MetadataFilters`. A route matches an event when the event type passes `IncludedEventTypes` and every `MetadataFilters` entry matches (logical AND). A filter key names an `AgentRunEvent` property and is case-insensitive; the supported keys are `TenantId`, `AgentName`, `SessionId`, `RunId`, `RootRunId`, `ParentRunId` and `SourceRunId`. A value is compared ordinal and case-sensitive to the property text (run ids by their GUID text, for example `0198...`), and a comma-separated value (`"a,b"`) matches any of its entries (OR within one key; entries are trimmed). An event whose property is null or empty never matches a filter on it. Use a tenant filter to give a sink a single tenant's events:

```csharp
builder.Services.Configure<StreamingOptions>(options => options.Routes.Add(new SinkRouteOptions
{
    SinkName = "kafka",
    MetadataFilters = { ["TenantId"] = "tenant-a", ["AgentName"] = "support,billing" }
}));
```

The options are validated when the host starts: an unsupported key, an empty value or list entry, or two keys that differ only in case fail startup with a message that names the route and the key (never the value). The router compiles the filters once per route, not per event, and a route with an unsupported key (validation bypassed) delivers nothing. `Data` payload content and wildcard values are not matched. A host that configures an unknown filter key fails to start.

The Kafka sink supports `BootstrapServers`, an optional default topic and per-event topic mapping. Set `SecurityProtocol`, `SaslMechanism`, `SaslUsername` and `SaslPassword` through secret-backed configuration when the broker requires SASL. The password must never be logged or committed to configuration files.

For the standard durable run-history path, ensure the host registers `IRunEventBus` and `IAgentRunEventStore`, then call `AddLariPersistentRunEventHistoryStreaming()`. The community package adds `PersistentAgentRunEventSink`, the catch-all `durable-history` route and a hosted service that starts and stops the observer with the application host. The in-memory and Redis run-event buses treat `AgentRunId.Empty` as their all-runs feed; another bus used with this helper must provide the same behavior.

`AddLariEventStreaming()` remains the lower-level option for hosts that provide their own sinks, routes or lifecycle; `AddLariEventStreamingObserverHost()` adds only the observer's hosted service on top of it. `AddLariKafkaEventSink()` registers the Kafka sink and its default catch-all run-event route; a host can provide a filtered route with the sink name `kafka`. Kafka stays optional because the host decides whether to call the extension and supplies broker configuration. The community package does not start a Kafka broker or define product-specific topics.

## Security notes

Events can contain user and tool content. Treat the topic as sensitive data: use TLS and SASL, restrict topic ACLs, and keep the SASL password in a secret store. The sink never logs the password.

## Event delivery and multi-instance behavior

The observer subscribes to the event bus's all-runs feed. The in-memory bus can replay its retained events and keeps completed runs for 10 minutes. The Redis bus keeps a live-tail stream per run (approximately trimmed at `Lari:Redis:EventBus:RunStreamMaxLength`, 2,000 events by default, and expiring after the run ends) and a partitioned all-runs feed (see [the bus](../persistence/index.md#the-redis-event-bus-bounds-notification-and-the-feed)). These are bounded reconnect/replay tails, not complete event history; use `IAgentRunEventStore` for history. The reference host selects the bus with `Lari:Runs:EventBus` ([Several replicas](../persistence/index.md#several-replicas)).

One observer awaits routing of each event before reading the next; for a given event, the router starts matching sink writes concurrently and waits for them. A failed sink delivery is logged and is not retried, while later events continue. Kafka messages use the run ID as their key and the serialized `AgentRunEvent` (which includes the event ID) as the JSON value; the sink awaits the broker acknowledgement of each produce call, and on host shutdown it flushes the producer for up to 10 seconds. A `TopicMap` may route event types from one run to different topics, so the framework does not provide a total order across topics.

With a shared Redis event bus, every observer independently reads the all-runs broadcast feed. Starting the Kafka observer on every application replica therefore produces each event once per replica. The supported multi-instance topology is a designated forwarder: run the observer on exactly one replica or one dedicated deployment (for example a second Helm release with `replicaCount: 1` and `Lari__Streaming__ObserverEnabled=true`) and set `Lari:Streaming:ObserverEnabled=false` on every other release. Without the Redis feed the framework has no leader election or consumer-group event bus; if the forwarder is down, no events are forwarded until it returns (the bus retains only a bounded tail, see above). The Redis bus has a partitioned feed (`IRunEventFeed`) that changes this: the feed is split into `Lari:Redis:EventBus:FeedPartitions` streams by a hash of the run id, each read through a consumer group by one lease holder at a time, so with the Redis bus every event is routed once across the replicas and the events of a run stay in order; the designated forwarder is then optional. See [the Redis event bus](../persistence/index.md#the-redis-event-bus-bounds-notification-and-the-feed). The reference host does not use the Redis bus yet.

Kafka messages carry two record headers in addition to the key and value: `lari-event-id` (the `AgentRunEvent.EventId` GUID text) and `lari-schema-version` (`AgentRunEvent.SchemaVersion`). The message key is the bare run ID (the GUID text, such as `01a20cac-f02c-7a6e-b000-8dba16e94d1c`). The idempotent producer (`acks=all`) removes duplicates caused by producer retries inside one forwarder session, but not duplicates after a forwarder restart or a failover to another instance, so consumers should deduplicate by `lari-event-id`.

Ordering contract: events of one run keep their order within one topic, because the key is the run ID (one partition) and the observer awaits routing of each event before the next. No order is promised across topics or across runs, and a `TopicMap` that splits one run across topics therefore breaks per-run ordering across those topics. Consumers that need a total order for a run reorder by `AgentRunEvent.Sequence`.

## Limitations

Delivery is best-effort by design: an observer failure is logged and skipped, later events continue, and there is no retry or outbox. A host that needs a durable record uses the persistent run-event history.

There is no end-to-end exactly-once delivery: the producer is idempotent per session and consumers deduplicate by `lari-event-id`. The package does not elect a leader; the single forwarder is chosen by configuration.

The package ships one sink (Kafka); other transports implement `ILariEventSink`. Kafka delivery depends on producer and broker configuration; the sink does not implement consumer offsets, replay or a schema registry. The event bus may replay only its retained tail as described above. The package does not create topics.

## Tests

`Lari.AI.Data.Streaming.Tests` verifies generic routing, event-type filtering, `MetadataFilters` matching (AND, OR lists, case rules, null properties) and the options validator. `Lari.AI.Data.Streaming.Tests` also covers `ObserverEnabled` on the hosted service, including two replicas sharing one bus. `Lari.AI.Data.Streaming.Kafka.Tests` verifies security option mapping, configuration binding, the idempotent producer settings, the record headers, topic mapping, failure propagation, the injected-producer disposal rule and the producer-factory registration (with a fake producer) without contacting a broker. `Lari.AI.Integration.Tests` also contains `KafkaEventStreamingIntegrationTests`, which creates topics and verifies default/mapped topic delivery, the `lari-event-id` and `lari-schema-version` headers, durable-history writes and hosted shutdown against an external broker or disposable Testcontainers Kafka. It is controlled by `LARI_TEST_KAFKA_MODE` and `LARI_TEST_KAFKA_BOOTSTRAP_SERVERS` (see that project's README); the integration test needs Docker or an external broker and is skipped otherwise, and no production broker, TLS or SASL setup is covered by any test.
