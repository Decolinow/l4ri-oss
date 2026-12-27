← [Runtime](index.md)

# Asking the user during a run (`ask_user_question`)

An agent calls `ask_user_question` when it needs a choice only the user can make. The run pauses in `WaitingForInput` and continues
with the answers as the result of the call.

It asks; it never authorizes. An answer never approves a tool call, grants a permission or replaces an
[approval statement](tool-approval-attestation.md).

## Offering the tool

The model gets the tool only when all of these hold:

- the agent lists `ask_user_question` in its tools (or an active skill grants it);
- the run says someone can answer: `AgentRunRequest.AllowsUserQuestions`, `false` by default. `POST api/lari/runs` sets it from
  `allowsUserQuestions` in the body;
- `Lari:UserQuestions:Enabled` is `true`;
- the run store records answers (`IRunStore.SupportsUserQuestions`; the in-memory, MongoDB and PostgreSQL stores do).

`RegisterLariCoreAgentToolsAsync` registers the tool. Like the other built-in tools it requires `lari.tools.execute`, so a host
without access profiles denies the call.

It is never offered to an external CLI agent or to the agents such an attempt delegates to, nor to the specialists of a
deterministic plan. Channels without an answer path (gRPC) and background work do not set the flag, so their runs cannot get
stuck. WhatsApp sets it only when [switched on](#on-whatsapp).

The default agent of `DefaultAgentOptions.CreateCore` lists the tool. For any other agent, add `ask_user_question` to its tools in agent
administration or in code.

## Arguments and result

```json
{ "questions": [ { "header": "Format", "question": "Which format should the video use?", "multiSelect": false,
  "options": [ { "label": "9:16 (Recommended)", "description": "Vertical." }, { "label": "16:9" } ] } ] }
```

One to four questions; `header` up to 16 characters and `question` up to 500, both required; two to four options with a `label` of
up to 60 characters, unique in its question, an optional `description` of up to 200 and an optional `preview` of up to 1000.
A `preview` is plain text, such as a sample or a layout: the screen shows it beside the options (below them on a narrow screen)
in a fixed-width font, never as markup. The screen adds an **Other** field, so an
option labelled `Other` is refused. Arguments that break a rule give an `invalid_arguments` result and the run does not pause. All
text is plain text.

The model reads:

```json
{ "status": "answered", "answers": [ { "header": "Format", "selected": ["9:16 (Recommended)"], "other": null } ] }
```

`status` is `answered`, `dismissed` or `expired`. The last two have no `answers`; they have a `message` that tells the model to
continue with a sensible default or to stop.

A run can ask `MaxPerRun` times, counted across its delegation tree. Past that the call returns an error with code `limited`.

## Events

| Event | Data |
| --- | --- |
| `UserQuestionAsked` | `toolCallId`, `questions` (`header`, `question`, `multiSelect`, `options` of `label`, `description` and `preview`), `expiresAt` |
| `UserQuestionAnswered` | `toolCallId`, `status`; never the answer text |

When the run resumes, `ToolCallStarted` and `ToolCallCompleted` follow for the same `toolCallId`; `result` of the latter is the JSON
text above, which is where a screen reads the chosen answers after a reload. Like any tool result, it is kept in the run history and
the conversation and reaches hooks. The events of a delegated specialist also appear on the root run's stream, with
`sourceRunId` set to the specialist's run.

The pause of a delegation is a `DelegationCompleted` with `status` `WaitingForInput` (or `WaitingForApproval`): the delegation
has not finished. When the specialist ends and the run takes its result, a second `DelegationCompleted` follows with the final
`status`. A run cancelled while it waits gets no second one.

## Answering

| Surface | Contract |
| --- | --- |
| `POST api/lari/runs/{runId}/questions/{toolCallId}/answer` | `{ "answers": [ { "selected": ["..."], "other": null } ] }`, one per question in order |
| `POST api/lari/runs/{runId}/questions/{toolCallId}/dismiss` | no body |
| Hub methods | `AnswerUserQuestion(runId, toolCallId, answers)`, `DismissUserQuestion(runId, toolCallId)` |

Each answer needs a selection or a non-empty `other` (up to 2000 characters); without `multiSelect`, exactly one of the two.
`selected` holds offered labels. The routes answer 200, 400 (`message` and `errors`), 404 and 409 (not pending: answered, expired
or ended). `runId` is the run that asked or its root run.

Only the user who owns the run may answer or dismiss. `lari.runs.manage_all` may cancel the run but not answer for someone else.
The response is recorded by compare-and-set, so the first one wins on any replica, and the run is resumed in the background.

## On WhatsApp

Off by default. `Modules:whatsapp:UserQuestionsEnabled` (or `WHATSAPP_USER_QUESTIONS_ENABLED`) set to `true` lets the router agent
ask the contact, given a run store that records answers. The other conditions of [Offering the tool](#offering-the-tool) still hold,
including `lari.tools.execute` for the run's user, which on this channel is the contact's number.

- The options are sent numbered, with each description and, in a fixed-width block, each preview.
- The contact answers with a number, several numbers for a multiple choice (`1, 3`), an option's label or free text. Several
  questions take one line each, in order.
- Only the next message of the same contact, in the same tenant and conversation session, answers.
- A message that does not answer (a number that is not offered, several numbers for a single choice, the wrong number of lines,
  media or a handoff command) cancels the question, and a message with text starts a run of its own. Free text is an answer.
- A question expires like any other. The run then continues, but nothing more is sent to the contact.

The closing lines are `UserQuestionChoiceHint`, `UserQuestionMultiChoiceHint` and `UserQuestionLinesHint` (Portuguese by default).

## Pause, resume and other ways out

- The pause keeps the tool round in the run's checkpoint, so calls made earlier in the round are not repeated and any replica can
  resume. A run without a session keeps its transcript there too.
- A round with a question and a call that needs approval pauses for one and then for the other, in call order.
- A run that delegated to a specialist who asks is itself `WaitingForInput` until the specialist finishes.
- Cancelling a waiting run ends it, with the specialist it waits for.
- A new message through `POST api/lari/runs` dismisses a question of that session that has no response yet: the waiting run ends
  `Cancelled` with `data.reason = question_superseded`, without another model call. The web chat relies on this: it sends the
  message and then reads the replaced run's events once. A client that dismisses first and then sends the
  message lets the dismissed run continue while the new one runs; each run's tool calls stay paired with their results, and a
  resumed run does not see what was said after it paused.
- A question nobody answers within `TimeoutMinutes` expires: a hosted service checks every minute, records `expired` and resumes
  the run. It also restarts a run whose response was recorded but never resumed.

## Configuration

| Key | Default | Meaning |
| --- | --- | --- |
| `Lari:UserQuestions:Enabled` | `true` | Offers the tool at all |
| `Lari:UserQuestions:MaxPerRun` | `3` | Questions one request can ask |
| `Lari:UserQuestions:TimeoutMinutes` | `1440` | How long a question waits |

## Custom stores and runtimes

The new members of `IRunStore` (`SupportsUserQuestions`, `TryRecordUserQuestionResponseAsync`) and of `IAgentRuntime`
(`AnswerUserQuestionAsync`, `DismissUserQuestionAsync`, `ExpireUserQuestionAsync`, `SupersedeUserQuestionAsync`) have default
implementations, so existing ones compile and the tool is not offered. A store that supports questions must round-trip
`ToolCallCheckpoint.UserQuestion`, `AgentRun.AllowsUserQuestions` and the `WaitingForInput` state, and list waiting runs with
`ListByStateAsync` and `ListStaleByStateAsync`. A store decorator must forward them.
