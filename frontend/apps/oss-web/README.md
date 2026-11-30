# Lari.AI community web host

This host composes only the generic community `coreFrontendModules` from `@lari/web`. It contains no product-specific feature source.

## Local development

```bash
npm ci --prefix frontend/packages/web
npm run build --prefix frontend/packages/web
npm ci --prefix frontend/apps/oss-web
npm run check:boundary --prefix frontend/apps/oss-web
npm run dev --prefix frontend/apps/oss-web
```

`npm run dev` rebuilds `packages/web` first (installing its dependencies when they are missing) and serves the host with Vite on all interfaces at `http://localhost:3000`, the origin the community API allows by default (`Frontend:BaseUrl`). `npm run build` rebuilds the package, type-checks and writes `dist/`; `npm run preview` serves `dist/` on the same port.

The dev server imports the compiled `packages/web/dist` through the `file:` link (it is not a second copy of the source, and `vite.config.ts` dedupes `react`, `react-dom` and `antd`), so rebuild `packages/web` (`npm run build --prefix frontend/packages/web`) after changing its source or stylesheet; `npm run dev` does that at start. The shell renders under `React.StrictMode`, which runs every effect twice in development only. A hook that touches shared refs before checking that its request is still current behaves differently there than in a production build; the run trace page once showed "No events recorded" only under `npm run dev` for that reason (fixed in `useRunTrace`).

The app's dependency points to `../../packages/web` inside this community repository for local development and CI. A consuming application should use an exact published package version and lockfile integrity, not a local checkout path.

`public/config.js` is loaded from the document head before the module bundle. The Vite development server uses the file's default API URL, `http://localhost:8080`, matching the community API Compose port. The Nginx image renders the file at container startup into `/tmp/lari-runtime` (`LARI_RUNTIME_CONFIG_DIR`, served at `/config.js`; the document root is read-only) from the `LARI_API_URL` environment variable (same default); it accepts only absolute HTTP(S) URLs and escapes string content before writing JavaScript. Set `LARI_RUNTIME_CONFIG_MODE=configMap` when a Kubernetes ConfigMap is mounted at `/tmp/lari-runtime/config.js`; the entrypoint validates that the mounted file is readable and leaves it untouched. The community `l4ri-app` chart uses this mode and rolls the pod when its runtime configuration changes.

## Container

From the repository root, build with the repository root as context so the package build can include the root `LICENSE` file:

```bash
docker build -f frontend/apps/oss-web/Dockerfile -t lari-oss-web:local .
bash scripts/smoke-oss-web-container.sh
```

The image is based on `nginxinc/nginx-unprivileged`, runs as user 101, listens on port 8080 (map it with `-p <host>:8080`) and is meant to run with `--read-only --tmpfs /tmp --cap-drop ALL --security-opt no-new-privileges:true`. It reads `LARI_API_URL` (default `http://localhost:8080`) and `LARI_RUNTIME_CONFIG_MODE` (`environment` or `configMap`); see [hosting and runtime configuration](../../../docs/frontend/hosting.md). The root `.dockerignore` excludes dependency/build output, `docs/` and `scripts/` from the context. The multi-stage image contains only the compiled community frontend and Nginx SPA fallback. The smoke checks the non-root, read-only and no-capability posture, `/`, `/config.js`, an `/admin/storage` deep link, script order, default and overridden API URLs, rejection of invalid URLs, and the mounted-ConfigMap startup mode.

To run the API and frontend together for local development, use the optional `web` profile documented in [the community API README](../../../Lari/Lari.AI.Api/README.md). That profile requires the API encryption key just like API-only container startup.
