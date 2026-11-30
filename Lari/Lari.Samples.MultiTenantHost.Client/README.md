# Lari.Samples.MultiTenantHost.Client

A console that drives [Lari.Samples.MultiTenantHost](../Lari.Samples.MultiTenantHost/README.md) over HTTP through seven steps and prints a table of requests and statuses. By default it starts the host in the same process on a loopback port chosen at start-up; with `--base-url` it drives a host that is already running. The full guide is [docs/examples/multi-tenant-host.md](../../docs/examples/multi-tenant-host.md).

## Architecture

```mermaid
flowchart LR
    CL["Client script (this project)"] -->|"Bearer tenant-red / tenant-blue"| H["Lari.Samples.MultiTenantHost (loopback)"]
    H --> MOD["Module enablement per tenant"]
    H --> SEC["Tenant secrets (encrypted)"]
    H --> STO["Storage preference per tenant"]
    H --> RUNS["Runs, sessions, agents scoped by tenant"]
    H --> BUD["Budgets per tenant"]
```

## Packages used

The sample host (see its README), `Lari.AI.Core` (event types) and `Lari.Samples.Common` (`SampleConsole`).

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else: the key of the in-process host is random per run and never printed.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.MultiTenantHost.Client
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.MultiTenantHost.Client
```

Options: `--base-url <url>` drives a host you started yourself (a fresh one: bootstrap runs once), `--json` prints the requests as one JSON object. The run takes a few seconds.

## Expected output (offline)

```text
LARI sample: Multi-tenant host and administration
Mode: offline

== Step 1: Bootstrap two tenants
Request                Actor         Call                         Status
---------------------  ------------  ---------------------------  ------
bootstrap-intruder     anonymous     POST /api/auth/bootstrap     403
bootstrap-red          anonymous     POST /api/auth/bootstrap     201
bootstrap-red-again    anonymous     POST /api/auth/bootstrap     409
bootstrap-blue         anonymous     POST /api/auth/bootstrap     403
login-red-admin        red-admin     POST /api/auth/login         200
create-blue            red-admin     POST /api/admin/tenants      201
multi-tenant-mode      red-admin     PUT /api/admin/tenants/mode  200
login-creator-in-blue  blue-admin    POST /api/auth/login         200
blue-register-admin    blue-admin    POST /api/auth/profiles      200
login-blue-admin       blue-admin    POST /api/auth/login         200
red-register-member-1  red-admin     POST /api/auth/profiles      200
red-register-member-2  red-admin     POST /api/auth/profiles      200
login-red-member-1     red-member-1  POST /api/auth/login         200
login-red-member-2     red-member-2  POST /api/auth/login         200
red-profiles           red-admin     GET /api/auth/profiles       200
blue-profiles          blue-admin    GET /api/auth/profiles       200

== Step 2: Module enablement is per tenant
Request                    Actor       Call                                    Status
-------------------------  ----------  --------------------------------------  ------
red-enable-scripted        red-admin   PUT /api/admin/modules/sample-scripted  200
red-enable-documents       red-admin   PUT /api/admin/modules/documents        200
red-enable-storage-local   red-admin   PUT /api/admin/modules/storage-local    200
red-create-agent           red-admin   POST /api/admin/agents                  201
blue-create-agent-refused  blue-admin  POST /api/admin/agents                  400
blue-storage-gated         blue-admin  GET /sample/storage/social-media        403
red-modules-enabled        red-admin   GET /api/modules/enabled                200
blue-modules-enabled       blue-admin  GET /api/modules/enabled                200

== Step 3: Secrets are encrypted at rest and never echoed
Request             Actor       Call                                                      Status
------------------  ----------  --------------------------------------------------------  ------
red-set-secret      red-admin   POST /api/admin/secrets                                   204
red-list-secrets    red-admin   GET /api/admin/secrets                                    200
red-set-parameter   red-admin   PUT /api/admin/modules/sample-scripted/parameters/ApiKey  204
red-get-parameters  red-admin   GET /api/admin/modules/sample-scripted/parameters         200
blue-list-secrets   blue-admin  GET /api/admin/secrets                                    200
The parameter value is returned as ****.

== Step 4: Storage preferences change the resolved provider for one tenant
Request                    Actor       Call                                             Status
-------------------------  ----------  -----------------------------------------------  ------
blue-enable-storage-local  blue-admin  PUT /api/admin/modules/storage-local             200
red-enable-storage-memory  red-admin   PUT /api/admin/modules/storage-memory-sample     200
red-storage-before         red-admin   GET /sample/storage/social-media                 200
red-set-preference         red-admin   PUT /api/admin/storage/preferences/social-media  200
red-storage-after          red-admin   GET /sample/storage/social-media                 200
blue-storage               blue-admin  GET /sample/storage/social-media                 200
blue-preference            blue-admin  GET /api/admin/storage/preferences/social-media  404
Resolved for social-media: red before storage-local, red after storage-memory-sample, blue storage-local.

== Step 5: Agents, sessions and runs are scoped by tenant and by owner
Request                    Actor         Call                            Status
-------------------------  ------------  ------------------------------  ------
member1-run                red-member-1  POST /api/lari/runs             200
admin-run                  red-admin     POST /api/lari/runs             200
blue-reads-red-run         blue-admin    GET /api/lari/runs/{id}/events  404
blue-list-agents           blue-admin    GET /api/lari/agents            200
blue-list-runs             blue-admin    GET /api/lari/runs              200
blue-list-sessions         blue-admin    GET /api/lari/sessions          200
member2-reads-member1-run  red-member-2  GET /api/lari/runs/{id}/events  404
admin-reads-member1-run    red-admin     GET /api/lari/runs/{id}/events  200

== Step 6: A budget stops one tenant only
Request               Actor       Call                                    Status
--------------------  ----------  --------------------------------------  ------
blue-enable-scripted  blue-admin  PUT /api/admin/modules/sample-scripted  200
blue-create-agent     blue-admin  POST /api/admin/agents                  201
red-budget            red-admin   POST /api/admin/budgets                 201
blue-run              blue-admin  POST /api/lari/runs                     200
red-budget-progress   red-admin   GET /api/admin/budgets/progress         200
Red's runs completed until the budget ran out (yes), then BudgetExceeded. Blue's run: RunCompleted.

== Step 7: Rate limiting answers 429 on a burst
Red's burst of invalid run requests: 400, then 429 (Retry-After present: True).
Blue's request right after the burst: 400.
```

The number of requests before the first `429` and the number of runs before the budget is exhausted depend on timing and are not printed. Identifiers, tokens and the generated passwords are never printed.

## Real mode

None: nothing here calls a paid or external service, and `LARI_SAMPLE_MODE=real` runs the same offline scenario (see the host README).

## How to extend

Add steps to `MultiTenantScenario` (each request is one `Actor.SendAsync` call with a label), or point `--base-url` at your own host to check its tenant isolation with the same script, after giving it the `sample-scripted` module and the `/sample/storage/{usage}` route or removing those steps.
