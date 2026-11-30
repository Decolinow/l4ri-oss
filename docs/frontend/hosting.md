# Hosting and runtime configuration

![Sign-in screen of the reference host](../screenshots/ui/02-access-sign-in.png)

*The sign-in screen of the reference host. See the [screenshot gallery](screenshots.md#2-sign-in).*

This page covers how the community web host is configured, run and packaged. The module contract, screens and security rules are in the [frontend architecture](index.md); package validation commands are in the [frontend README](../../frontend/README.md).

## Runtime API URL

The shared shell resolves the API base URL once, when the module loads ([api.ts](../../frontend/packages/web/src/services/http/api.ts)), in this order:

1. `window.__LARI_CONFIG__.apiUrl`, normally set by a `config.js` script that the host page loads before the bundle;
2. `process.env.REACT_APP_API_URL`, if the host's bundler substitutes it at build time (the community host's Vite build does not define it, so this step does nothing there);
3. the package fallback `https://localhost:7288`.

A trailing slash is removed. Authenticated REST calls and the SignalR run hub both use this base URL.

The community host ships `frontend/apps/oss-web/public/config.js`, which sets `http://localhost:8080` (the community API Compose port), and its [index.html](../../frontend/apps/oss-web/index.html) loads `/config.js` before the module script.

## Development servers

| Host | Command (from `frontend/`) | Address | Notes |
| --- | --- | --- | --- |
| Community host | `npm run dev --prefix apps/oss-web` | `http://localhost:3000`, bound to all interfaces | Rebuilds `packages/web` first (`scripts/build-core.mjs`). `npm run preview --prefix apps/oss-web` serves the built output on the same host and port. |
| Design system gallery | `npm run dev --prefix apps/gallery` | `http://127.0.0.1:3103` | Rebuilds `packages/web` first; needs no backend. See the [gallery README](../../frontend/apps/gallery/README.md). |

The API's CORS policy allows only the single origin in `Frontend:BaseUrl` (`Frontend__BaseUrl` as an environment variable), and no cross-origin requests are allowed when it is empty ([Program.cs](../../Lari/Lari.AI.Api/Program.cs)). Its default in `appsettings.json` is `http://localhost:3000`, which matches the Vite server above; set it to the browser origin whenever the host is served from another address or port.

## Container image

`frontend/apps/oss-web/Dockerfile` is a two-stage build with the repository root as context: Node 20 Alpine builds `packages/web` and the host, then `nginxinc/nginx-unprivileged` (Alpine, pinned version tag) serves `dist/` with an SPA fallback to `index.html` ([nginx.conf](../../frontend/apps/oss-web/nginx.conf)) on port 8080. The container runs as the numeric user 101 and is meant to run with a read-only root filesystem, a writable `/tmp` and all capabilities dropped. The root `LICENSE`, `NOTICE` and `THIRD-PARTY-NOTICES.md` files are copied next to the bundle (the notices carry the license that the served Inter font requires). At container start, [render-runtime-config.sh](../../frontend/apps/oss-web/scripts/render-runtime-config.sh) runs as an Nginx entrypoint script and writes `config.js` into `$LARI_RUNTIME_CONFIG_DIR` (default `/tmp/lari-runtime`), which `nginx.conf` serves at `/config.js` with `Cache-Control: no-store`; the document root is never written.

```bash
docker run --rm --read-only --tmpfs /tmp --cap-drop ALL --security-opt no-new-privileges:true -p 127.0.0.1:3000:8080 lari-oss-web:local
```

| Variable | Default | Effect |
| --- | --- | --- |
| `LARI_API_URL` | `http://localhost:8080` (set in the image) | Browser-reachable API base URL written to `config.js`. Must be an absolute `http://` or `https://` URL with a non-empty authority and no whitespace or control characters; otherwise the container exits with an error. Quotes and backslashes are escaped. |
| `LARI_RUNTIME_CONFIG_MODE` | `environment` | `environment` renders `config.js` from `LARI_API_URL`. `configMap` requires a readable, already mounted `/tmp/lari-runtime/config.js` (`$LARI_RUNTIME_CONFIG_DIR/config.js`) and leaves it untouched. Any other value fails startup. |

