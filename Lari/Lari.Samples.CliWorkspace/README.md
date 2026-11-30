# Lari.Samples.CliWorkspace

A console host that runs a CLI agent (the `claude-code` execution kind) against a fake CLI executable and shows the typed workspace tools, durable approvals with pause and resume, and the metering gateway with its token cap, all offline. The full guide is [docs/examples/cli-workspace.md](../../docs/examples/cli-workspace.md).

The fake CLI is a project of its own, [`Lari.Samples.CliWorkspace.FakeCli`](../Lari.Samples.CliWorkspace.FakeCli): a native executable (not a `.cmd` or `.bat` file), because the library starts an absolute-path executable and probes `--version`.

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

## Packages used

`Lari.AI.Runtime` (CLI execution, workspace gateway, approvals, metering gateway, the agent runtime), `Lari.AI.Core` (ports and records), and `Lari.Samples.Common` (the in-memory sample host, `ManualTimeProvider`, `SampleConsole`).

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs no key, no network and no container: the fake CLI, the scripted upstream and the host all run on loopback. Building the solution builds the fake CLI and copies it to `fake-cli/` next to the sample.

## Run

Windows PowerShell, from the repository root:

```powershell
dotnet run --project Lari/Lari.Samples.CliWorkspace
dotnet run --project Lari/Lari.Samples.CliWorkspace -- --json
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.CliWorkspace
```

## Expected offline output

The smoke test asserts these lines (ids and timings are never printed):

```text
LARI sample: CLI agent workspace
Mode: offline

== Step 1: Start the host and probe the CLI
CLI profile fake-claude (claude-code) version 1.2.3

== Step 2: Read-only task: no approval
Run reader: Completed
Answer:
  tools: workspace_list_dir, workspace_read_file, workspace_run_command, workspace_write_file
  list .: README.md, src/
  list src: greeting.txt
  read README.md: # Greeter
  model calls answered: 1
Approvals requested: 0

== Step 3: Write that needs approval: pause, approve, resume on the same run
ApprovalRequested: workspace_write_file: write notes.txt (23 bytes)
The event carries the arguments or the file content: no
State after the first attempt: WaitingForApproval
Decision by sample-reviewer: approved
Resumed on the same run id: True
Run writer-approved: Completed
  write notes.txt: Wrote 23 bytes to notes.txt.
  readback notes.txt: Reviewed by the sample.
Approval state after the resume: Consumed
(then a rejection, an expiry and a cancellation of a waiting run)

== Step 4: Paths refused before any approval is requested
  write ../escape.txt: The path must stay inside the workspace.
  write AGENTS.md: That path is reserved for the CLI's configuration.

== Step 5: Metering gateway: the cap stops the third model call
Last event: BudgetExceeded
Ledger records for this run: 1, tokens 800 (the metered tokens, once)

== Step 6: RequireContainment: a limited budget refuses a profile without containment
Attempts planned: 0; model calls: 0 (refused before the process starts)

== Step 7: Ledger, one record per attempt
(a table: run, attempt, module claude-code, model, tokens, cost unknown)

== Step 8: Check what is left
Attempt workspace folders left under the root: 0
Provider key printed anywhere: no
```

## Real mode

Real mode runs an installed `claude`, `codex` or `opencode` binary at the version you qualified. It spends provider tokens, sends the task text to the provider and runs a model that can change its private workspace (writes need an approval). It is code and documentation only here: it was not run while this sample was written.

| Variable | Meaning |
| --- | --- |
| `LARI_SAMPLE_MODE=real` | Switches to real mode. |
| `LARI_SAMPLE_CLI_KIND` | Required, no default: `claude-code`, `codex` or `opencode`. |
| `LARI_SAMPLE_CLI_PATH` | Required, no default: the absolute path of the installed CLI (a `.cmd` or `.bat` shim is refused). |
| `LARI_SAMPLE_CLI_API_KEY` | Required, no default. Enter it with the secure prompt of [live provider tests](../../docs/operations/live-provider-tests.md), never on a command line or in a file. |
| `LARI_SAMPLE_CLI_MODEL` | Required, no default: the model id. |
| `LARI_SAMPLE_CLI_PROVIDER` | Optional: the provider (default `openai` for `codex`, `anthropic` otherwise). |
| `LARI_SAMPLE_CLI_MAX_TOKENS` | Optional: the per-attempt cap of the metering gateway (default 20000). |
| `LARI_SAMPLE_CONFIRM_COST=1` | Required before the first paid call. |

Real mode runs the read-only task and the approval task only (the cap and containment scenarios need the scripted upstream). Nothing here proves compatibility with the real binaries: that is what `CliLiveCompatibilityTests` and `CliLiveEndToEndTests` do with `LARI_CLI_LIVE=1`.

## How to extend

- Add an agent with another `FAKE-CLI-SCRIPT` in `CliWorkspaceApp.cs` (the script language is described at the top of the fake CLI's `Program.cs`).
- Change the cap with `MaxTokensPerAttempt`, or the approval lifetime with `Workspace:ApprovalMinutes`, in `BuildHost`.
- Do not allowlist a command that can write arbitrary files: the deny list does not cover what an allowlisted command writes.
