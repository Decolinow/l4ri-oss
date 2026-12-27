← [Runtime](index.md)

# Work plans

A work plan splits a long piece of work into tasks with dependencies, an assignee and done criteria that someone other than the
assignee checks. This page describes the contracts in `Lari.AI.Core.Plans` and what runs them.

```csharp
services.AddLariPlanInMemoryStores(); // IWorkPlanStore and IPlanSettingsStore, lost on restart
services.AddLariPlanMongoStores();    // durable, with AddLariMongoPersistence
services.AddLariPlanPostgresStores(); // durable, with AddLariPostgresPersistence
```

## Cost

Planning, checking and replanning call `claude-opus-5-5` by default, at high effort, and every task run is billed on top. A plan can
cost many times one agent run: each rubric check and the final check are extra calls, and each revision repeats work. Keep
`MaxPlanCostUsd` (default 20) near what the task is worth, set `VerifierModel` (by default each agent's own model reviews) only after measuring it, and use one agent
run for work that fits in one context.

## Permissions and approval

- `lari.plans.read` reads plans, `lari.plans.manage` creates, edits, pauses and cancels them, `lari.plans.approve` approves them and
  `lari.plans.settings` changes the tenant's limits.
- The owner of a plan approves it with `lari.plans.approve`. Another user's plan also needs `lari.runs.manage_all`. Both are
  governance permissions: the Administrator profile holds them, and a custom profile can grant them.
- A task run acts as the plan owner, limited by the permission ceiling of the key that created the plan and by the assignee agent.
- Approving a plan approves no tool call: a write inside a task still asks for approval.

## Failures

A stopped server, a provider error, a full context or a stalled task does not lose the plan: it is stored state, and the run is
continued or tried again (table under [Scheduling](#scheduling)). A failed task is replanned, up to `MaxReplans`; after that, or
when a limit is reached, the plan pauses for a person. A check that cannot finish goes to a person and never marks a task done.

## Sample and benchmark

[`Lari.Samples.LongTask`](../../Lari/Lari.Samples.LongTask/README.md) plans, approves and finishes a job across a simulated restart,
offline. Its `PlanBenchmarkSuite` holds eight long tasks for the [evaluation engine](evaluation.md), to compare a plan with a single
agent under a cost ceiling. Its `bench` command runs that comparison on real models with a required, hard spend cap; see the
[sample](../../Lari/Lari.Samples.LongTask/README.md#benchmark).

## Model

- `WorkPlan`: goal, owner, `Limits`, approval, tasks, spend and status. Immutable; every change is stored with a compare-and-set
  on `Version`.
- `PlanTask`: instructions, `DependsOn`, assignee (an agent, `Self` = the agent that asked, or a person), `DoneWhen`
  (`rubric`, read-only `tool_check`, `artifact`, `human`), attempts, outputs, notes and executed writes.
- `PlanEvent`: the append-only journal, numbered per plan.

Status moves go through methods that throw `PlanRuleException` for an illegal one; `PlanTransitions` holds both tables.

| Plan | Next |
| --- | --- |
| `Drafting`, `Draft` | `AwaitingApproval` or `Running` (`Submit`) |
| `AwaitingApproval` | `Running` (`Approve`, with the version that was reviewed) or `Draft` |
| `Running` | `Paused`, `Verifying`, `AwaitingApproval` |
| `Verifying` | `Completed`, or `Running` after a replan |
| any unfinished | `Failed`, `Cancelled` |

A task goes `Pending` → `Ready` → `Running` → `Verifying` → `Done`. Only a verdict or a person marks it done. A provider error, a
lost worker (`Defer`) or an immediate pause (`Interrupt`) keeps the attempt open; a revision uses a new attempt.

`PlanValidator` refuses a plan with no task, a cycle, an unknown dependency, a task without a done criterion, an assignee the
owner may not use, a write tool in a tool check, too many tasks, splits deeper than two levels or an estimate above the cost
limit. `PlanEditor` applies changes (add, edit, split, reassign, skip, dependencies, limits) to tasks that have not started or
have failed, all or nothing.

## Limits

`PlanLimits` holds the defaults; `PlanOptions.Ceiling` is the installation's maximum and `PlanSettings` the tenant's values.

| Limit | Default | Range |
| --- | --- | --- |
| `MaxPlanCostUsd` | 20 | 1 to 200 |
| `MaxPlanDuration` | 24 h | 10 min to 7 days |
| `MaxTasks` | 30 | 1 to 100 |
| `MaxParallelTasks` | 3 | 1 to 10 |
| `MaxAttemptsPerTask` | 3 | 1 to 5 |
| `MaxContinuationsPerAttempt` | 2 | 0 to 5 |
| `MaxInfraRetries` | 5 | 0 to 10 |
| `MaxReplans` | 3 | 0 to 10 |
| `TaskStallTimeout` | 30 min | 5 min to 6 h |
| `QuestionTimeout` | 24 h | 1 h to 7 days |
| `PlannerModel` | `claude-opus-5-5` | |
| `VerifierModel` | the assignee agent's model | |
| `AdvisorModel` | none (off) | see [Advisor](#advisor) |
| `AdvisorMaxUsesPerTask` | 3 | 1 to 10 |
| `AutoApproveUnderUsd` | 2 | 0 to 50 |

The approval mode is `WhenRisky` by default: it asks only for write tools, a human assignee or an estimate above
`AutoApproveUnderUsd`. `Always` asks for every plan; `Never` asks for nothing.

## Advisor

Off by default. With `AdvisorModel` set (tenant limits only: a new request or `set_limits` on a plan may turn it off, or choose
the tenant's own advisor, which asks for approval again), an assignee may consult
that stronger model in the middle of a turn through Anthropic's
[advisor tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/advisor-tool) (beta `advisor-tool-2026-03-01`).

- Only the first-party Anthropic API and a pair in the tool's compatibility table get it. Any other provider, gateway, model pair
  or batch call runs as before. Saving refuses a model that can advise nothing, and `set_limits` one that cannot advise the model
  of an unfinished task.
- `AdvisorMaxUsesPerTask` counts the consultations of all runs of a task, continued and resumed ones included. A run gets what
  is left and keeps that cap over all its model calls. While an earlier run of the task has not ended (waiting, or lost and not
  yet recovered), a new one gets no advisor. Once used up, later runs start fresh from the briefing.
- Money limits come first: an advisor without a USD price is not offered, one consultation answers with at most 2048 tokens,
  a call is offered only as many as the run's remaining cost ceiling can pay, and cost and token budgets hold them before the
  call. A budget without room for all of them gets fewer, down to none; it does not refuse a call that fits without the advisor.
  The estimate uses the prompt size before the call, so text the call itself generates before consulting is not in it.
- Each call's consultations have a usage ledger row of their own (the advisor model, its tokens and its price), so they count
  against cost and token budgets and the conversation limit, and repricing reprices them. An agent's task budget counts their
  output tokens.
- The advisor reads the whole transcript of the run. Delegated child runs do not get it.

## Planning, checking and replanning

```csharp
services.AddLariPlanPlanning(); // IPlanPlanner, IPlanTaskVerifier and IPlanReplanner
```

It needs the plan stores, the agent runtime and a chat client. The model is `PlannerModel` (default `claude-opus-5-5`, high
effort) and is billed per call; its cost is added to the plan and recorded in the usage ledger.

- **Planner.** Gets the goal, the agents the owner may use (with the highest risk of their tools), the read-only tools and the
  limits, and answers with structured output. A plan that does not validate is sent back with the problems, at most
  `MaxCorrections` (2) times; after that it stays a `Draft` with `Problems`. A valid one waits for approval or starts, by the
  approval mode. An agent that delegates, runs on an external backend or has a tool that is not read-only counts as writing.
- **Reviewer.** A rubric is scored by the `IOutcomeEvaluator` in a separate context, on the model named by the check, else
  `VerifierModel`, else the assignee agent's own model (for the whole plan, that of the last task an agent did), else
  `PlannerModel`. It gets the task and the
  delivered output, never the reasoning of the assignee. A tool check runs a read-only tool without approval, as the plan owner,
  through the tool pipeline; a write tool gives `Failed`. Artifacts are counted. A human criterion gives `NeedsHuman` until a
  decision is stored. A reviewer or tool that fails twice also gives `NeedsHuman`. The report of the assignee alone never
  satisfies a check.
- **Replanner.** Returns operations that change only unfinished tasks, already checked with `PlanEditor`; the caller applies
  them. It asks for a new approval when the estimate grows above the approved one, a new assignee can write or more than 30% of
  the tasks change. It returns no operation when `MaxReplans` or the budget is used up.
- `PlanFinalReport.Build` writes the report of a finished plan without a model call.

## Model tools

`await provider.RegisterLariPlanToolsAsync()` adds them to the tool registry; `plan_start` only when an `IPlanPlanner` is
registered. Each call is scoped by its run: a run listed in an attempt of a task reaches that task only; another run reaches a
plan only as its planner or as the agent that asked for it; the plan always belongs to the run's user.

| Tool | For | Arguments | Permissions besides `lari.tools.execute` |
| --- | --- | --- | --- |
| `plan_start` | agent with `AllowPlans` | `goal`, `title?`, `limits?` (only lower) | `lari.plans.manage` |
| `plan_list_agents` | planner | none | `lari.plans.manage` |
| `plan_create` | planner | `title`, `goal`, `tasks[]`, `outcome?` | `lari.plans.manage` |
| `plan_update` | planner | `planId`, `expectedVersion`, `reason`, `ops[]` | `lari.plans.manage` |
| `plan_read` | planner, requester, assignee | `planId?`, `taskId?` | `lari.plans.read` |
| `task_report` | assignee | `summary`, `artifacts?`, `notes?` | none |
| `task_note` | assignee | `text` | none |

The full argument schema of each tool is generated from its method and travels with its descriptor.

- `AgentDefinition.AllowPlans` (default `false`) puts `plan_start` in the agent's tools and takes it out when off. It grants
  nothing: the caller still needs the permissions, and the plan its approval. The other tools are listed on the agent that uses them.
- A run that works on a task is offered `plan_read`, `task_report` and `task_note`, whatever its agent lists (not on external
  CLI backends).
- `plan_start` is a write tool; no plan tool approves a plan or a tool call.
- `plan_create` stores only a valid plan; an invalid one gets the problems per task.
- `plan_update` changes only tasks that have not started or have failed. After submission it counts as a replan (`MaxReplans`,
  then the plan pauses), and it goes back to approval when the estimate exceeds the approved one, an assignee that can write is
  added, or more than 30% of the tasks change (never under the `Never` mode).
- `plan_read` answers at most 6000 characters and says what it cut.
- Errors are JSON with a stable `error`: `not_found`, `no_plan_task`, `stale_run`, `version_conflict`, `invalid_input`,
  `invalid_plan`, `invalid_change`, `invalid_limits`, `replans_exhausted`, `plans_not_allowed`, or a `PlanRuleException` code.

## Ports

| Port | Role |
| --- | --- |
| `IWorkPlanStore` | Plans, journal, the task of a run, scheduler lease, retention and user erasure |
| `IPlanSettingsStore` | Tenant limits and approval mode |
| `IPlanPlanner` | Creates a plan from a goal |
| `IPlanTaskVerifier` | Checks a task and the whole plan |
| `IPlanReplanner` | Proposes `PlanOperation`s after a failure |
| `IPlanUpdateNotifier` | Told after a plan is stored |

The scheduler lease is separate from `Version`, so a heartbeat never conflicts with a person's edit. A run is tied to its task by
the run ids of the attempts (`FindByRunAsync`): store the run id on the plan before the run starts.

Permissions: `lari.plans.read`, `lari.plans.manage`, `lari.plans.approve`, `lari.plans.settings`.

A store adapter proves itself with `WorkPlanStoreContractTests` and `PlanSettingsStoreContractTests` in `Lari.AI.ContractTests`.

## Durable stores

| | MongoDB | PostgreSQL |
| --- | --- | --- |
| Plans | `work_plans` | `lari_work_plans` |
| Journal | `work_plan_events` | `lari_work_plan_events` |
| Settings | `plan_settings` | `lari_plan_settings` |
| Schema | indexes created at host startup | tables and indexes created on first use (`IF NOT EXISTS`, safe on an existing database) |

Both keep the plan as JSON beside the fields they filter on, so a new field in the plan records needs no schema change.

Run history retention removes finished plans with their journal after the tenant's retention. `IDataSubjectEraser` cancels the
user's unfinished plans and replaces the user id in every plan of the tenant; the notes of the user's plans are removed.

## Hosting

`Lari.AI.Api` registers the stores of its persistence (in memory without one), planning, scheduling and `AddLariPlanHubEvents()`;
`InitializeLariCoreHostAsync` adds the plan tools when a plan store is registered. `PlanOptions` as a singleton sets the
installation's defaults and ceiling.

## Scheduling

```csharp
services.AddLariPlanScheduling(); // hosted; needs a plan store and the agent runtime
```

The scheduler takes a lease on each plan it advances, so any node can go on from the stored plan. In each sweep it:

- reads the runs of running tasks and applies the limits;
- checks reported tasks with the registered `IPlanTaskVerifier`. Without one, only a person completes a task;
- asks the registered `IPlanReplanner` about failed tasks. Without one, the plan pauses for a person;
- starts ready tasks, up to `MaxParallelTasks`, one at a time per `ExclusiveResource` in a tenant. Tasks of a person wait for them.

The run id is stored before the run starts. A run gets a briefing (goal, task, done criteria, results of the dependencies, check
feedback, notes, writes already made), the plan's permission ceiling and the cost left for the task. A later run of the task
continues the earlier transcript while it stays under 70% of `ContextWindowTokens`.

| Run | Task |
| --- | --- |
| Completed | Checked |
| Stopped at a limit | Continued in the same attempt, up to `MaxContinuationsPerAttempt`; then checked |
| Retryable error or lost worker | Same attempt again after a growing wait, up to `MaxInfraRetries` |
| No event for `TaskStallTimeout` | Cancelled and run again, counted as a retry |
| Question open for `QuestionTimeout` | Failed, so it is replanned |
| Other error | The attempt is used |
| Cancelled by a person | Failed |
| Tenant budget exceeded | Plan paused, attempt kept |

A person can redo a task from a step of its last run (`fromSequence`): the new run keeps the transcript up to that step and
gets the whole briefing again. When that transcript is too long to continue, the task starts over.

`PlanSchedulingOptions` sets the sweep interval, lease, retry waits, lost-run age and context window. Run traces carry the
`lari.plan.*` labels.

Limits of this version:

- A run the scheduler started holds its run lease and heartbeat, but not the orchestrator's write fencing.
- The cost of a run that another process executed comes from its usage events: a cost a tool reports without a model call is
  only counted by the process that ran it.
- Executed writes are read from the run event store and the agent's own tools; writes of skill tools are not listed.
