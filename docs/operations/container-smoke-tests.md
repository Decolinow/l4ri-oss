← [Operations](index.md) · [Documentation home](../README.md)

# Container smoke tests

These scripts build and run the community API and optional community web host using Docker
and Docker Compose. They do not contact a Kubernetes cluster or publish an image.

## API image

From the repository root, run:

```bash
bash scripts/smoke-oss-api-container.sh
```

The script builds the API image from `Lari/Lari.AI.Api/Dockerfile`, assigns a
unique local Compose project and loopback port, waits for `/health/ready`, and
checks `/api/lari/status` (each waits up to 180 seconds for readiness, because the API waits for the healthy MongoDB, Qdrant and Neo4j services of the Compose file). It also fails when the
image contains an assembly that does not belong to the community distribution. It generates a temporary `LARI_ENCRYPTION_KEY` in a
restricted environment file and removes that file, its own Compose project, and
the image it built when it exits.

## API and web host

To exercise the frontend image and its runtime API URL with the API, run:

```bash
bash scripts/smoke-oss-web-compose.sh
```

This enables the `web` profile in `Lari/Lari.AI.Api/compose.yaml`. The script
checks API readiness/status, the frontend root, `/config.js`, and refresh of
`/admin/storage`. It also asserts that the frontend container is healthy on
container port 8080 and runs with a read-only root filesystem and all
capabilities dropped. It also verifies that the runtime config points to the API
port selected for this run. The script removes its own containers, network,
temporary files, and images on exit.

## MongoDB persistence

To check that the API's state survives a restart, run:

```bash
bash scripts/smoke-oss-persistence.sh
```

The script starts the API and MongoDB of `Lari/Lari.AI.Api/compose.yaml` with `compose.no-rag-stores.yaml` under a temporary project (which proves that overlay keeps MongoDB) and waits until both are healthy. It asserts that the MongoDB container publishes no port, drops all capabilities, has a read-only root filesystem and sits only on the internal `stores` network. It creates a synthetic administrator, sets a module parameter, saves a secret, creates an agent and a chat session, and checks that `GET /api/admin/modules/persistence` reports `mongodb` (durable, `ConnectionStrings:Mongo`), that the `mongodb` module is a core Persistence module and that no `redis` module is listed, and that the MongoDB password is not echoed. It also checks the MongoDB hardening: a client without TLS, or one that does not trust the CA, is refused; the API's connections (found through `$currentOp` by their `appName`) are authenticated as `lari_app` on `lari` and never as root, and the root password is not in the API container's environment; `lari_app` can use its database but cannot drop or write another database, create users, read `admin.system.users`, drop users or see other databases; a second run of `mongo-init` succeeds and updates the users; and `lari_backup` can read the application database. It then restarts the API container, and then stops and starts both containers, and after each checks that the administrator can sign in, the earlier access token still works, and the module parameter, secret, agent and session are still there. After the restarts the System status must report MongoDB and Redis `healthy` again (a poll of up to 60 seconds). A second temporary project with `compose.no-persistence.yaml` must start the API alone, report `memory` persistence, and lose the administrator on an API restart. Everything it created is removed on exit, volumes included.

The same steps with the real MongoDB are covered at the HTTP level by `CoreApiMongoRestartJourneyTests` (a new host instance on the same database), see [Docker-backed integration tests](integration-tests.md).

## RAG stores (Qdrant and Neo4j)

To check the vector and graph stores of the Compose install without a provider key, run:

```bash
bash scripts/smoke-oss-rag-stores.sh
```

