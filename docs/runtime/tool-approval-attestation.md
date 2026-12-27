# Tool approval attestation

Some tool calls need more than a yes or no: the person must state something before the call may run, for example that they hold the
rights to a picture. Those statements must come from a person. They are never tool arguments, so the model cannot fill them in.

## Declaring a requirement

`ToolDescriptor.ApprovalRequirement` is optional. When it is set, the tool always needs approval, whatever its risk or
`RequiresApproval` flag say.

| Member | Meaning |
| --- | --- |
| `Title` | Short heading shown above the fields. |
| `Notice` | Optional text the person must see before deciding, such as a labelling warning. |
| `TermsVersion` | Optional version of the terms, chosen by the tool's author. |
| `Fields` | The statements to collect, at least one. |

A field has a `Name`, a `Label`, a `Type` and a `Required` flag. A `Boolean` field is a checkbox; when required it must be `true`.
A `Choice` field is one value out of its `Options` (each a `Value` and a `Label`); when required one must be picked.

`TermsHash` is a SHA-256 of the title, notice, version and fields. It changes whenever what the person reads changes.

## Deciding

Values are strings keyed by field name; a boolean is `"true"` or `"false"`.

- HTTP: `POST api/lari/runs/{runId}/approvals/{toolCallId}/approve` takes an optional body `{ "values": { ... } }`.
- Hub: `ApproveToolWithValues(runId, toolCallId, values)`. `ApproveTool(runId, toolCallId)` is unchanged.
- Runtime: `IAgentRuntime.ApproveToolAsync` has an overload that takes the values.

The approval is refused, and nothing is recorded or run, when a required value is missing or invalid, when a name is not one of the
declared fields, when values are sent for a tool that declares none, or when the terms changed after the run paused. HTTP answers
`400` with `code: "approval_attestation_required"` and an `errors` list. Rejecting a call never needs values.

The approval request event and the approvals inbox carry `approvalRequirement`, so a client can render the fields and keep Approve
disabled until the required ones are filled.

## What the tool receives

`ToolInvocationContext.ApprovalMetadata` holds the accepted values plus `termsHash` and, when set, `termsVersion`. `ApprovedBy` is
the person who decided. A tool that requires the statement to come from the requester compares `ApprovedBy` with `UserId`.

## Fail-closed rule

The tool call pipeline checks the values again right before the call runs. A path that records a yes without them, such as a CLI
agent approval, ends with the call refused.

A tool with a requirement cannot use background execution: registering it that way is an error. CLI agents cannot collect values.

## Custom stores

The decision, the approver and the values are recorded by `IRunStore.TryRecordToolCallDecisionAsync`. The built-in stores write
them in one compare-and-set. Its default implementation, which a custom store gets without changes, records the decision first and
the approver and values second: a run resumed between the two does not run a call that needs statements. A durable store should
override it, and a store decorator must forward it.

## Declaring it on a reflected tool

An attribute cannot hold the requirement, so `[LariTool]` names a type with a parameterless constructor that implements
`IApprovalRequirementSource`: `[LariTool("animate", ApprovalRequirement = typeof(AnimateTerms))]`.
