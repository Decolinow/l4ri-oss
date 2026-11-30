← [Operations](index.md) · [Documentation home](../README.md)

# Real UI validation

`scripts/ui-tests/run.mjs` drives the real web console in Chrome, the way a person does: it signs in, clicks, types, uploads files, watches a reply stream and reads what the screen says. It complements the API harness of the [real-world validation](real-world-validation.md): that one checks what the host does, this one checks what the person sees, and it asserts the effect in the API after every action that changes something.

It is not part of the unit or integration suites. It runs against a running stack (the web console and the API behind it) with real providers.

## Before you run it

1. A running stack: the console (for example `http://localhost:3000`) and the API (`http://localhost:8080`). Use a test stack: the scenarios create and delete objects.
2. A **test administrator** (the same account as the API harness) and, for the chat scenarios, at least one configured real provider. The offline provider cannot follow the prompts, so the model-backed scenarios end as `requires-real-provider` without one.
3. Node 20 or later and Chrome. The only dependency is `playwright-core`, which the screenshots tool already uses: the runner looks for it in `LARI_PLAYWRIGHT_DIR`, `scripts/ui-tests`, `scripts/screenshots` and the repository root (`npm install --no-save --prefix scripts/screenshots playwright-core`). Chrome is started the way the screenshots tool does it (`channel: 'chrome'`, or `CHROME_PATH`).

```bash
export LARI_TEST_USER=<test administrator>
export LARI_TEST_PASSWORD=<its password>
node scripts/ui-tests/run.mjs --list                                              # suites and scenarios, no stack needed
node scripts/ui-tests/run.mjs --url http://localhost:3000 --api http://localhost:8080 --suite navigation,admin
node scripts/ui-tests/run.mjs --url http://localhost:3000 --api http://localhost:8080 --scenario ui.chat.stop --headed
```

The credentials come from the environment only. The runner signs in once through the API and hands the token to every browser context (a run spends one of the ten logins per minute), and every console and report string passes through the redactor of the API harness. `--url` and `--api` (or `LARI_UI_URL` and `LARI_URL`) are required: there is no default host.

## Options

| Option | Meaning |
| --- | --- |
| `--suite a,b` | `all` (default), `auth`, `navigation`, `chat`, `approvals`, `rag`, `memory`, `admin`, `a11y`, `access`, `runs`. |
| `--scenario id,id` | Only these scenarios (ids from `--list`). |
| `--report <dir>` | Report folder: `report.md`, `report.json`, one JSON per scenario, `screenshots/` and `traces/`. |
| `--headed` | Show the browser window. |
| `--provider`, `--model` | The chat provider and model of the model-backed scenarios (default: the first configured real one). |
| `--max-model-runs <n>` | Cost guard, default 8 per invocation. |
| `--strict-defects` | Count a product defect the tests already know as a failure. |
| `--sweep`, `--dry-run` | Remove the leftover `lari-ui-tmp-` objects of an earlier run and exit (`--dry-run` lists them). |
| `--keep`, `--no-seed`, `--locale`, `--timeout` | Keep transient objects; do not register missing base agents; the browser locale; the time limit of a scenario. |

## What every scenario checks

- **Console errors fail the scenario.** A scenario that expects an error (a wrong password answers 401) names it with `allow` and a reason, and the report prints the reason.
- **A network response of 5xx or a failed request fails the scenario**, and so does an error message the page shows inline (an Ant Design alert or an error toast) that the scenario did not expect.
- **The assertion is on what the person sees** (roles and accessible names, visible text) and, for changes, on the API after the action.
- **A failed scenario keeps a screenshot of the failing check and a Playwright trace** in the report folder.

A known **product defect** that is stable is recorded with a screenshot and a detail, and is listed in the report under "Product defects observed". The scenario stays green so the rest of the run is not hidden; `--strict-defects` turns the defect into a failure. A state that is expected on this install and not a fault (a missing control the API does not support either) is recorded as **known** with its reason.

## Scenarios

