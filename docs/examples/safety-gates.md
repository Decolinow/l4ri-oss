← [Examples](index.md) · [Documentation home](../README.md)

# Guardrails, evaluations and a token permission ceiling

Three gates an agent can be put behind: guardrails on its texts, evaluations on its answers and a ceiling on what a personal access token lets a run do.

## What it shows

- `IGuardrailEvaluator` on input, output, tool calls and outside content, and a run that stops before the model reads a refused message.
- `EvalRunner` with a driver over the runtime and a fake judge: the current prompt passes, a vaguer one fails.
- `PersonalAccessTokenService` and `AgentRunRequest.PermissionCeiling`: the same request runs two tools with a session and one with a read-only token.

## Architecture

```mermaid
flowchart LR
    G["GuardrailsScenario"] --> E["Guardrail evaluator (fake decision model and judge)"]
    V["EvalsScenario"] --> R["EvalRunner"] --> RT["In-memory runtime (scripted model)"]
    C["CeilingScenario"] --> T["Personal access token"] --> RT
```

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Core` | Guardrail, evaluation, identity and run contracts. |
| `Lari.AI.Runtime` | The runtime, guardrail layers, eval runner and token service. |
| `Lari.Samples.Common` (not a package) | Host composition, scripted model, sample users. |

## Prerequisites

The .NET SDK in `global.json`. No key, network or container.

## Run it

```powershell
dotnet run --project Lari/Lari.Samples.SafetyGates
```

The same command works in bash. `--json` prints the report as one JSON object.

## Expected output

The output is listed in the [project README](../../Lari/Lari.Samples.SafetyGates/README.md#expected-output-offline). The smoke tests assert what each step observed and that two runs print the same lines.

## Real mode

There is none: every model and provider is a fake.

## Extension points

Replace the fakes with the decision model and judge of a provider, keep policies and eval runs in a store, and drive evals through your runs API.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `ModuleNotEnabledException` | Call `EnableSampleModulesAsync` after building the provider. |

## Related documentation

[Example index](index.md), [sample template](sample-template.md), [governed tools](governed-tools.md).
