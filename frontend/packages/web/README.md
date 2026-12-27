# `@lari/web` shared frontend and extension SDK

This source package contains the reusable Lari.AI React application shell, authentication and tenant context, generic chat and administration modules, shared UI, HTTP/SignalR hooks, styles, and public module contracts. It does not include product-specific screens or workflows.

## Distribution layout

The root repository `package.json` is the public package wrapper and is versioned `0.1.0-beta-03`. It builds and publishes the output of this source package as `@lari/web` with npm's public access and `beta` tag. This source directory remains `private: true`; publish from the repository root only.

The source manifest at `migration/source-manifest.csv` records file hashes used by the boundary check. The public npm tarball allowlist contains compiled `dist/`, package `src/`, this README, the `LICENSE` (GNU AGPL 3.0 or later, SPDX `AGPL-3.0-or-later`) and `NOTICE`; it excludes the source manifest, tests, and repository-only provenance records. Uses that the AGPL does not suit need a separate commercial agreement with the Lari.AI maintainers. See the [licensing guide](https://github.com/Decolinow/l4ri-oss/blob/main/docs/licensing.md).

## Public entry points

- `@lari/web` and `@lari/web/app`: `LariApplication` (props `modules`, optional `notFound` screen, optional `locale` override and optional `density`), `coreFrontendModules`, the `coreFrontendModule` and `adminFrontendModule` descriptors, `createCoreFrontendModuleRegistry` and the `LariFrontendModule` type;
- `@lari/web/auth`: the shared `AuthProvider` and `useAuth` context;
- `@lari/web/sdk`: module contracts and `FrontendModuleRegistry`, access helpers (`contextHasPermission`, `hasModulePermission`, `isAdministrator`), `useFrontendContext`, `useRegisteredAdminPermissionGroups`, `useNavigationTrail`, API helpers (`useApiRequest`, `useAuthenticatedFetch`, `useSignalRAccessTokenFactory`, `getApiBaseUrl`, `ApiRequestError`), locale and formatting hooks, and label helpers (`humanize`, `statusTone`);
- `@lari/web/ui`: the `Lari*` design-system components (including `LariDataTable`, `LariMetricGrid`, `LariCardGrid`, `LariFilterRow` and `LariIdCell`), the shared status vocabulary (`StatusTag`, `STATUS_TONES`, `STATUS_LABELS`, `isKnownStatus`), `safeLinkHref` for links built from untrusted data, form components and density helpers;
- `@lari/web/styles.css`: global reset, fonts, and shell styles.

The module contract and the composition rules are in the [frontend guide](../../../docs/frontend/index.md).

Hosts can compose the generic module descriptors with their own modules without importing package internals. React, ReactDOM, and Ant Design are peer dependencies so the host and its modules share the same context and component instances.

`npm run build` emits ESM modules and declarations into `dist/`, then copies CSS and image assets beside their imports. `npm pack` builds the package through `prepack`; the root wrapper performs a metadata and payload integrity check before packing. Components import their own style sheets, so a consumer builds with a bundler that handles CSS imports.

## Control density

Controls are 40 px high by default (44 px large, 32 px small). Dense screens opt into 32 px (24 px small, 40 px large): wrap a subtree in `<LariDensity density="compact">` from `@lari/web/ui`, or set `density` on `LariDataTable`. `LariApplication` takes a `density` prop (`comfortable`, the default, or `compact`) that applies to the whole shell; `LariThemeProvider`, which it feeds, is not a public export. Forms stay comfortable. `useLariDensity()` returns the density in effect.

## Forms

Build forms from `LariFormField` (label above the control, `required`, `hint`, `error`, with `aria-describedby` and `aria-invalid` wired to the control), `LariFormGrid columns={1|2|3|4}` (collapses to one column below 576 px), `LariFormSection` (title and description) and `LariFormFooter` (optional danger and start slots on the left, then Cancel, then the primary action; `sticky` pins it). `LariFormCheckbox` and `LariFormRadio` take their label as children, so no wrapping `<label>` is needed. Primary actions are named "Save" in sentence case. Native `<select>`, `type="date"` and `type="datetime-local"` are not allowed in `src`; the boundary check enforces it.

## Source and consumer checks

From this directory:

```bash
npm run check:boundary
npm test
npm run pack:dry-run
npm run verify:consumer
```

The boundary check verifies staged source hashes, local imports, declared runtime dependencies, and the reviewed public exports. The consumer check installs the packed package in a temporary independent project and type-checks app/auth/SDK/UI imports, module extension, stylesheet resolution, and API URL precedence. Unit and UI tests import built output so they exercise the files consumers receive.

Repository-level checks also build `frontend/apps/oss-web` and exercise the root npm wrapper; see the [frontend README](../../README.md).

## Translating the console

Each user picks the interface language in Preferences (`pt-BR`, the default, or `en-US`). The choice is stored with the
account and also decides the number, date and date-picker language.

The English text is the key:

```tsx
import { msg, registerMessages, t, tn } from '@lari/web/sdk'; // also exported by @lari/web/ui

registerMessages('pt-BR', {
  'Publish video': 'Publicar vídeo',
  'Delete {name}?': 'Excluir {name}?',
  '{count} videos': { one: '{count} vídeo', other: '{count} vídeos' },
});

t('Delete {name}?', { name: video.title });
tn(videos.length, '{count} video', '{count} videos'); // the plural English text is the key
```

A product module registers its strings once, before `LariApplication` renders (for example at the top of the file that
builds its frontend module):

- Call `t` and `tn` while rendering or in event handlers, never in a module-level constant. A constant keeps the English
  text, marked with `msg('...')`, and the screen calls `t` on it.
- Navigation and route labels of a module stay English in the module definition; the shell translates them, so registering
  the text is enough.
- One English text has one translation in the whole console. A later registration replaces an earlier one.
- A text without a translation is shown in English. Keep a test like `tests/ui/i18n/i18n.test.ts` in the module: it reads
  every `t`, `tn` and `msg` literal and fails on one that has no translation.
- A tool's activity label (`Annotation`, such as `Reading ${path}`) is translated by registering the template itself,
  placeholders included, as the key. A test keeps the framework's own labels in the catalog.
- Do not translate identifiers, permission names, API values or texts that come from the server.

The default language is `pt-BR`. A test suite that reads English texts calls `setDefaultLanguage('en-US')` in its setup.

The messages the runtime writes itself are translated for the user of the run. A host that registers an
`IRuntimeNoticeLocalizer` receives that language in `RuntimeNotice.Language`.
