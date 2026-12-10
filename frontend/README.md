# Frontend distribution

`@lari/web` contains the reusable Lari.AI React shell, authentication and tenant context, generic chat and administration UI, and the public module extension SDK. `apps/oss-web` ([README](apps/oss-web/README.md)) composes the community catalog only; product screens and product-specific workflows are not part of this repository. The architecture and module contract are described in the [frontend guide](../docs/frontend/index.md).

## Distribution

The root `package.json` is the only publish entry point: it publishes the output of `packages/web` as `@lari/web` (version `0.1.0-beta-02`, public access, `beta` dist-tag). `packages/web` stays `private: true` so it cannot be published directly. Nothing has been published yet; build it from source.

Entry points (`@lari/web`, `/app`, `/auth`, `/sdk`, `/ui`, `/styles.css`) and the package layout are described in the [package README](packages/web/README.md). The community catalog contains the generic chat workspace, run trace and shared administration; hosts add their own module descriptors through the SDK. React, ReactDOM and Ant Design are peer dependencies.

## Validate the source package

From `frontend/`:

```bash
npm ci --prefix packages/web
npm run check:boundary --prefix packages/web
npm test --prefix packages/web
npm run pack:dry-run --prefix packages/web
npm run verify:consumer --prefix packages/web
npm ci --prefix apps/oss-web
npm run check:boundary --prefix apps/oss-web
npm run build --prefix apps/oss-web
npm ci --prefix apps/gallery
npm run check:boundary --prefix apps/gallery
npm run build --prefix apps/gallery
```

The package boundary check verifies the source manifest, local import closure, runtime dependency declarations, public exports, and absence of product feature directories/permissions. `verify:consumer` installs the packed package into an isolated consumer and type-checks public imports, module extension, styles, and API URL resolution.

From the repository root, `npm pack --dry-run` checks the public wrapper package. The package is not published to npm yet; do not publish it from a local checkout, releases are prepared by the maintainers.

CI ([ci.yml](../.github/workflows/ci.yml)) runs the package and host steps above in its `build-and-test` job, plus `npm run update:manifest -- --check` in `packages/web` and `node scripts/check-mojibake.mjs` from the repository root; its `design-system-gallery` job installs, checks, builds and captures the gallery.

## npm scripts

| Package | Script | What it runs |
| --- | --- | --- |
| `packages/web` | `build` | `tsc -p tsconfig.build.json`, ESM specifier normalization, then a copy of CSS and image assets into `dist/` |
| | `test` | `test:node` (Node test runner over the test files listed in `package.json`), then `test:ui` (`vitest run`); `pretest` builds first |
| | `check:boundary` | `scripts/check-frontend-boundary.mjs` |
| | `check:no-inline-styles` | `node --test tests/app/frontend/noInlineStyles.test.mjs`, which scans `packages/web/src`, `apps/oss-web/src` and `apps/gallery/src` |
| | `update:manifest` | Regenerates `migration/source-manifest.csv`; CI runs it with `-- --check` |
| | `pack:dry-run`, `verify:consumer` | `npm pack --dry-run`; packs the tarball and type-checks it in an isolated consumer |
| `apps/oss-web` | `dev` | Builds `packages/web`, then Vite on `0.0.0.0:3000` |
| | `build` | Builds `packages/web`, `tsc --noEmit`, then `vite build` |
| | `preview` | `vite preview` on `0.0.0.0:3000` |
| | `check:boundary` | `scripts/check-boundary.mjs` |
| `apps/gallery` | `dev`, `build`, `preview` | As for the host, with the server on `127.0.0.1:3103` |
| | `capture` | `scripts/capture.mjs`, see the [gallery README](apps/gallery/README.md) |
| | `check:boundary` | `scripts/check-boundary.mjs` |

## Community reference host

`apps/oss-web` imports `LariApplication` and `coreFrontendModules` from the public app entry point and loads the public stylesheet. Its `file:../../packages/web` dependency is local to this community checkout for development and CI. The host defaults to the community API at `http://localhost:8080`. `public/config.js` loads before the bundle; Nginx generates it at startup from `LARI_API_URL`. Variables, ports and Compose settings are listed in [hosting and runtime configuration](../docs/frontend/hosting.md).

The multi-stage image uses `apps/oss-web/Dockerfile` with the repository root as build context. `bash scripts/smoke-oss-web-container.sh` checks HTTP root/config/deep-link responses, runtime URL override behavior, and invalid URL rejection. `bash scripts/smoke-oss-web-compose.sh` checks the API and frontend together with a temporary Compose project.

## Design system gallery

`apps/gallery` renders the design system on synthetic data (tokens, foundations, every `Lari*` component state, the application chrome, composed screens) and captures one PNG per section for dark and light, desktop and mobile, as CI artifacts. See its [README](apps/gallery/README.md).

Frontend component boundaries, styling conventions, form layout, accessibility, and validation rules are documented in the [style guide](STYLEGUIDE.md). The shared package's `check:no-inline-styles` command checks JSX style attributes across the shared package, OSS host, and gallery.

The automated gates do not include authenticated browser journeys against a live backend or a cross-browser visual baseline.
