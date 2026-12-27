# Code execution and programmatic tool calling

An agent can be allowed to run code in a container on Anthropic's servers. The model writes the code; the code can call the
agent's read-only tools, filter and add up their results, and only its printed output returns to the model. Use it for work with
many lookups or real arithmetic (statements, due dates, campaign numbers). It does not pay off for one small lookup.

## Data leaves your installation

With the setting on, **everything the code reads goes to Anthropic's container**, including the results of the tool calls made
from code and anything the code writes to disk there. Anthropic keeps container data for up to 30 days; the feature is not
eligible for zero data retention or HIPAA. Do not enable it for an agent whose tools return data that may not leave your
installation.

## Turning it on

It is off by default. Code runs when two switches are both on:

1. the installation: `AnthropicOptions.CodeExecution` (module parameter `CodeExecution` of the Anthropic provider);
2. the agent: `AllowCodeExecution`.

A third switch, on each tool, only says whether the code may call it: `ToolDescriptor.AllowCodeCalls`
(`[LariTool(..., AllowCodeCalls = true)]`). With no tool released, the model can still run code, for example for arithmetic
on what is already in the conversation; to keep code off, turn off the agent or the installation switch.

```csharp
agent = agent with { AllowCodeExecution = true, VersionId = AgentVersionId.Create() };
```

The agent editor has the switch under Model settings, with a warning that data leaves the installation. In the admin API, `allowCodeExecution` on `POST` and `PUT api/admin/agents` (`null` keeps the stored value on update).

It needs the direct Anthropic provider with the default base URL (not a gateway) and a model that supports programmatic calling
(Claude Opus 4.5 and newer, Sonnet 4.6 and newer, Haiku 5.5, Fable and Mythos). Otherwise the setting is ignored. A batch run does
not use it.

## Which tools the code can call

A tool is callable from code only when it is released with `AllowCodeCalls`, is not `Strict`, is `ReadOnly`, needs no approval, costs nothing outside the model, runs inline and has
no `$ref` in its input schema. `read_skill`, the question to the user, delegation and tools offered later by a skill are not.
The model can still call every tool directly.

A call from code is an ordinary tool call of the run: the same permission checks, approval rules, guardrails, events, result
size limits and `MaxToolCalls`. The provider's restriction on callers is guidance to the model, not a security boundary: the
runtime reads the caller of each call and refuses one made from code to a tool that is not released.

## Limits

- The code waits about 4 minutes for a tool result. A call that a permission rule holds for approval will have timed out inside
  the code by the time it is approved; the model then usually tries again.
- The record that lets a code run continue is stored with the assistant message. A host without a message store and without a
  paused transcript continues with plain tool calls instead.
- Anthropic bills container time apart from tokens (at least 5 minutes, then an hourly price after the free hours of the month)
  and reports no amount per call. `CodeExecutionContainerCostUsd` of the Anthropic provider (default `0`) adds your estimate to the
  call that starts a container and runs code, so it is in the run's cost, its cost limit, budgets and the ledger. The
  ledger row keeps the amount (`ServerToolCost`), so repricing adds it to the new token price.

## Example

`Lari.Samples.CodeExecution` runs an agent whose code calls a read-only tool, offline, against a scripted copy of the API:

```sh
dotnet run --project Lari/Lari.Samples.CodeExecution
```
