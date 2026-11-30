# Form layout system

This page describes how every form, dialog, drawer and inline editor in `@lari/web` is laid out, which shared components own that layout, and what was found and changed in the alignment pass over all of them. The control choices (which control fits which value) are in [Control conventions](administration.md#control-conventions); the styling rules are in the [style guide](../../frontend/STYLEGUIDE.md).

## The rules

A form screen is built from five shared pieces in `frontend/packages/web/src/design-system/components/LariForm.tsx`. A screen does not position fields with its own CSS.

| Piece | Owns |
| --- | --- |
| `LariFormField` | One field: the label row above the control, the control, then the hint or the error. It wires the label (`for`/`id`), `aria-describedby` (hint and error), `aria-invalid` and `aria-required`, and draws the required mark. |
| `LariFormToggleField` | A checkbox or a switch as a field: the same label row above, the control in a box as tall as an input, an optional hint. Use it instead of a bare checkbox when the control sits in a grid next to inputs and selects. |
| `LariFormGrid` | The columns. `columns` 1 to 4 are fixed counts (4 falls to 2 columns at 992 px and below, 3 falls to 2 at 768 px, every count falls to 1 at 576 px); `columns="auto"` fits as many columns of at least 13 rem as the container holds (a dialog gets 2 or 3, a phone 1). Fields top-align, so a hint under one field never moves its neighbour. `span` makes a field wider; in an `auto` grid a span is a full row. |
| `LariFormSection` | A titled group. `variant="card"` frames it with one padding, border and surface (the option cards of a dialog). |
| `LariFormFooter` | The action row. The start slot (a switch, a destructive action) is on the left, the actions on the right. The reason the primary action is blocked (`blockedReason`, built with `describeMissingFields`) sits left of the buttons and moves above them below 576 px; the buttons stay right-aligned. |

The controls that go inside a field are `LariFormInput`, `LariFormSelect`, `LariFormNumber` (numeric input; its `onChange` receives the number or `null`), `LariFormTextarea`, `LariMultiSelect` and the antd date pickers. They share two classes:

- `lari-form-control` gives one height, `var(--ant-control-height)`: 40 px in the comfortable density and 32 px in the compact one, the same for Input, Select, InputNumber, DatePicker, the multi-select and the box of a toggle field. No form CSS hard-codes a control height.
- `lari-form-control--full-width` makes the control fill its grid cell.

`LariMultiSelect` keeps a minimum width of `min(12rem, 100%)` (room for its placeholder or one tag) and folds the tags that do not fit into one `+ N ...` counter (`maxTagCount="responsive"`, overridable with the `maxTagCount` prop). A multi-select is never a bare antd `Select mode="multiple"`.

Do not style the inner inputs of antd controls with element selectors (`.some-row input { padding: ... }`): that is what drew a bordered box around the search input of every multi-select in a dialog (a "Roles" field that showed a tiny "S") and shrank number inputs. `tests/ui/design-system/formLayoutCss.test.ts` fails if the retired selectors return.

## Round 2 rules

- **Decimal fields follow the tenant locale.** `LariDecimalInput` replaces a native `type="number"` where a fraction is typed (prices, a currency budget limit): a native number input follows the browser language, so a tenant in English could see "0,5". The component shows and accepts the tenant separator and passes the canonical dot value to the code. The other character groups thousands: in en-US "1,500" is 1500 and "1,500.25" is 1500.25, in pt-BR "1.500" is 1500 and "1.500,25" is 1500.25 (never 1.5). A group must have three digits, so "1,5" in en-US, "1.5" in pt-BR, "1.2.3" and letters are errors, not guesses; negative numbers are rejected unless the field sets `allowNegative`. A lone or trailing separator ("." or "5.") is a number in progress: it never reaches `onValueChange` (which only receives a complete number or an empty string), blocks saving, and its inline error appears on blur. A form passes `onInvalidChange` and uses its `{ invalid, message }` as the field `error` and to disable Save, so a half-typed amount is never saved as 0, NaN or null (the budget limit and the price override dialog do this). Whole numbers (token counts, percentages) stay native number inputs, which have no separator.
- **Active and enabled settings live in the body.** The footer holds Delete (or Reset) on the left, then Cancel and the primary action on the right.
- **Disabled Save says why.** Use `LariFormFooter` with `blockedReason` (`describeMissingFields`); Settings, Context and the storage form also say "No changes to save." while nothing changed.
- **An empty select is not a grey box.** Give it a hint or let the person type a value; never an input that only reads "Select a provider first".
- **A destructive confirm** has a danger button and a title that says what is lost ("Erase your changes to X?"); a replace confirm is titled "Replace existing file?" with a "Replace" button.
- **Host-owned module settings** are read-only values with one tag each (Host-managed, Required or Secret); the "set by host configuration" sentence appears once per dialog and configuration keys sit under "Technical details".

## Inventory of the forms

The pass covered every feature folder. "Fixed" means changed in this pass; "no change" means the screen already used `LariFormGrid` and `LariFormField` and the shared field and control rules now apply to it.

| Screen | Component | Found | Result |
| --- | --- | --- | --- |
| Integrations, New and Edit API tool | `admin-integrations/ApiToolsPanel.tsx` | The options row (Active, Require approval, Risk, Timeout, Roles, Permissions) was a centred flex row in a highlighted card: checkboxes without a label row, a number input forced to 70 px, a Roles multi-select with no width (shown as a box with an "S") next to a wide Permissions one, a legacy selector that restyled every inner input. The parameter row had six fixed columns at every width. | Fixed: a `Policy` card section with one `auto` grid of six fields; `LariFormToggleField` for the two checkboxes, `LariFormNumber` for the timeout; the parameter and header rows stack below 768 and 576 px. |
| Integrations, New and Edit MCP server | `admin-integrations/McpServersPanel.tsx` | The discovered-tool card put a checkbox, a select and text on one line, and its Roles and Permissions multi-selects were restyled by `.mcp-tool-card__access input`. | Fixed: the card body is one `auto` grid (Risk, Approval, Execution, Activity label, Roles, Permissions). The server form itself was already a grid. |
| Agents, editor (identity, governance, capabilities, skills, hooks, delegation, execution profile, response schema, policies) | `admin-agents/AgentsTab.tsx`, `ModelParametersFields.tsx`, `AgentProviderSettings.tsx` | The response schema `Strict` checkbox sat in an input-sized slot of a field, the approval checkbox below the risk grid, the hook condition hint was a loose `<small>` and the hook switch and Remove button stacked unaligned. | Fixed: `Strict`, approval and hook enabled are `LariFormToggleField`; the hook condition hint is the field hint; the hook fields are one grid. The rest (identity, model parameters, reasoning, delegation, profiles, skills, policies) was already in `LariFormGrid` and is unchanged. |
| Budgets, New and Edit budget | `admin-budgets/BudgetsTab.tsx` | Grid and footer already shared; a dead `.budget-form input:disabled` rule remained. | No layout change; the dead rule is removed. |
| RAG, document editor and Import documents dialog | `admin-rag/RagAdminPanel.tsx` | Legacy `admin-form-grid` of `<label><span>` markup with its own input styling that boxed the tag multi-select, a dashed bespoke upload zone, a native Search button inside a bordered wrapper around an antd input (a double border), and a bespoke footer. | Fixed: `LariFormGrid` and `LariFormField` (the upload buttons are fields with a hint), `Input.Search` for the knowledge search, `LariFormFooter` for the document footer. |
| RAG, policies and collection dialogs, hybrid search and chunking fields | `admin-rag/RagPoliciesPanel.tsx`, `HybridSearchConfigFields.tsx`, `ChunkingOptionsFields.tsx` | Already grid and field based; checkboxes directly in a grid take a full row. | The collection dialog (`RagAdminPanel.tsx`) gained the Embedding module and Embedding model fields in the same `LariFormGrid`; after creation they are shown disabled with the embedding-change guard text. |
| Users, edit dialog | `admin-users/UsersTab.tsx` | Roles and permissions were bare antd multi-selects: no minimum width, tags wrapped over many lines. | Fixed: `LariMultiSelect`. |
| Tenants, access tab | `admin-tenants/TenantsTab.tsx` | Same bare multi-selects for roles and permissions. | Fixed: `LariMultiSelect`. |
| Settings, initial access | `admin-settings/SettingsTab.tsx` | Same bare multi-selects for default roles and permissions. | Fixed: `LariMultiSelect`. |
| Sign-in, registration, first administrator, MFA | `pages/LoginPage/LoginPage.tsx` | `<label><strong>Text</strong><Input/></label>`: the label ran into the input with no spacing and no shared structure. | Fixed: `LariFormField` (label above, required mark) in a one-column `LariFormGrid`. |
| Memory policy, memory policies | `admin-memory-policy/*` | Grids and fields shared; checkbox groups are fieldsets. | No change. |
| Pricing: price override, provider and model | `admin-pricing/PriceOverrideDialog.tsx`, `ProviderModelFields.tsx` | Grid and fields shared; raw antd selects inside fields. | No change (the field rule makes every select fill its cell). |
| Placeholders, Prompts, Skills, Secrets, Storage preferences, Context, Regional settings | `admin-placeholders`, `admin-prompts`, `admin-skills`, `admin-secrets`, `admin-storage`, `admin-context`, `admin-settings/RegionalSettingsCard.tsx` | Grids, fields and footers shared. | No change. |
| Security audit, Usage analytics, Pricing filters, Approvals | `admin-security-audit`, `admin-usage-analytics`, `admin-pricing/PricingPanel.tsx`, `approvals` | Filter bars and inline switches, not grid forms. | No change. |
| Chat composer options | `pages/ChatPage/LariChat.tsx`, `features/chat/ComposerInput.tsx` | The composer and its option popover are not a field grid. | No change; not part of this pass. |
| System status: Modules configure dialog (provider and module parameters), status cards | `admin-status/*` | Owned by another change in progress. | Not touched. |
| Graph explorer (Entities mode of the RAG Graph tab) | `admin-rag/RagGraphEntities.tsx` | Search field and type select; owned by another change in progress. | Not touched. |

## Verification

- `tests/ui/design-system/components/LariFormLayout.test.tsx` covers the shared components: the grid classes (including `auto`), the shared control classes on Input, Select, InputNumber and multi-select, the toggle field (label row, group name, hint through `aria-describedby`, checkbox and switch, span, disabled), the card section and the footer order (start, reason, actions).
- `tests/ui/design-system/formLayoutCss.test.ts` reads `App.css` and pins the control-height token, the auto grid, the multi-select minimum width, the breakpoints and the footer rules, and fails if a retired input selector returns.
- `tests/ui/features/formLayoutRegression.test.tsx` opens the API tool dialog, the MCP server form and its tool card, the agent editor and the budget dialog and asserts one grid, one label row per field, the same control classes, labels, hints announced through `aria-describedby`, required marks and the footer structure.
- jsdom has no layout engine, so the pixel result (heights, widths, wrapping) was checked in a real browser with the design-system gallery: the section "Lari: Form system" has an options-row example (`apps/gallery/src/forms.tsx`), captured in both themes at 390, 768 and 1280 px with `node scripts/capture.mjs <outDir>` (see the [gallery README](../../frontend/apps/gallery/README.md)).

## Screenshots to retake

The gallery is captured on the live community stack with the [screenshot harness](../../scripts/screenshots/README.md) (`docs/frontend/screenshots.md` is generated from it). The redesigned forms now appear as follows:

- Integrations API tool dialog: options row and policy in image 94, activity label and execution in 43 (the authentication dialog, 44, is kept: the live stack has no secret to list); MCP server forms in 45 to 47 and 95.
- The Agents editor: governance in 92, response schema in 19, hooks in 20 (opened empty: the live agents have no hook).
- The RAG document editor in 87, the Import documents dialog in 88 and the chunk drawer in 86.
- Users edit dialog in 96, Tenants access tab in 63, Settings initial access in 51, Budgets edit dialog in 97.
- Sign-in, light and dark, in 2 and 3. Still to take: the registration, first-administrator (image 1 is the earlier one) and MFA screens in the dark theme.
- A dialog footer with a "Required: ..." reason: the Add tenant dialog, image 62.
