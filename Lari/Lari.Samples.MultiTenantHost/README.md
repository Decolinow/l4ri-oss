# Lari.Samples.MultiTenantHost

An ASP.NET Core host that shows two tenants behaving differently on one host: bootstrap and tenant administration, module enablement, encrypted tenant secrets, storage preferences, tenant-scoped agents and runs, run ownership, budgets and rate limiting. It is composed like the reference host (`Lari/Lari.AI.Api/Program.cs`) from the generic web API, with in-memory stores, a deterministic scripted chat client registered as the module `sample-scripted`, and a second storage provider. The client that drives it is [Lari.Samples.MultiTenantHost.Client](../Lari.Samples.MultiTenantHost.Client/README.md); the full guide is [docs/examples/multi-tenant-host.md](../../docs/examples/multi-tenant-host.md).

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

`Lari.AI.Extensions.Web` (controllers, authentication, authorization, rate limiting, run hub), `Lari.AI.Runtime`, `Lari.AI.Core`, `Lari.AI.Data.Streaming` (durable run event history), `Lari.AI.Storage.Local`, and the shared `Lari.Samples.Common` (`AddLariSampleHost`, `ScriptedChatClient`).

## Prerequisites

The .NET SDK in `global.json`. The host refuses to start without `LARI_ENCRYPTION_KEY` set to a secret of at least 32 characters (there is no default). The client generates a throwaway key when it hosts the sample itself.

## Run it

Normally you run the client, which starts this host in the same process. To run the host on its own, set a key for that terminal only and start it on a loopback address:

Windows PowerShell:

```powershell
$env:LARI_ENCRYPTION_KEY = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
dotnet run --project Lari/Lari.Samples.MultiTenantHost --urls http://127.0.0.1:5088
```

Linux/macOS (bash):

```bash
export LARI_ENCRYPTION_KEY="$(head -c 32 /dev/urandom | base64)"
dotnet run --project Lari/Lari.Samples.MultiTenantHost --urls http://127.0.0.1:5088
```

Then drive it with `dotnet run --project Lari/Lari.Samples.MultiTenantHost.Client -- --base-url http://127.0.0.1:5088`. Bootstrap runs once per host, so restart the host before driving it again.

## Expected output

See the [client README](../Lari.Samples.MultiTenantHost.Client/README.md#expected-output-offline).

## Real mode

None: nothing here calls a paid or external service, and `LARI_SAMPLE_MODE=real` runs the same offline scenario. The reference host keeps its state in MongoDB (`ConnectionStrings__Mongo`); this sample keeps the in-memory stores.

## How to extend

Replace the scripted client with a real provider module, add your own tools and modules to the composition, use durable stores, and add product routes next to the generic controllers.
