← [Observability](index.md) · [Documentation home](../README.md)

# Log sink load and back-pressure tests

The Loki and OTLP log sinks promise that a slow, stalled or failing backend never
delays or throws into the caller, that memory stays bounded, and that every event
is either delivered or counted as dropped. Two kinds of test back that up.

## Default suite (always on)

| Test | What it proves |
| --- | --- |
| `StalledBackendTests` (Loki sink tests) | 1,000 events against a Loki that never answers: emitting does not wait, the queue never exceeds its cap, at most one push is attempted, and after shutdown `sent + dropped` equals the 1,000 produced (`queue_full` plus `shutdown` drops). Deterministic: a manual clock, no network. |
| `QueueBoundTests` (Loki sink tests) | Eight concurrent producers against a stalled backend never see the queue depth above its cap. Regression for a transient overshoot of the counter and the `queue_depth` gauge. |
| `OtlpOverflowTests.StalledCollector_ThousandEvents_...` (OTLP sink tests) | 1,000 events against a collector that never answers: no blocking, and a released collector receives at most the queue limit plus one batch. |

## Load harness (opt in)

The harness drives a real `LokiSink` (real clock, batching and retry) through a
fake `HttpMessageHandler` at 5,000 events per second, with the event objects
built beforehand so only the sink is measured.

| Scenario | Fake Loki |
| --- | --- |
| stalled | never answers until the request is cancelled |
| slow | 204 after 400 ms (slower than the producer, so the queue fills) |
| failing | 500, transport error, 400 and 503 in turn |

Acceptance, checked per scenario:

- caller p99 latency of `Emit` is under 1 ms;
- the queue depth and bytes never exceed `Queue:MaxEvents` and `Queue:MaxBytes`;
- memory retained after a full collection is below the queue byte cap plus a
  fixed 32 MiB margin;
- `sent + dropped` equals the number of events produced (read from the
  `lari.logs.loki.sent` and `lari.logs.loki.dropped` counters after shutdown).

The OTLP case (`OtlpOverflowTests`, load variant) holds the collector and checks
the same p99 and memory limits plus the bound on what a released collector
receives. The OTLP exporter has no drop counter, so drop accounting is checked by
what it finally exports (queue limit plus one batch), not by a metric.

Run it:

~~~bash
LARI_OBS_LOAD=1 dotnet run --no-build --project Lari/Lari.AI.Observability.Logging.Sinks.Loki.Tests -- --filter-trait "Category=Load"
LARI_OBS_LOAD=1 dotnet run --no-build --project Lari/Lari.AI.Observability.Logging.Sinks.Otlp.Tests -- --filter-trait "Category=Load"
~~~

| Variable | Default | Meaning |
| --- | --- | --- |
| `LARI_OBS_LOAD` | unset | Set to `1` to run the load category; otherwise the tests are skipped. |
| `LARI_OBS_LOAD_SECONDS` | 10 | Length of each scenario (50,000 events at the default). |
| `LARI_OBS_LOAD_REPORT` | unset | File that receives one result line per scenario. |

Latency numbers depend on the machine; the 1 ms budget is a regression guard, not
a service level. A first run on a developer machine measured a caller p99 of
about 20 to 30 microseconds in every scenario, a peak queue of exactly the cap,
and retained memory of about 7 MB at the 10,000 event cap.
