# Lari.Samples.AgentTeam

Multi-agent delegation with the built-in orchestrator, offline. One console process composes the in-memory host, creates `DefaultAgent` with `DefaultAgentOptions.CreateCore`, registers three specialists (`triage`, `billing`, `shipping`) and runs one request that needs two of them. It then shows the delegation tree, the refusals (a target outside the list, a self-delegation, a cycle), an agent that delegates to a copy of itself and continues it, the depth and child limits, access filtering, and the skills and prompt catalog a specialist uses. The full guide is [docs/examples/agent-team.md](../../docs/examples/agent-team.md).

Offline by default: no key, no network, no container. One scripted model serves every agent, choosing each agent's next step from the marker in its system prompt.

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

## Packages used

`Lari.AI.Core`, `Lari.AI.Runtime`, `Lari.Samples.Common` and, for real mode only, `Lari.AI.Providers.OpenRouter`.

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.AgentTeam
dotnet run --project Lari/Lari.Samples.AgentTeam -- --json
```

Linux/macOS (bash): the same commands. The skills (`data/skills/*.md`, `SKILL.md` format) and prompts (`data/prompts/*.md`) are synthetic and copied next to the program.

## Expected output (offline)

The same lines on every run (ids and timestamps are not printed; run labels `run-1` to `run-4` follow the order of the runs). The full listing is in the guide; its main lines are:

```text
== Step 3: One request that needs two specialists (staff-1)
delegation tree:
  run-1 DefaultAgent (root)
    run-2 triage (parent run-1, root run-1)
      run-3 billing (parent run-2, root run-1)
      run-4 shipping (parent run-2, root run-1)
every child run carries the root run id: yes

== Step 4: Skills: read_skill adds the skill's tools on the next turn
  billing call 3: get_invoice, read_skill, search_skills
  billing call 4: get_invoice, issue_credit, read_skill, search_skills

== Step 6: Refusals: the parent continues
solo delegates to itself:
  solo: Delegation to agent '<agent>' rejected: would create a delegation cycle.

== Step 7: A copy of the agent, then the same copy continued
tools that ran: track_parcel:PARCEL-9 (once: the continued copy kept what it had read)

== Step 8: Limits
  triage: Delegation to agent '<agent>' rejected: maximum delegation depth (1) exceeded.
  triage: Delegation to agent '<agent>' rejected: max child agents (1) reached.
```

## Real mode

Opt-in, costs money, and sends the request, the prompts and the delegated briefs to OpenRouter. It runs one request through the orchestrator with a real model and prints the tree (the refusal and limit steps are offline only). It needs three variables in the terminal; the key is entered with the secure prompt of [live provider tests](../../docs/operations/live-provider-tests.md), never in a file or on a command line:

```powershell
$env:LARI_SAMPLE_MODE = "real"
$env:LARI_SAMPLE_CONFIRM_COST = "1"
$env:LARI_SAMPLE_MODEL = "<an OpenRouter model id>"
$secure = Read-Host -AsSecureString "OpenRouter key"
$env:OPENROUTER_API_KEY = [System.Net.NetworkCredential]::new("", $secure).Password
dotnet run --project Lari/Lari.Samples.AgentTeam
```

Without the confirmation, the key and the model nothing starts. This path was not run in this repository; the cost depends on the model and on how many agents the model involves.

## How to extend

- Add a specialist: an `AgentDefinition` with tools, `KnowledgeBases` and `SkillBindings`, added to a parent's `DelegationTargets`.
- Add a skill: a `SKILL.md` file under `data/skills/` (the example loads every file there through `ISkillMarkdownCodec`).
- Add a prompt: a file under `data/prompts/`; reference it as `${{prompt:<file name>}}` in a system prompt.
- Change a limit: `Runtime:Limits:MaxDelegationDepth` or `Runtime:Limits:MaxChildAgents` in the host configuration (`SampleOptions.Configuration` here).