```bash
docker build -f frontend/apps/oss-web/Dockerfile -t lari-oss-web:local .
docker run --rm --read-only --tmpfs /tmp --cap-drop ALL --security-opt no-new-privileges:true -p 127.0.0.1:3000:8080 -e LARI_API_URL=http://localhost:8080 lari-oss-web:local
```

## Compose

[`Lari/Lari.AI.Api/compose.yaml`](../../Lari/Lari.AI.Api/compose.yaml) runs the API alone by default and adds the `frontend` service with the `web` profile (`docker compose -f Lari/Lari.AI.Api/compose.yaml --profile web up --build`). Variables read by the file:

| Variable | Default | Used by | Effect |
| --- | --- | --- | --- |
| `LARI_ENCRYPTION_KEY` | none, required | `api` | Compose fails when it is unset; use a unique secret of at least 32 characters. |
| `LARI_API_IMAGE` | `lari-api:local` | `api` | Image name for the API build. |
| `LARI_API_PORT` | `8080` | `api` | Host port, published on `127.0.0.1` only. |
| `LARI_FRONTEND_ORIGIN` | `http://localhost:3000` | `api` | Becomes `Frontend__BaseUrl`, the browser origin the API accepts. |
| `NEO4J_PASSWORD` | none, required | `api`, `neo4j` | Password of the bundled Neo4j (at least 8 characters); Compose fails when it is unset. See [RAG stores](../../Lari/Lari.AI.Api/README.md#rag-stores-qdrant-and-neo4j). |
| `MONGO_PASSWORD` | none, required | `mongo`, `mongo-init` | Root password of the bundled MongoDB (letters and digits); Compose fails when it is unset. Used only by MongoDB and the one-shot `mongo-init` user setup; the API connects as the application user. See [Persistence](../../Lari/Lari.AI.Api/README.md#persistence). |
| `MONGO_APP_PASSWORD`, `MONGO_BACKUP_PASSWORD` | none, required | `api`, `mongo-init` | Passwords of the MongoDB application user `lari_app` (the API reads it as `ConnectionStrings__Mongo`, so its state survives restarts) and the backup user `lari_backup`. `scripts/local-stack.sh` generates them. |
| `MONGO_TLS_DIR` | none, required | `api`, `mongo`, `mongo-init` | Directory with `ca.pem` and `server.pem` made by `scripts/mongo-tls.sh`: MongoDB requires TLS on the internal network. `scripts/local-stack.sh` generates it. |
| `REDIS_PASSWORD` | none, required | `api`, `redis` | Password of the bundled ephemeral Redis (locks and cache; letters and digits). `scripts/local-stack.sh` generates it. |
| `LARI_FRONTEND_IMAGE` | `lari-oss-web:local` | `frontend` | Image name for the web build. |
| `LARI_FRONTEND_PORT` | `3000` | `frontend` | Host port, published on `127.0.0.1` only (container port 8080; the container runs read-only with `/tmp` as a 16 MiB tmpfs, no capabilities and `no-new-privileges`). |
| `LARI_API_URL` | `http://localhost:8080` | `frontend` | Passed to the image; keep it aligned with `LARI_API_PORT`. |

## Kubernetes

The [`l4ri-app` chart](../../helm/l4ri-app/README.md) mounts `web.config.apiUrl` as `/tmp/lari-runtime/config.js` from a ConfigMap (the pod also gets an `emptyDir` at `/tmp`, runs as user 101 with a read-only root filesystem, and its Service keeps port 80 in front of container port 8080) and sets `LARI_RUNTIME_CONFIG_MODE=configMap`. The web pod is restarted when the URL changes because the pod template carries a checksum of `web.config`.

## Smoke tests and CI

`scripts/smoke-oss-web-container.sh` and `scripts/smoke-oss-web-compose.sh` exercise the image and the Compose profile; see [scripts/README.md](../../scripts/README.md) and the [container smoke tests](../operations/container-smoke-tests.md). The CI workflow ([ci.yml](../../.github/workflows/ci.yml)) runs the package, host, container and chart checks in its `build-and-test` job and builds and captures the gallery in the `design-system-gallery` job.
