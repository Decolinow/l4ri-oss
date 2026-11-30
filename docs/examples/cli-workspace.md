← [Examples](index.md) · [Documentation home](../README.md)

# CLI agent workspace with approvals and metering

A console host, `Lari/Lari.Samples.CliWorkspace`, that runs a CLI agent against a fake CLI executable and shows the three parts of [CLI agents](../runtime/cli-agents.md) that are hardest to try without installed binaries and provider keys: the typed workspace tools, durable approvals that pause a run and resume it on the same run id, and the metering gateway that stops an attempt at a token cap. It is for an adopter who wants to see how a CLI agent is governed before qualifying a real `claude`, `codex` or `opencode`.

## What it shows

- CLI execution of the `claude-code` kind from an in-memory configuration (`AddLariCliAgentExecution`), with the start-up probe that logs the profile and version ([enable](../runtime/cli-agents.md#enable)).
- Typed workspace tools through the loopback MCP bridge: list, read and write ([typed workspace operations](../runtime/cli-agents.md#typed-workspace-operations)), including the refusal of a `..` path and a reserved name before any approval is requested.
- Durable approvals: the attempt ends, the run waits in `WaitingForApproval`, one `ApprovalRequested` event carries a summary and no content, and a decision resumes a new attempt on the same run id. A rejection, an expiry and the cancellation of a waiting run are shown ([durable approvals](../runtime/cli-agents.md#durable-approvals)).
- The metering gateway: the cap stops the third model call, the process is stopped, the run ends `BudgetExceeded` and the metered tokens are ledgered once ([metering gateway](../runtime/cli-agents.md#metering-gateway)).
- `BudgetPolicy: RequireContainment`: a profile without containment is refused before the process starts when a limited budget applies.

## Architecture

```mermaid
sequenceDiagram
    participant H as Host (CLI backend)
    participant C as Fake CLI process
    participant B as MCP bridge (loopback)
    participant G as Metering gateway (loopback)
    participant U as Scripted upstream
    participant P as Reviewer
    H->>C: start (prompt on stdin, --mcp-config, token in env)
    C->>B: workspace_list_dir, workspace_read_file
    C->>G: model call (gateway token)
    G->>U: forward with the real key
    U-->>G: fixed usage
    C->>B: workspace_write_file
    B-->>H: approval needed, attempt paused
    H-->>P: ApprovalRequested (summary only)
    P->>H: approve
    H->>C: new attempt, same run id
    C->>G: model call (a third call over the cap gets 429)
```

The fake CLI is `Lari/Lari.Samples.CliWorkspace.FakeCli`, a small project of its own: the library starts an absolute-path executable that is not a `.cmd` or `.bat` file and probes `--version`, and the test fake of the runtime tests is internal. It behaves like `claude -p`: it reads the prompt from standard input and the system prompt from `--append-system-prompt-file`, finds the bridge URL in the file named by `--mcp-config` and the token in `LARI_BRIDGE_TOKEN`, calls the tools as JSON-RPC over HTTP, makes model calls to `ANTHROPIC_BASE_URL` with `ANTHROPIC_API_KEY`, and prints the `stream-json` lines the parser documents (init, text deltas, one result). What it does is a small script in the agent's system prompt (`tools`, `list`, `read`, `write`, `readback`, `command`, `model`, `answer`), and the only thing it branches on is the text the host sends when a run continues after a decision.

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Runtime` | CLI execution backend, workspace tool gateway, approval store, metering gateway, the agent runtime and its stores. |
| `Lari.AI.Core` | Ports and records (`ICliApprovalStore`, `AgentRunEvent`, the usage ledger). |
| `Lari.Samples.Common` (not a package) | `AddLariSampleHost`, `ManualTimeProvider` (the approval clock), `SampleConsole`, `SampleMode`. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs no key, no network and no container. Building the solution builds the fake CLI and copies it to `fake-cli/` next to the sample and next to its tests.

## Run it

Windows PowerShell and Linux/macOS (bash) (from the repository root):

```text
dotnet run --project Lari/Lari.Samples.CliWorkspace
```

Add `--json` to print the collected results as one JSON object.

## Expected output

The stable lines of an offline run (the [project README](../../Lari/Lari.Samples.CliWorkspace/README.md#expected-offline-output) has the longer block; the smoke test asserts them):

```text
CLI profile fake-claude (claude-code) version 1.2.3
Run reader: Completed
  list .: README.md, src/
ApprovalRequested: workspace_write_file: write notes.txt (23 bytes)
The event carries the arguments or the file content: no
State after the first attempt: WaitingForApproval
Resumed on the same run id: True
  readback notes.txt: Reviewed by the sample.
Decision refused: The approval expired before it was decided, so the run was ended.
Failure reason: approval_expired
  write ../escape.txt: The path must stay inside the workspace.
  write AGENTS.md: That path is reserved for the CLI's configuration.
Last event: BudgetExceeded
Ledger records for this run: 1, tokens 800 (the metered tokens, once)
Attempts planned: 0; model calls: 0 (refused before the process starts)
Provider key printed anywhere: no
```

## What the offline run proves, and what it does not

It proves that the library's own code paths work end to end with a process that behaves like the documented CLI contract: the plan factory writes the MCP configuration and environment, the bridge authenticates the token and serves the workspace tools, a write needing approval pauses the attempt and the run, a decision resumes the same run in a new attempt, the gateway substitutes the key (the upstream sees only the real key, the process only a loopback address and a token), caps the allowance and ends the run `BudgetExceeded`, and the ledger holds one record per attempt.

It does **not** prove compatibility with the real binaries: the real `claude`, `codex` and `opencode` generate their own request shapes, read their configuration their own way and may report usage differently. That is what `CliLiveCompatibilityTests` and `CliLiveEndToEndTests` are for (`LARI_CLI_LIVE=1`, [cli agents](../runtime/cli-agents.md#compatibility-test-with-the-installed-clis)). Two limits follow from the design and are worth stating:

- **The workspace is private to an attempt and removed after it.** A resume starts a new attempt in a new, empty workspace (resume of the CLI's own session is off). So "the file exists with the approved content" is shown by the fake reading the file back inside the attempt that wrote it, not on disk after the run. The workspace starts empty too: the example seeds it through its own decorator of `ICliExecutionPlanFactory` (the library has no seeding option), which also hands the fake CLI `DOTNET_ROOT` because the plan's environment is minimal and the fake is a .NET application host.
- **The cost is unknown.** No price is configured for the provider and model, so the ledger shows `unknown`, never zero. Whether a resumed turn of a real CLI reports cumulative usage is not documented by the CLIs; the example makes no claim about billing accuracy.

The fake CLI is a .NET apphost. The library starts it with a minimal environment, and the start-up probe and an allowlisted command get no `DOTNET_ROOT`. On Windows the apphost finds the runtime by itself. On Linux and macOS the example starts it through a one-line launcher script, written into the run's temporary folder, that sets `DOTNET_ROOT` to the runtime root of the running host, so a .NET SDK installed under a user folder needs no registration in `/etc/dotnet`. The offline run works on Windows, Linux and macOS with the SDK in its default location.

## Real mode

Real mode is opt-in and was not run while this example was written. It runs an installed CLI at the version you qualified, spends provider tokens, sends the task text to the provider and runs a model that can change its private workspace (its writes need an approval). It prints the warning and needs `LARI_SAMPLE_CONFIRM_COST=1`.

| Variable | Meaning |
| --- | --- |
| `LARI_SAMPLE_MODE=real` | Switches to real mode. |
| `LARI_SAMPLE_CLI_KIND` | Required, no default: `claude-code`, `codex` or `opencode`. |
| `LARI_SAMPLE_CLI_PATH` | Required, no default: the absolute path of the installed CLI. |
| `LARI_SAMPLE_CLI_API_KEY` | Required, no default. Enter it with the secure prompt in [live provider tests](../operations/live-provider-tests.md): never on a command line, never in a file. |
| `LARI_SAMPLE_CLI_MODEL` | Required, no default: the model id. |
| `LARI_SAMPLE_CLI_PROVIDER`, `LARI_SAMPLE_CLI_BASE_URL`, `LARI_SAMPLE_CLI_MAX_TOKENS` | Optional: the provider (default `openai` for `codex`, `anthropic` otherwise), a gateway URL, and the per-attempt cap (default 20000). |

Real mode runs the read-only task and the approval task only; the cap and containment scenarios need the scripted upstream. The key is read from the environment into the profile's connection, never printed, and reaches the CLI only as a per-attempt gateway token.

## Extension points

- Add an agent with another script in `CliWorkspaceApp.cs`.
- Change `MaxTokensPerAttempt`, `Workspace:ApprovalMinutes` or the command allowlist in `BuildHost`. Do not allowlist a command that can write arbitrary files.
- Persist approvals with `AddLariMongoPersistence` or `AddLariPostgresPersistence` so a decision can be taken on another replica.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `The fake CLI was not found next to this program` | Build the solution; the FakeCli project is built before the sample and copied to `fake-cli/`. |
| `CLI profile ... version unknown` | The fake CLI could not start: check that the .NET runtime is at its default location (see the limit above). |
| `Real mode needs LARI_SAMPLE_CLI_KIND, ...` | Real mode has no defaults; set the listed variables and confirm the cost. |
| A run stays `WaitingForApproval` | Decide the approval (`ApproveToolAsync` or the API) and resume the run; an approval past `ApprovalMinutes` ends the run `Failed`. |

## Related documentation

- [CLI agents](../runtime/cli-agents.md) (configuration, approvals, gateway, qualification status)
- [Sample template](sample-template.md)
- [Live provider tests](../operations/live-provider-tests.md) (the secure prompt pattern)
