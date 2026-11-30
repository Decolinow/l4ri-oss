# Lari.Samples.EventStreaming.Consumer

The consumer half of the [event streaming example](../../docs/examples/event-streaming.md). It has no package dependencies:

- `HubClient`: a minimal client for the SignalR JSON protocol over a WebSocket, enough for the Lari.AI run hub (`SubscribeRun(runId, afterSequence)`, `OnEvent`, `ApproveTool`, `RejectTool`). It exists because `Microsoft.AspNetCore.SignalR.Client` is not in this repository's central package management; a real consumer uses `HubConnection`.
- `JsonlConsumer`: reads Kafka-shaped records (topic, key, headers, JSON value), de-duplicates by the `lari-event-id` header and orders each run by `Sequence`.
- `RunEventView`: the few members of an event a consumer needs, read from the hub's camel-case JSON or from the Kafka value.

## Run it against a running host

The token is read from the `LARI_SAMPLE_ACCESS_TOKEN` variable of the current terminal; it is never accepted on the command line. Obtain one from the host you are running (this sample's host prints no tokens).

```powershell
$env:LARI_SAMPLE_ACCESS_TOKEN = "<access token of a user of the run's tenant>"
dotnet run --project Lari/Lari.Samples.EventStreaming.Consumer -- hub --url http://127.0.0.1:<port>/hubs/lari/runs --run <run-guid> --after 17
dotnet run --project Lari/Lari.Samples.EventStreaming.Consumer -- file --path <kafka-records.jsonl>
```

`hub` replays the history after `--after` (omit it for the whole run) and then follows the run live; on a lost connection, reconnect with the last sequence you printed. The token is sent as the `access_token` query value on the hub path, which the Lari.AI bearer handler accepts there; use it only over loopback or TLS.

`file` prints each run found in the file with duplicates dropped and events in sequence order.
