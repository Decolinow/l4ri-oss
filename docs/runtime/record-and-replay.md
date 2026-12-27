← [Runtime](index.md) · [Documentation home](../README.md)

# Record and replay runs; project template

Turn a real conversation into a deterministic test. Both clients live in `Lari.AI.Runtime`, namespace
`Lari.AI.Runtime.Providers.Recording`.

## Record

Recording is off unless the host wraps a chat client:

```csharp
IChatClient client = new RecordingChatClient(providerClient, "recordings/refund.jsonl");
```

Each completed model call becomes one JSON line: its position, the request (model, instructions, tool names, messages)
and the response. A streamed answer is stored joined. Failed and cancelled calls are not written, and the first call
written replaces an existing file. A recording problem is logged as a warning and never fails the run.

## Secrets

Before writing, the recorder masks as `[redacted]`: values under names such as `password`, `token`, `apiKey` or
`secret` (also inside JSON held in a tool result), authorization and cookie headers, bearer tokens, known API key shapes,
credentials in URLs, private keys, card numbers, the signature of a thinking block, and every value in
`ChatRecordingOptions.KnownSecrets`.

This is a best effort, not a guarantee. A secret with no recognizable shape in free text passes unless you list it, and
personal data is not removed (use `ChatRecordingOptions.Redact`). Base64 attachments in responses are kept as they are.
Read a recording before you commit it, and do not record other people's production traffic without the right to.

## Replay

```csharp
var replay = new ReplayChatClient("recordings/refund.jsonl");
// run the agent with `replay` as its chat client
Assert.Empty(replay.Divergences);
```

In a `ChatClientBuilder` pipeline, `UseLariRecording(path)` and `UseLariReplay(path, strict: false)` do the same. With
`strict` (or `ReplayChatClient.Strict`) a request that differs from the recorded one throws instead of being answered.

Calls are answered in the recorded order. A request that differs (model, instructions, tools or a message) is still
answered, logged as a warning and listed in `Divergences`; asking for more calls than were recorded throws. Tools run for
real, so give a test fake tools where they have effects. Masked values stay masked, so a recorded secret argument
replays as `[redacted]`. A prompt that holds the current date or another changing value reports a divergence on every
replay; keep such values out of the test agent, or ignore that warning.

## Project template

From a checkout of this repository:

```bash
dotnet new install ./templates/lari-agent
dotnet new lari-agent -n MyAgent
```

The result has a host, an agent with one tool, a recording, a test and an evaluation. The template references the
`Lari.AI` packages, so it needs a feed that has them (see [local package feed](../local-package-feed.md)); choose their
version with `--lariVersion`. Without `ANTHROPIC_API_KEY` it replays the shipped recording; with a key and
`LARI_RECORD=<file>` it records your conversation.
