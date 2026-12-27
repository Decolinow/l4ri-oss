← [Examples](index.md) · [Documentation home](../README.md)

# Multi-agent delegation with the default orchestrator

This example shows a team of agents without a router of your own. The built-in orchestrator (`DefaultAgent`) reads a routing catalog of first-level agents and delegates to one; that agent delegates to two specialists. The run shows the delegation tree, the refusals (a target outside the list, a self-delegation, a cycle), the depth and child limits, access filtering, and the skills and prompt catalog a specialist uses. It is for adopters who want routing and specialists. It runs offline with a scripted model.

## What it shows

- [Default orchestration](../runtime/default-agent-orchestration.md): `AddLariAgentOrchestration`, `DefaultAgentOptions.CreateCore`, `InitializeLariCoreHostAsync` and the first-level routing catalog.
- [Multi-agent delegation](../runtime/execution-loop.md#multi-agent-delegation): `DelegationTargets`, the `delegate_to_<name>` tools, child runs linked by `RootRunId` and `ParentRunId`, `DelegationStarted` and `DelegationCompleted`.
- [Copies and continuation](../runtime/execution-loop.md#copies-and-continuation): the `researcher` agent sends a copy of itself to read and then continues that copy.
- Limits: `RuntimeLimits.MaxDelegationDepth` and `MaxChildAgents`.
- [Skills](../skills/index.md): three `SKILL.md` files from `data/skills/`, `search_skills`, `read_skill`, and the tools a skill adds on the next turn.
- The [prompt catalog](../prompts/index.md): a nested `${{prompt:...}}` reference and a prompt cycle.
- Access: an agent that needs a role is absent from the delegation tools of a user without it.

## Architecture

```mermaid
flowchart TD
    U["User request"] --> O["DefaultAgent orchestrator"]
    O -->|"delegate_to_triage"| T["triage"]
    T -->|"delegate_to_billing"| B["billing (needs the Operator role)"]
    T -->|"delegate_to_shipping"| S["shipping"]
    B -. "delegate back: refused (cycle)" .-> T
    B --> SK["skills: search_skills, read_skill"]
```

One scripted model serves every agent: a rule reads the marker in the agent's system prompt (`[agent:billing]`) and the number of tool results so far, and answers with that agent's next step. The orchestrator has no marker and takes the fallback script. The first-level catalog holds only agents that no other agent delegates to, so the orchestrator sees `triage`; `billing` and `shipping` are triage's children.

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Core` | Agent, skill, prompt and run contracts. |
| `Lari.AI.Runtime` | The in-memory runtime, orchestration, skills and prompts. |
| `Lari.AI.Providers.OpenRouter` | Real mode only: the chat client. |
| `Lari.Samples.Common` (not a package) | Scripted chat client and `AddLariSampleHost`. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.AgentTeam
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.AgentTeam
```

`--json` prints the tables as one JSON object. The data (`data/skills/*.md`, `data/prompts/*.md`) is synthetic and copied next to the program.

## Expected output

An offline run prints these lines every time (the smoke test asserts them):

```text
LARI sample: Multi-agent delegation with the default orchestrator
Mode: offline

== Step 1: The team
agent         delegates to        skills              needs role
------------  ------------------  ------------------  ----------
DefaultAgent  first-level agents  6 built-in skills   -
triage        billing, shipping   team.triage-rubric  -
billing       -                   team.refund-policy  Operator
shipping      -                   team.shipping-sla   -
refusal agents: solo (targets itself), loner (no targets), ping and pong (target each other)
built-in orchestrators after initializing twice: 1

== Step 2: Prompts and skills from the catalogs
system prompt of triage as sent (nested prompt reference expanded, skill index and knowledge base inserted):
  [agent:triage] You split requests. Ground every answer in the evidence you were given.
  Do not invent facts. If the evidence does not contain the answer, say that it is missing. Your skills:
  - team.triage-rubric: Use when a request must be split between billing and shipping.
  Authorized shared knowledge collections for this specialist: support-faq. Prefer the collection that best matches the request, and use focused document follow-up when a broad result is not enough. Answer from the excerpts a knowledge search returns and name the source (title and page when given) you used. When the excerpts do not contain the answer, say so instead of answering from memory.
first-level agents in the orchestrator's routing catalog:
  - triage - Splits a request between billing and shipping.; capabilities: classify_request
a prompt cycle (team.loop-a and team.loop-b reference each other): run ended with RunFailed: Prompt expansion cycle detected at 'team.loop-a'.

== Step 3: One request that needs two specialists (staff-1)
delegation tree:
  run-1 DefaultAgent (root)
    run-2 triage (parent run-1, root run-1)
      run-3 billing (parent run-2, root run-1)
      run-4 shipping (parent run-2, root run-1)
every child run carries the root run id: yes
tools that ran: get_invoice:INV-7, issue_credit:INV-7, track_parcel:PARCEL-9

== Step 4: Skills: read_skill adds the skill's tools on the next turn
  billing call 1: get_invoice, read_skill, search_skills
  billing call 2: get_invoice, read_skill, search_skills
  billing call 3: get_invoice, read_skill, search_skills
  billing call 4: get_invoice, issue_credit, read_skill, search_skills
  billing call 5: get_invoice, issue_credit, read_skill, search_skills
  billing call 6: get_invoice, issue_credit, read_skill, search_skills
issue_credit appears only after read_skill (call 4 follows the read in call 3); delete_invoice never does, because the caller lacks billing.admin
in the order sent, call 4 keeps the tools of call 3 in place and appends issue_credit at the end: yes
(the list stays a prefix, so a provider that caches the prompt prefix, such as Anthropic with PromptCaching on, misses once on call 4 and reads again after it; offline there is no cache to measure)
the model asked for delete_invoice anyway: billing: Tool 'delete_invoice' is not enabled for agent 'billing' in this run.

== Step 5: Access: visitor-1 has no access to billing
delegation tools offered to triage for visitor-1: delegate_to_shipping
(for staff-1 it was delegate_to_billing, delegate_to_shipping)
the model asked for delegate_to_billing anyway: triage: Tool 'delegate_to_billing' is not enabled for agent 'triage' in this run.
delegation tree:
  run-1 DefaultAgent (root)
    run-2 triage (parent run-1, root run-1)
      run-3 shipping (parent run-2, root run-1)

== Step 6: Refusals: the parent continues
solo delegates to itself:
  solo: Delegation to agent '<agent>' rejected: would create a delegation cycle.
  the parent run: RunCompleted
loner delegates to an agent outside its targets:
  loner: Tool 'delegate_to_billing' is not enabled for agent 'loner' in this run.
  the parent run: RunCompleted
ping delegates in a cycle (ping, pong, ping):
  pong: Delegation to agent '<agent>' rejected: would create a delegation cycle.
  the parent run: RunCompleted

== Step 7: A copy of the agent, then the same copy continued
delegation tree:
  run-1 researcher (root)
    run-2 researcher (parent run-1, root run-1)
    run-3 researcher (parent run-1, root run-1)
tools that ran: track_parcel:PARCEL-9 (once: the continued copy kept what it had read)

== Step 8: Limits
MaxDelegationDepth = 1: the orchestrator may delegate to triage (depth 1) but triage may not delegate further:
delegation tree:
  run-1 DefaultAgent (root)
    run-2 triage (parent run-1, root run-1)
  triage: Delegation to agent '<agent>' rejected: maximum delegation depth (1) exceeded.
  tools that ran: none
MaxChildAgents = 1: triage may start one child:
delegation tree:
  run-1 DefaultAgent (root)
    run-2 triage (parent run-1, root run-1)
      run-3 billing (parent run-2, root run-1)
  triage: Delegation to agent '<agent>' rejected: max child agents (1) reached.
```

How to read it:

- **The tree.** The orchestrator delegates to `triage` (the only first-level agent), and `triage` delegates to `billing` and `shipping`. Each child has its own run linked to its parent and to the root. Events of the whole tree arrive on the root run's stream; the runtime copies a child's events onto its parent's stream with `SourceRunId` set.
- **Refusals.** A target that is not in `DelegationTargets` is not offered as a tool, so the model's call ends in `ToolAuthorizationDenied`. A self-target and a cycle are offered but refused when the delegation starts, with the message "would create a delegation cycle". In every case the calling run continues and completes.
- **A copy of the agent.** `researcher` delegates to a copy of itself and then continues that same copy with a follow-up; the copy keeps what it had read, so `track_parcel` runs once.
- **Limits.** With `MaxDelegationDepth` 1 the second level is refused; with `MaxChildAgents` 1 the second child is refused.
- **Access.** `billing` requires the role `Operator` (the name of the built-in `operator` access profile; the sample gives that profile to the staff user). For `visitor-1` the tool `delegate_to_billing` is not offered to `triage`, and the model's attempt to call it is refused. The orchestrator's catalog never lists `billing` for either user, because it is not a first-level agent; the filtering shows in what `triage` is offered.
- **Skills and the prompt cache.** The listing above is sorted for reading. The sample also records the tool list in the order the runtime sent it (`ToolSnapshotChatClient.OrderedSnapshots`) and checks the claim of [skills and the prompt cache](../skills/prompt-caching.md): tools already offered keep their position and the skill's tools are appended at the end, so the request prefix is unchanged up to the new tool. What that means for a real cache (one miss on the call that sees the new list, reads again after it, one miss per skill read in a conversation) depends on the provider and on `PromptCaching`; the scripted model has no cache, so the sample proves the ordering and measures no hit ratio. The real-provider measurement (`skills.mid-conversation-cache`) is described under [how to measure it](../skills/prompt-caching.md#how-to-measure-it).
- **Skills.** `read_skill` activates a skill for the run; the runtime offers its allowed tools from the next model call. `delete_invoice` is in the skill but needs `billing.admin`, which the caller lacks, so it is never offered.
- **Prompts.** `${{prompt:team.evidence-grounding}}` expands recursively into `team.no-invention`. A cycle between two prompts fails the run with `RunFailed` and a message that names the prompt.

## Real mode

Real mode sends one request through the orchestrator to a real model and prints the tree. It is opt-in and costs money: every agent of the tree makes its own calls, and the request, the prompts and the delegated briefs go to the provider. The tree can differ from run to run, because the model, not a script, chooses the calls. The refusals and limits steps run only offline.

```powershell
$env:LARI_SAMPLE_MODE = "real"
$env:LARI_SAMPLE_CONFIRM_COST = "1"
$env:LARI_SAMPLE_MODEL = "<an OpenRouter model id>"
# Enter the key with the secure prompt of live provider tests, in this terminal only:
$secure = Read-Host -AsSecureString "OpenRouter key"
$env:OPENROUTER_API_KEY = [System.Net.NetworkCredential]::new("", $secure).Password
dotnet run --project Lari/Lari.Samples.AgentTeam
```

Never put the key in a file or on a command line ([live provider tests](../operations/live-provider-tests.md)). Without `LARI_SAMPLE_CONFIRM_COST=1`, the key and the model, nothing starts. This path was not run in this repository.

### Use a real model elsewhere

Pass any `IChatClient` as `SampleOptions.ChatClient` in your own host (or register an `IChatClientProvider` under the agents' `ChatClientName`) and give the agents a real `modelId`.

## Extension points

- A new specialist: an `AgentDefinition` with its tools, `KnowledgeBases` and `SkillBindings`, listed in a parent's `DelegationTargets`.
- A new skill: a `SKILL.md` file with `name`, `description` and `allowed-tools`, loaded through `ISkillMarkdownCodec` into `ISkillCatalog`.
- A new prompt: an `IPromptCatalog` entry, referenced as `${{prompt:key}}` in operator text only.
- Access: `AgentDefinition.RequiredRoles` (and, in a hosted setting, the access policy of the host).

## Findings and limits

- `ScriptedRequest.Options` of `Lari.Samples.Common` keeps the runtime's own `ChatOptions` object, and the runtime replaces its tool list after a skill is read. A recorded request therefore shows the latest tool list, not the list of that call. The example records the list at call time with a small wrapper (`ToolSnapshotChatClient`).
- The first-level catalog holds agents that no other agent delegates to. Children of `triage` are not in it, which is why the tree has three levels.
- Refusals that mean "not allowed" (not a target, not permitted for the user) and "not offered" share the message "is not enabled for agent ... in this run"; the cycle, depth and child limits use their own rejection messages. The `DelegationCompleted` message carries the agent id, so the example masks it in the output.
- A prompt cycle ends the run with `RunFailed` and a message; it does not throw from the run enumeration.
- Knowledge bases are named on the agents but no collection exists here; retrieval is shown by the [support agent example](support-agent.md).
- Out of scope: tenant administration of agents, durable delegation after a restart and plans.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `ModuleNotEnabledException` when registering an agent | The host gates agents by tenant module enablement; call `EnableSampleModulesAsync` for the tenant, with `skills` and `prompts` for this example. |
| `read_skill` says "not available for this agent" | The agent needs an `AgentSkillBinding` (`SkillBindings` on the agent) for the key and the skill must be enabled. |
| The orchestrator does not list a specialist | Agents that another agent delegates to are not first-level; give the specialist no incoming `DelegationTargets` edge or call its parent. |
| A user cannot reach an agent | Check `RequiredRoles` and the user's access profiles (a role is the name of a built-in profile the user holds). |

## Related documentation

- [Default orchestration](../runtime/default-agent-orchestration.md), [execution loop](../runtime/execution-loop.md#multi-agent-delegation), [skills](../skills/index.md) and [prompts](../prompts/index.md).
- [Sample template](sample-template.md) and [example index](index.md).
