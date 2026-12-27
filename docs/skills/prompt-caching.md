← [Skills](index.md)

# Skills and the prompt cache

Question: is it sound to load a skill in the middle of a conversation (`search_skills`, then `read_skill`, which adds the skill's tools to the run and, from then on, to every later run of the conversation), and what does the extra tool do to the provider's prompt cache? This page states what the code does, what is expected from the provider, and how to measure it. The expected cache behavior below can be checked against your own provider account with the opt-in live scenario `skills.mid-conversation-cache`.

## What the runtime does

- A skill is bound to an agent. `read_skill` records the activation for the current run **and for the whole conversation**: an ordered list on the chat session ([design](conversation-activation.md)). The next run of the same session restores it before its first model request, revalidated against the current binding, skill version, owner and permissions, and the skill's tools are part of the tool list of that first request. The run record (`ISkillActivationStore`, keyed by run id, cleared when the run ends) still exists and covers a run without a session.
- After a tool round that read a skill, the runtime rebuilds the tool list with `AppendOnlyTools` ([`InMemoryAgentRuntime`](../../Lari/Lari.AI.Runtime/Agents/Application/InMemoryAgentRuntime.cs)): tools already offered keep their position and definition, the skill's tools are appended at the end. Nothing is inserted in the middle and nothing is reordered.
- A **restored** skill needs none of the next two points: its tools are in the list from the first request of the run, so there is no mid-run change, no mid-run `ThinkingReplay.Reset` and no new miss. (Once, before the first request of a run that restores or drops skills, the signed reasoning of the loaded history is cleared, because it was signed against the older list; see the [design](conversation-activation.md#7-thinking-models).) The runtime builds the list with the active skills' tools **last**, in the order of first activation (after the delegation and background-query tools), which is where `AppendOnlyTools` put them during the turn that read the skill: the list a later turn starts with equals the list the earlier turn ended with.
- When the list changed during a run (a skill read in this run), the runtime clears the signed thinking payloads of the messages it keeps (`ThinkingReplay.Reset`), because a provider that signs reasoning binds the signature to the whole prefix, tools included.
- The Anthropic client then sends an open tool round whose signed blocks were cleared without thinking: with adaptive thinking nothing has to change; with the legacy manual budget (`ThinkingBudgetTokens`) thinking is turned off for that one request and the response carries the note `lari.anthropic.thinking_off_open_tool_round`. If the API still refuses a replayed block, the client repeats the request once without the thinking blocks and reports `lari.anthropic.thinking_blocks_dropped` (a response note and the counter `lari_anthropic_thinking_blocks_dropped_total`, expected to stay at zero). Neither note is a run event: the run trace does not show them; only the counter can be read from outside, when the host exposes `/metrics` (see [observability](../observability/index.md)).
- The usage of every model call is one `UsageRecorded` event (input, output, cache read, cache write, reasoning tokens), emitted before the tool events of that round, and one row of the usage ledger.

## What to expect from the cache

With Anthropic the cached prefix is built in the order tools, system, messages. `PromptCaching` is on by default in the module configuration and must be on for any of this to show; below the model's minimum prompt size (up to 4,096 tokens, see the [Anthropic provider notes](../providers/index.md)) both cache fields stay 0.

| Call | Expected cache behaviour | Why |
| --- | --- | --- |
| First call of a run | cache write, no read | nothing cached for this prefix yet |
| Calls before the activation | read grows, small write | the prefix only grows at the end |
| First call with the appended tools (the **activation call**) | **miss**: no read, a write of the whole new prefix | the tools block, the first block of the prefix, is different |
| Call after it | read again, about the size of the activation call's write | the new prefix is stable from here on |
| Control run (same prompt, the tool already offered, no skill) | read on every call from the second, growing | the prefix never changes |
| First call of a **later turn** of the same conversation (the skill restored at the start of the run) | read, about the size of the previous turn's last prefix | the tool list is the one the previous turn ended with, so the tools block is unchanged |

So the idea is valid, and adding a tool does invalidate the cache, once: one call pays the write price for the whole prefix, and every later call of the run and every later turn of the conversation reads it again. A conversation pays one miss per skill it reads, not one per turn, because the activation is kept for the whole conversation. A skill that is dropped (binding disabled, version changed) changes the tools block once, at the start of the next run. If that matters for an agent, the alternative is to offer every tool the skill may grant from the first round and refuse the call until the skill was read; that trades the one-time miss for tool definitions that are always sent and always in the prompt.

## How to measure it

```
node scripts/real-tests/run.mjs --url <host> --suite skills --scenario skills.mid-conversation-tools,skills.mid-conversation-thinking,skills.mid-conversation-cache
```

`skills.mid-conversation-cache` runs, per configured real provider (Anthropic first and asserted; Gemini and OpenRouter informational), the same long stable system prompt (about 24,000 characters, with a per-run marker so an earlier run inside the cache lifetime cannot warm the prefix) twice: once with a skill read in the middle of the run (two random-number calls, `search_skills`, `read_skill`, two `generate_guid` calls) and once as a control with the tools offered from the start. It then runs **a later turn of the same session** on the first agent (one more identifier, no `read_skill`). It prints the call-by-call tables to the console and stores them in the report (`metrics` and `notes` of the scenario). It asserts for Anthropic that the calls before the activation read the cache, that the call after the activation call reads it again, that the control reads on every call from the second and never shrinks, and that the later turn restored the skill (`SkillRestored`, no `read_skill`), reads the cache **on its first call**, reads at least what the previous turn's last call read, and reads on every call. The activation call itself is recorded and compared with the expectation above; a different result is printed as a finding instead of failing the scenario, so that the real behaviour is documented rather than forced.

The agent override `PromptCaching = true` and `reasoningEffort = none` are set per agent (both are agent-overridable), so a host that has caching off globally is measured correctly and thinking does not add its own cache invalidators to the numbers.

## What the scenario reports

The scenario prints the call-by-call tables to the console and stores them in the report. Each row is a model call with its cache read and cache write tokens.

| Report field | Meaning |
| --- | --- |
| Calls before activation | Cache read and write per call before `read_skill` |
| Activation call | The first call with the appended tools; expected to be a miss, but a partial hit or a hit is reported as a finding, not a failure |
| Calls after activation | Read again, about the size of the activation call's write |
| Control run | Same prompt with the tool offered from the start; reads on every call from the second |
| Later turn, skill restored | First call of the next turn; reads the cache without `read_skill` |
| Gemini, OpenRouter | Informational only, not asserted |

The scenario needs your own provider credentials and spends real tokens; see [live provider tests](../operations/live-provider-tests.md) for the cost guards.

## Thinking models

`skills.mid-conversation-thinking` runs the same three-turn conversation on Anthropic with adaptive thinking (reasoning effort set on the agent) and, where the model takes it, with the legacy manual budget. It asserts that no request is refused, that the model really reasoned before the activation (otherwise the check is reported as not exercised, not passed), that the identifier returned by the new tool is in the answer on the activation turn and on the next turn (where the skill is restored: no `read_skill`, the `SkillRestored` marker before the first tool call), and, when `/metrics` is reachable, that the drop counter did not grow. When `/metrics` is not exposed that check is skipped with the reason: the trace cannot show a drop-and-retry.

## Find the byte that broke the prefix

The provider caches a byte prefix (tools, then system, then messages). When a request that should reuse an earlier one reads nothing, set `Lari:Diagnostics:AnthropicRequestFingerprints` to `true` and restart the host (off by default; read when a provider client is created; the Compose file maps `LARI_ANTHROPIC_REQUEST_FINGERPRINTS=true` to it). Every Anthropic request then logs one information line, for example:

```
tools=9f2c...:4210#12 system=a81d...:1873 params=77b0...:96 messages=[0:user:210:c3d1... chain 5e0a... blocks (text@150@1f2e3d4c), 1:assistant:...]
```

Each part is a SHA-256 (first 16 hex characters) and a length of the exact bytes sent, never content. `chain` hashes tools, system and the messages up to that index, so the first index where the chain of two requests differs is where their cacheable prefixes stop matching; the per-block hashes inside that message name the block. Compare the last request of the turn that activated a skill with the first request of the turn that restored it: everything up to the end of the earlier request must be equal.

## Related

- [Skills](index.md), [Skills stay active for the whole conversation](conversation-activation.md) and [Execution loop: stable request prefix](../runtime/execution-loop.md#stable-request-prefix-across-rounds).
- Scenario ids: `skills.mid-conversation-tools`, `skills.mid-conversation-thinking`, `skills.mid-conversation-cache` ([real-world validation](../operations/real-world-validation.md)).
