← [Examples](index.md) · [Documentation home](../README.md)

# Multi-tenant host and administration

`Lari.Samples.MultiTenantHost` and its client `Lari.Samples.MultiTenantHost.Client` show two tenants, `tenant-red` and `tenant-blue`, behaving differently on one host: who may bootstrap, which modules each tenant has enabled, where secrets and files go, what each tenant can read, what a budget stops and what the rate limiter throttles. It is for a reader who builds a hosted product on the generic web API and wants to see tenant isolation work, and where its edges are, without reading several guides.

## What it shows

- **Bootstrap and tenant administration.** An allowlist restricts first-administrator creation, the first tenant is bootstrapped once, a second tenant is created through the tenant catalog and gets its own administrator ([Administration](../administration/index.md)).
- **Module enablement per tenant.** A module enabled for one tenant is refused for the other ([Modules](../modules/index.md)).
- **Secrets.** A tenant secret is encrypted at rest and never returned; a secret module parameter is masked as `****`.
- **Storage preferences.** One tenant prefers a second storage provider for the `social-media` usage; the other keeps the host default ([Storage: admin and preferences](../storage/admin-and-preferences.md)).
- **Isolation of agents, sessions and runs**, and **run ownership** inside a tenant (a member cannot read another member's run, an administrator can).
- **Budgets** that stop one tenant's runs only, and the `lari-runs` **rate limit** that answers `429` with `Retry-After`.

## Architecture

```mermaid
flowchart LR
    CL["Client script"] -->|"Bearer tenant-red"| H["Sample host"]
    CL -->|"Bearer tenant-blue"| H
    H --> MOD["Module enablement per tenant"]
    H --> SEC["Tenant secrets (encrypted)"]
    H --> STO["Storage preference per tenant"]
    H --> RUNS["Runs, sessions, agents scoped by tenant"]
    H --> BUD["Budgets per tenant"]
```

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Extensions.Web` | The generic controllers, bearer authentication, authorization policies, rate limiting, the run hub and the module-gate exception handler. |
| `Lari.AI.Runtime`, `Lari.AI.Core` | The in-memory agent runtime and stores, budgets, secrets. |
| `Lari.AI.Data.Streaming` | `AddLariPersistentRunEventHistoryStreaming`, which fills the durable event history the events route reads. |
| `Lari.AI.Storage.Local` | The default storage provider. |
| `Lari.Samples.Common` (not a package) | `AddLariSampleHost`, `ScriptedChatClient`, `SampleConsole`. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.MultiTenantHost.Client
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.MultiTenantHost.Client
```

The client starts the host in its own process on a loopback port chosen at start-up, with a random encryption key. To run the host separately, see the [host README](../../Lari/Lari.Samples.MultiTenantHost/README.md#run-it) and pass `--base-url` to the client.

## Expected output

The full output, a table of requests and statuses per step, is in the [client README](../../Lari/Lari.Samples.MultiTenantHost.Client/README.md#expected-output-offline). The smoke test asserts, among others:

```text
bootstrap-intruder     anonymous     POST /api/auth/bootstrap     403
bootstrap-red          anonymous     POST /api/auth/bootstrap     201
bootstrap-red-again    anonymous     POST /api/auth/bootstrap     409
blue-storage-gated         blue-admin  GET /sample/storage/social-media        403
Resolved for social-media: red before storage-local, red after storage-memory-sample, blue storage-local.
Red's runs completed until the budget ran out (yes), then BudgetExceeded. Blue's run: RunCompleted.
```

## How the offline run is built

- **Host.** The same composition as the reference host: `AddLariWebApi`, `AddLariWeb`, `AddLariCoreAuthentication`, `AddLariCoreAuthorization`, `AddLariCoreRateLimiting`, the in-memory stores through `AddLariSampleHost`, `AddLariStorageLocal`, then `UseLariWebApi` and `InitializeLariCoreHostAsync`. A scripted chat client is registered as the module `sample-scripted` (with one secret parameter) and a second storage provider as the module `storage-memory-sample`. One diagnostic route, `GET /sample/storage/{usage}`, reports which provider the caller's tenant resolves.
- **Encryption key.** The host reads `LARI_ENCRYPTION_KEY` from its configuration and fails at start-up when it is missing or shorter than 32 characters. It registers its own `ISecretEncryptionService` from that configuration before `AddLariSampleHost`, which would otherwise generate a throwaway key.
- **Client.** `MultiTenantScenario` sends every request through an `Actor` (a name and an `HttpClient` with a bearer token) and records it. The smoke tests host the sample with `WebApplicationFactory` and run the same scenario in memory.

## Notes and library findings

- **Only the first tenant can be bootstrapped.** `POST /api/auth/bootstrap` answers `403` for a tenant outside `Authentication:TenantBootstrapAllowlist` (the intruder and, here, `tenant-blue`), and the controller answers `409` ("The first tenant is ...") for a repeat bootstrap of the first tenant and for any other tenant once the first exists (the repeat is exercised; the second case is answered by the allowlist first in this run). The second tenant is therefore created by the first administrator through `POST /api/admin/tenants` (which provisions the creator there), the sample switches the tenant mode to `MultiTenant`, and the second tenant's own administrator is registered through `POST /api/auth/profiles` while signed in to it. The sample sets the allowlist to `tenant-red` unless the host is configured otherwise. The creator keeps access to both tenants, so one identity can appear in both profile lists; the users that exist in one tenant only are what the isolation check compares.
- **The module gate has two faces.** Creating an agent that names a disabled chat client module answers `400` with "This provider is not enabled for your tenant."; a service that resolves a gated module (here the storage resolver) throws `ModuleNotEnabledException`, which the host maps to `403`. The sample shows both for `tenant-blue`.
- **The storage resolver never falls back silently.** The tenant without a preference resolves the host default `storage-local`, and only if that module is enabled for the tenant; before it is, the resolution is the `403`.
- **The events route needs the durable history.** Runs complete without it, but `GET /api/lari/runs/{id}/events` stays empty until `AddLariPersistentRunEventHistoryStreaming` (package `Lari.AI.Data.Streaming`) feeds the event store. `AddLariSampleHost` does not register it, because it has no web layer.
- **A token budget needs a total or per-conversation limit.** `limit` alone is refused with `400`; the sample sets `maxTokensTotal`.
- **The run rate limit is per tenant and user.** `lari-runs` partitions by tenant and user, so a burst by one administrator does not slow the other tenant. How many requests pass before the `429` depends on the requests already made in the same minute, so the output does not print it.
- **Out of scope.** The frontend, OAuth sign-in, durable stores and product routes.

## Real mode

None. Nothing in this example calls a paid or external service, and `LARI_SAMPLE_MODE=real` runs the same offline scenario. The reference host keeps its state in MongoDB through `ConnectionStrings__Mongo`; this sample does not wire it.

## Extension points

- Register your own module descriptors and tools next to `sample-scripted`.
- Replace the in-memory stores with durable ones (see [Persistence](../persistence/index.md)).
- Add steps to `MultiTenantScenario`, or point `--base-url` at your own host to check its isolation.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| The host fails at start-up naming `LARI_ENCRYPTION_KEY` | Set a secret of at least 32 characters for that terminal only. |
| `409` on the first bootstrap against a running host | Bootstrap runs once; restart the host (the stores are in memory). |
| `/events` returns `[]` for a completed run | Register `AddLariPersistentRunEventHistoryStreaming`. |
| `400` creating a token budget | Set `maxTokensTotal` (or a per-conversation limit). |

## Related documentation

[Administration](../administration/index.md), [Modules](../modules/index.md), [Host API](../web/host-api.md), [Storage: admin and preferences](../storage/admin-and-preferences.md), [Billing and pricing](../core/billing-and-pricing.md), [sample template](sample-template.md).