The script starts the API, MongoDB, Qdrant and Neo4j of `Lari/Lari.AI.Api/compose.yaml` under a temporary project and waits (`up --wait`) until every service is healthy. It first checks that Compose refuses to start without `NEO4J_PASSWORD`. It then asserts for the three stores: the container is healthy, publishes no port, drops all capabilities and is attached only to the internal `stores` network. It runs `RETURN 1` in Neo4j with the generated password, creates a synthetic administrator, and checks that `GET /api/admin/modules` lists `qdrant` and `neo4j` as enabled for the tenant and does not echo the Neo4j password. It then polls `GET /api/admin/system/status` (up to 60 seconds, as the first administrator, who holds `lari.platform.view`) until MongoDB, Redis, Qdrant and Neo4j are `healthy`, and `GET /api/admin/system/storage` until the Qdrant and Neo4j sources are `ok`. Finally it creates a RAG collection through `POST /api/admin/rag/collections`, checks through the Qdrant REST API inside the container that Qdrant now holds one more collection, deletes the RAG collection and checks that the Qdrant collection is gone, which proves that the API reaches Qdrant. It removes its containers, networks, volumes and image on exit.

What it does not cover: uploading a document needs an embedding provider, so vector points, the Neo4j `:Document` and `:Chunk` nodes and a search are checked by hand with [Validate RAG locally](../rag/validate-locally.md).

## First chat without a key

To exercise the whole first-chat path of the community API without a provider key, run:

```bash
bash scripts/smoke-oss-local-chat.sh
```

The script starts the API of `Lari/Lari.AI.Api/compose.yaml` under a temporary project with the keyless settings
documented in the [API README](../../Lari/Lari.AI.Api/README.md#first-chat)
(`DefaultAgent__ChatClientName=local-echo`, `DefaultAgent__ModelId=local-echo-1`). It checks that
`/api/auth/status` asks for the first administrator, creates a synthetic administrator (random name and password, never printed),
and sends a chat run, which must fail because the `local-echo` module is off for the tenant. It then enables the module
with `PUT /api/admin/modules/local-echo`, sends one message and checks that the run completes with the reply
`Local echo: hello from the smoke` delivered in at least two output deltas, and sends a second message
(`please run tool:generate_guid`) and checks the tool call event and the reply with the generated GUID. It needs no
key and no outbound network after the image build, and removes its containers, volumes and image on exit. The same
steps through the browser are the "First chat" steps of the API README; the run hub that streams the deltas to the browser is
covered by the API tests, the script reads the durable event history of the run.

## Web image only

To check the frontend image alone, without the API, run:

```bash
bash scripts/smoke-oss-web-container.sh
```

The script builds `frontend/apps/oss-web/Dockerfile` and starts it three times, always with
`--read-only --tmpfs /tmp --cap-drop ALL --security-opt no-new-privileges:true` and port 8080 published
on loopback: with the default
runtime API URL, with a `LARI_API_URL` override, and with a mounted ConfigMap-style `config.js`
(`LARI_RUNTIME_CONFIG_MODE=configMap`). It checks `/`, `/config.js`, the `/admin/storage` deep
link and that `config.js` loads before the bundle (served with `Cache-Control: no-store`), that the
container runs as user 101 with no effective capabilities, a read-only document root and no
`Permission denied` or `emerg` log lines, that the image config names a numeric user and exposes
only `8080/tcp`, and that unsafe `javascript:` and empty-authority
API URLs are rejected. It removes its containers and image on exit. See the
[scripts README](../../scripts/README.md#container-smoke-tests) for the one-line summary of each script.

## Requirements and limits

Use a Linux shell with Docker (with the Compose plugin for the API and Compose scripts), `curl`,
`openssl`, and `python3`; each script checks for them before it starts. Run the script in the same environment that owns the Docker
daemon. Both scripts bind their published ports to loopback and use
unique names so they do not take over another Compose project.

These are image/startup and HTTP smoke checks. They do not replace the API and
frontend unit/integration suites, authenticated browser journeys, provider
connectivity checks, or Helm deployment validation. See the [host API
guide](../web/host-api.md) for health endpoint behavior and the [frontend
guide](../frontend/index.md) for the community shell and host extension contract.