| Suite | Scenario | What it does |
| --- | --- | --- |
| `auth` | `ui.auth.sign-in-valid` | Signs in as a transient account; the chat shell appears and the account menu signs out. |
| | `ui.auth.sign-in-wrong-password` | A wrong password shows an error message and stays on the sign-in screen. |
| | `ui.auth.mfa-challenge` | An account with multi-factor sign-in gets the code step; a wrong code is refused, a fresh code (`scripts/real-tests/lib/totp.mjs`) signs in. |
| `navigation` | `ui.nav.routes-light`, `-dark`, `-mobile` | Every route and screen view of the console opens without console errors in the light theme, the dark theme and a 390 px phone viewport. |
| | `ui.nav.not-found`, `ui.nav.sidebar-links` | An unknown address shows Page not found; every menu entry opens its screen. |
| `chat` | `ui.chat.send-stream` | Sends a message to the minimal agent: the reply streams in growing steps, Cancel run shows while it works, the address names the conversation, the session is listed, View trace opens the run, the saved conversation reopens identical. |
| | `ui.chat.stop` | Stops a long reply: the text stops growing, the run reports cancelled with a neutral Cancelled badge (never Failed), the composer is usable. |
| | `ui.chat.sessions` | The session list is newest first; opening a conversation puts `/chat/<id>` in the address, and a reload, Back and Forward keep it; an unknown or deleted id shows Conversation not found; rename works (button per row, dialog, blank and over-long names refused, the API refusal shown inside the dialog, Escape returns the focus); delete asks once, naming the conversation. |
| `approvals` | `ui.approvals.approve-in-chat`, `ui.approvals.deny-in-chat` | A tool that needs approval pauses the run; the inbox lists it; Approve resumes it and the answer cites the tool result; Deny refuses it and the history says so. |
| `rag` | `ui.rag.docx-pdf-lifecycle` | Creates a collection in the dialog, indexes a DOCX and a PDF of the fixture corpus, waits for the ingestion status, searches (each result shows Rank, the raw Score and a bar relative to the best result, in order, cross-checked with the search API), deletes a document after one confirmation that names it, its chunks and its vectors, then the collection. |
| `memory` | `ui.memory.templates` | Creates, edits and deletes a memory policy in the Templates tab. |
| | `ui.memory.graph-policy` | The Governance tab has the section Memory graph extraction with its selectors, and the Graph tab shows the effective extraction settings or why the extraction is off. Changes nothing. |
| | `ui.memory.user-memories` | A fact the docs assistant saves in a chat is listed in User memories with its user and agent, found by its excerpt and deleted from the screen. |
| `admin` | `ui.admin.users-edit` | The edit dialog of a transient account: its access profile shown, the Active switch saved both ways. |
| | `ui.admin.users-active-first` | Sorting the Users table by Status (two clicks) lists every active account before any deactivated one, so the deactivated test accounts of earlier runs are never above the people. |
| `runs` | `ui.runs.table-fits-1440` | Agent Runs (`/runs` and `/admin/runs`) in a 1440 x 900 window: the page does not scroll sideways, the Cost cell of the first rows is inside the window and left of the sticky actions column, the state never wraps. The 18 px by which the row actions overflow the table container is reported as the product defect `RUNS-1` (nothing is hidden). |
| | `ui.runs.state-filter-one-line` | A state chosen in the State filter ("Completed") stays on one line in the narrow select. |
| | `ui.admin.budgets-crud` | Creates a budget for a transient agent typing the limit in the tenant's number format, edits and deletes it. |
| | `ui.admin.tenants` | The first tenant is protected; a transient tenant is added from the dialog and deleted. |
| | `ui.admin.secrets` | The secret field is masked, the value is never listed or shown, the secret is deleted. |
| | `ui.admin.pricing-overrides` | Adds an override for a custom provider and model, sees it in Overrides, reverts it. |
| | `ui.admin.placeholders` | The runtime catalog is read-only; a transient placeholder is created and deleted. |
| | `ui.admin.status-pages` | Services, Operations, Storage and health and Modules open and show their cards; a red Redis card is recorded as known. Modules are not switched: that changes the install for everyone. |
| | `ui.admin.regional-persistence` | A changed tenant currency is saved, survives a reload and is restored. |
| | `ui.prefs.display-persistence` | The screen density is applied at once, survives a reload and is reset. |
| `a11y` | `ui.responsive.mobile-layout`, `ui.responsive.mobile-chat-composer` | On a 390 px phone no screen scrolls horizontally; primary actions, row actions, table icon buttons, header controls and Send are at least 44 px; the composer fits. |
| | `ui.a11y.control-names`, `ui.a11y.page-basics` | Every control has an accessible name (a simple DOM check; no axe dependency); every screen has a language, a title, one h1, a main landmark and the skip link first. |
| | `ui.keyboard.dialog-focus` | Dialogs (New budget, Edit user, New access profile) take the focus, keep Tab inside and wrap it from the last control to the first, close on Escape and give the focus back to the control that opened them. |
| `access` | `ui.admin.access-profiles` | Access profiles screen: creates `lari-ui-tmp-profile` with two permissions (names from the permission catalogue), assigns it to `lari-ui-tmp-user` in the Users dialog and reads the effective permissions, shows that a profile in use cannot be deleted (dialog and `409 profile_in_use`), forces a version conflict with a second editor and recovers with Reload, then deletes the profile and checks that the user keeps no grant. |
| | `ui.admin.access-gating` | A user whose only permission is `lari.audit.read` sees only Audit in the Administration menu, is sent from `/admin` to Audit, and gets the permission-denied state (and `403 permission_required` from the API) on Users and Access profiles. |
| | `ui.admin.status-access-cache` | The Access cache card of System status, Services (mode, circuit, feed, cached entries). Skipped with its reason when the account lacks `lari.platform.view`, which withholds the host cards. |
| | `ui.admin.access-profile-pickers` | Read only: Default access profiles in System settings (Administrator is not offered), Access profiles (optional) in the agent editor, and the profiles and Host-level permissions of the tenant access form. |

