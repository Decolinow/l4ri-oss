# Design system gallery

A Vite + React app that renders the design system of `@lari/web` on synthetic data: tokens, foundations, every `Lari*` component in its states, the application chrome and composed screens. It has no backend and needs no login. It is a development and review tool, not part of any shipped image.

## Run

From `frontend/apps/gallery`:

```bash
npm ci
npm run dev          # builds packages/web first, then serves http://127.0.0.1:3103
npm run build        # builds packages/web, type-checks and builds the gallery into dist/
npm run check:boundary
```

Every section has a hash route, for example `#/lari-data-table` or `#/foundations-buttons`; `#/index` lists them. The theme switch writes the same `lari.theme-mode` local storage key as the application.

## Sections

| Group | Sections |
|---|---|
| `tokens` | colours (defined and resolved, with contrast ratios), type scale, spacing, radii, shadows, light and dark |
| `foundations` | typography, buttons, form controls, feedback, data display, navigation and overlays |
| `lari` | alerts and states, cards, form components, data table, filter bar and tabs and approval workflow, audit trail, charts, modals, confirm dialogs, drawers; each in default, empty, loading, error, long text, many items and disabled variants where the component supports them |
| `layout` | the real application chrome with a mocked auth context, page header variants, and the chat screen (new conversation and an open conversation, answered by the synthetic endpoints of `src/mockAuth.tsx`) |
| `composed` | table page, settings page, dashboard |

## How the design system is imported

- Public pieces (`Lari*` components, hooks, layouts, SDK types) come from `@lari/web/ui`, the same entry point extension modules use, and the stylesheet from `@lari/web/styles.css`.
- A few pieces are not exported by any public entry point: the theme provider and tokens (the application mounts them itself inside `LariApplication`), and the application chrome with its host context and module registry. They are read from the package build output by path through the `@lari-internal/*` alias (`../../packages/web/dist`), never from `src`, so the gallery loads one copy of every module. `scripts/check-boundary.mjs` keeps that list explicit.
- `app/AuthContext` is replaced by `src/mockAuth.tsx` through a small Vite plugin so the real chrome renders without a backend.

The gallery tracks the package build: `npm run build` and `npm run dev` rebuild `packages/web` first. React, antd, dayjs and the icons are de-duplicated so the package and the gallery share one instance.

## Capture for review and CI

```bash
node scripts/capture.mjs <outDir> --chrome "C:\Program Files\Google\Chrome\Application\chrome.exe"
```

`playwright-core` drives a system Chrome (`--chrome`, `LARI_CHROME_PATH` or `CHROME_PATH`; common install locations are tried otherwise). The script builds the gallery (skip with `--skip-build`), serves `dist/` on a local port and writes into `<outDir>`:

- `<theme>-<desktop|mobile>-<size>/<section>.png`, a full-page PNG per section for dark and light at 1440x900 and 390x844;
- `tokens.json`, the defined and resolved tokens plus computed body styles for both themes;
- `summary.json`, with console errors, failed requests and horizontal overflow per section.

`--only a,b` limits the sections, `--port <n>` changes the local server port (default 4173), `--skip-build` reuses an existing `dist/`, and `--strict` also exits non-zero on console errors or mobile overflow (the script always exits non-zero when a section fails to capture). 

## Approved images

CI runs `node scripts/compare.mjs <outDir>` after the capture and fails when a section differs from its image in `baselines/` (dark and light desktop, light mobile), has none, or was removed. The new images are written to `<outDir>/changed/`, inside the `design-system-gallery` artifact, with the layout of `baselines/`. To approve a change, copy them over `baselines/` and commit, or run `node scripts/compare.mjs <outDir> --update` on a Linux capture and review the image diff. Capture on Linux with the Chromium of `playwright-core`, as CI does: other systems draw fonts differently.

## Demo data

All content is synthetic: tenants, people, addresses and numbers are placeholders (`demo-tenant`, `example.test`). Keep it that way; the boundary check rejects known private markers.
