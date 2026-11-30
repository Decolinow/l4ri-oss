# Redis memory and event bus alerts

The Redis that holds the distributed locks also holds the run event bus when the API runs as several replicas. With `maxmemory-policy noeviction` (the fencing counters of the locks must not be evicted) a full Redis refuses writes, so the memory of Redis is watched by the API itself and alerted on. This page lists the metrics, the health check and the rules; the Helm chart renders the same rules (see [the chart README](../../helm/l4ri-app/README.md#redis-memory-alerts)).

## Where the figures come from

The API reads `INFO memory` and the lag of the observer group every `Lari:Redis:EventBus:MemoryPollInterval` (15 seconds by default) and exposes them on its metrics endpoint. No Redis exporter is needed. The meter is `Lari.AI.Distribution.Redis`; the Prometheus names below are what the Prometheus exporter makes of the OpenTelemetry names.

The Prometheus names follow the pinned exporter (`OpenTelemetry.Exporter.Prometheus.AspNetCore` 1.18.0-beta.1): a gauge `lari.redis.memory.used_bytes` of unit `By` is scraped as `lari_redis_memory_used_bytes`. The exporter adds the unit suffix only when the name does not already contain it, so there is no `_bytes_bytes`; the dashboards' metric inventory (`scripts/observability/dashboards/metrics.json`) uses the same rule and a test checks it.

| Prometheus name | OpenTelemetry name | Meaning |
| --- | --- | --- |
| `lari_redis_memory_used_bytes` | `lari.redis.memory.used_bytes` | `used_memory` |
| `lari_redis_memory_max_bytes` | `lari.redis.memory.max_bytes` | `maxmemory` (0 when no limit is set) |
| `lari_redis_memory_used_ratio` | `lari.redis.memory.used_ratio` | used over max; 0 when no limit is set |
| `lari_redis_up` | `lari.redis.up` | 1 when the last call answered, 0 when it did not |
| `lari_redis_feed_lag` | `lari.redis.feed.lag` | feed entries not yet delivered to the observer group, summed over the partitions |
| `lari_redis_feed_pending` | `lari.redis.feed.pending` | feed entries delivered and not yet acknowledged |
| `lari_redis_bus_shed_total` | `lari.redis.bus.shed` | delta events not written to a run's live tail because memory is above the high watermark |
| `lari_redis_bus_write_failures_total` | `lari.redis.bus.write_failures` | publishes Redis refused (out of memory) |
| `lari_redis_feed_trimmed_unacked_total` | `lari.redis.feed.trimmed_unacked` | publishes that found a feed partition at its hard cap, so older entries went before they were acknowledged |
| `lari_redis_lock_failures_total` | `lari.redis.lock.failures` | lock calls that failed because Redis did not answer (locks fail closed) |
| `lari_login_attempts_fallback_total` | `lari.login_attempts.fallback` | failed-login counter calls served by the durable store because Redis did not answer |

Above `Lari:Redis:EventBus:HighWatermarkPercent` (85) the bus stops writing delta events to the live tail of a run; the global feed, and so the durable history, keeps them. A subscriber then sees the message when the final event arrives instead of token by token.

## Health check

`redis-memory` reports `Degraded` at `Lari:Redis:Memory:WarnPercent` (80) and `Unhealthy` at `Lari:Redis:Memory:CriticalPercent` (95), and `Unhealthy` when the last reading did not reach Redis. It is tagged `redis` and not `ready`: it shows in `/health` and does not make a pod unready, so a full Redis does not take every API pod out of the load balancer.

## Rules

```yaml
groups:
  - name: lari-redis
    rules:
      - alert: LariRedisMemoryHigh        # warning
        expr: lari_redis_memory_used_ratio > 0.80
        for: 5m
      - alert: LariRedisMemoryCritical    # critical
        expr: lari_redis_memory_used_ratio > 0.95
        for: 1m
      - alert: LariRedisBusShedding       # warning
        expr: increase(lari_redis_bus_shed_total[5m]) > 0
      - alert: LariRedisUnreachable       # critical
        expr: lari_redis_up == 0
        for: 1m
      - alert: LariRedisFeedLagHigh       # warning: the durable history is falling behind the bus
        expr: lari_redis_feed_lag > 5000
        for: 2m
```

The chart renders them when `observability.alerts.enabled` is true: a rules file the bundled Prometheus loads, and, with `observability.alerts.prometheusRule.enabled`, a `PrometheusRule` object for an operator's own Prometheus (it needs the `monitoring.coreos.com/v1` API, or `forceRender` for `helm template`). The bundled stack has no Alertmanager: the rules show as firing in Prometheus and in Grafana's alert list, and routing to a pager belongs to the operator's own Alertmanager. For an install without the chart, copy the block above into a rules file your Prometheus loads.

The other alert rules (platform, models, API, infrastructure) and the Compose switch are in [Alert rules and runbooks](alerts.md); the five Redis rules stay in the chart template and are rendered with them.

## Access cache rules

The access cache ([Persistence](../persistence/index.md#access-cache-redis)) has its own group, `lari-access-cache`, in the generated rule file (`files/observability/alerts/lari-alerts.yaml`), so it is rendered with the other generated groups: the chart with `observability.alerts.enabled`, Compose through `LARI_ALERT_RULES_DIR`, and a `PrometheusRule` with `observability.alerts.prometheusRule.enabled`. The four rules (names and expressions are the generated file's; the runbook text is in [Alert rules and runbooks](alerts.md)) follow [Access cache metrics](../observability/index.md#access-cache-metrics):

```yaml
groups:
  - name: lari-access-cache
    rules:
      - alert: LariAccessCacheInvalidationFailing   # critical: a revoked grant may live up to the L2 lifetime
        expr: increase(lari_access_cache_invalidation_failures_total[5m]) > 0
      - alert: LariAccessCacheFallingBack           # warning: Redis is failing, the stores answer (slower, still correct)
        expr: sum(rate(lari_access_cache_fallback_total[5m])) > 0.1
        for: 5m
      - alert: LariAccessCacheTamper                # critical: values in Redis fail their integrity check (planted values, or replicas with different LARI_ENCRYPTION_KEY)
        expr: increase(lari_access_cache_tamper_total[10m]) > 0
      - alert: LariAccessCacheFeedDown              # warning: other replicas learn of a revocation only through the short L1 lifetime
        expr: increase(lari_access_cache_subscribe_failures_total[5m]) > 3
        for: 5m
```

The Infrastructure dashboard shows the Redis side; the access cache panels (hit ratio per layer, fallbacks, invalidations, tamper) are in the **Access cache** section of the API and platform dashboard.

**The Redis status card needs `INFO`.** The Storage and health view reads `INFO` through its own connection (same connection string, admin mode on, only `INFO` is sent, one extra connection per API process, opened on first use). A Redis ACL user that may not run `INFO`, or a Redis that renames or blocks it, makes the card show "unavailable" with the exception type; nothing else depends on it. The access cache itself needs only `GET`, `SET`, `EVAL`, `TIME`, `PUBLISH` and `SUBSCRIBE` ([Replicated install](replicated-install.md#the-access-cache)).

## Sizing

An event takes about 700 bytes in a stream. The worst case for the bus is

```text
bytes = 700 * ((ActiveRuns + RunsFinishedPerSecond * TerminalRetentionSeconds) * RunStreamMaxLength + AllRunsStreamMaxLength * FeedPartitions)
```

plus about 200 bytes per run for the fence and epoch keys over `FenceRetention`. With the defaults (100 active runs at the cap, one run finished per second) that is 700 * ((100 + 60) * 2000 + 20000 * 4), about 283 MB, an upper bound because real runs are far below their cap. The chart gives a replicated release `redis.eventBus.maxmemory: 512mb` with a container limit of `768Mi` (maxmemory plus 50 percent); the small `redis.maxmemory: 64mb` stays for a single replica, where the bus is not on. The figure of 700 bytes is an estimate: measure `MEMORY USAGE` of a run stream and `INFO memory` after a real load before relying on it.