## Safety and cost

- **Names.** Everything the scenarios create is named `lari-ui-tmp-<slug>` (placeholders `lari_ui_tmp_<slug>`), kept apart from the `lari-demo-tmp-` objects of the API harness. The names are fixed, with no timestamp, so two runs are comparable. A unit test checks the rule.
- **Cleanup.** Every scenario deletes what it made in a `finally` step, restores the settings it changed (regional format, display density) and deactivates the transient accounts (the API has no route that deletes a user). A transient access profile is taken from its holders and then deleted. At the start of a run a sweep removes what a stopped run left behind (a `lari-ui-tmp-` profile is taken from every user that holds it, a user left with no profile gets Viewer back, then the profile is deleted). A deleted tenant keeps its id reserved, so the tenant scenario takes the next numbered id.
- **One live run at a time.** A lock file in `scripts/ui-tests/.state` refuses a second run against the same checkout.
- **Cost guard.** The model-backed scenarios use the cheapest agent (or the ops and docs assistants of the base data) and prompts of one line; `--max-model-runs` caps them. A full `--suite all` run uses about 8 model runs.
- **What it never does.** It never enables or disables a module, never changes the tenant resolution mode, never deletes the first tenant and never prints the credentials.

## Coverage map

`node scripts/ui-tests/coverage-map.mjs` lists every screen of the console and says whether a scenario exercises it. The screens are read from the source of `frontend/packages/web` (the routes of the core and administration modules and the views a screen keeps in its address), the scenarios declare the screens they use in `routes`, and a screen is:

- **exercised** when a scenario names it, so a person's actions on it are asserted;
- **rendered** when only the sweeps (`ui.nav.routes-*`, accessibility) open it and check that it loads without errors;
- **pending** when only a skipped stub (a scenario with a `pending` reason) names it.

A unit test fails when a new screen is not at least rendered, so a new screen cannot be added without the sweeps seeing it. `--json` prints the whole map.

## Console behaviours the scenarios assert

The scenarios assert the behaviours below as ordinary checks, so a regression fails the scenario. For a known product defect that is not fixed yet, the scenario API offers `t.defect`: the check passes when the product is right, otherwise it is recorded with the status `defect`, a screenshot and a detail in the report, and the scenario stays green unless `--strict-defects` is given.

| Where | Behaviour | Asserted by |
| --- | --- | --- |
| Chat | A run the person cancelled shows a neutral Cancelled badge, not a Failed badge. | `ui.chat.stop` |
| Chat | Opening a conversation puts its id in the address: `/chat/<id>`, reload, Back, Forward and "Conversation not found". | `ui.chat.sessions` |
| Administration, RAG | The passage that answers a search shows its Rank, the raw Score and a relative bar. | `ui.rag.docx-pdf-lifecycle` |
| Administration, System, Modules | On a 390 px phone the Modules view does not scroll horizontally. | `ui.responsive.mobile-layout` |
| Every screen, chat | Primary actions and Send are 44 px high on a phone. | `ui.responsive.mobile-layout`, `ui.responsive.mobile-chat-composer` |
| Dialogs | Tab stays inside a dialog and wraps from the last button to the first. | `ui.keyboard.dialog-focus` |
| Dialogs | Closing with Escape returns the focus to the opener. | `ui.keyboard.dialog-focus` |

Deleting a RAG document asks once, naming the document, its chunks and vectors, and a conversation can be renamed (`PATCH /api/lari/sessions/{id}`); both are asserted in the scenarios above.

## What it cannot decide for you

- It asserts roles, names, text and sizes, not how the console looks: the colors, the spacing and the dark theme contrast need an eye. Retake the [screenshot gallery](../frontend/screenshots.md) for that.
- Only Chrome is driven. Other browsers are not exercised.
- The accessibility checks are simple DOM checks: they find a button without a name, not a wrong reading order or a low contrast. A tool such as axe finds more.
- Media providers are not exercised, and a module switch is not exercised on purpose.
