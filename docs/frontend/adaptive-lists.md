# Adaptive lists: `LariDataTable` without sideways scrolling

`LariDataTable` is the shared list primitive of the console. It never scrolls sideways: it reads the width of its **own container**
(not of the window, because lists live in cards, tabs and side columns) and chooses how to show the data. The earlier table that
scrolled inside its card, pinned the Actions column and cut text with an ellipsis is gone. Call sites written for the old contract
(`items`, `getKey`, `columns`, `onEdit`, `onDelete`, `rowActions`, `getSearchText`, `pageSize`, `loading`, ...) keep working with no change.

## The three layouts

| Layout | What it is | Use it for |
| --- | --- | --- |
| `rows` (A, record row) | One separated list. Each item has a **title** (a link or a button that opens it), a **status**, **label and value fields** that wrap, and **one primary action** with the rest in a menu. From 860 px of container width the zones align (title, status, fields, actions) and the list reads as a table. | Lists of entities with actions: agents, users, tenants, secrets, integrations |
| `table` (B, priority table) | A real `<table>` with scoped headers. Columns leave **by priority** when the container narrows and move to a **row detail** opened by a toggle in the first cell (`aria-expanded`, `aria-controls`). | Numbers compared across rows: usage, cost, spend |
| `rows` plus `detail` (C, master-detail) | The record row plus a panel with every field and every action of the chosen row: docked on the right from **960 px** of container width, a drawer below (full screen on a phone). | Investigative screens with many fields: audit, review queues |

`layout="auto"` (the default) picks `table` when at least half of the data columns are `money`, `number` or `date`, and `rows`
otherwise. A `detail` configuration always means `rows` plus the panel. `narrowLayout="scroll"` is kept for compatibility and means
`layout="table"`; it no longer scrolls.

| Container width | `rows` | `table` | `detail` |
| --- | --- | --- | --- |
| below 520 px | stacked: title and actions, status, fields; the primary action is an icon | priority 1 only; the rest in the row detail | drawer, full screen |
| 520 to 859 px | title, status and actions on one line, fields on the second | priority 1 and what fits | drawer, 420 px |
| 860 to 959 px | aligned zones | most columns | drawer |
| 960 px and up | aligned zones | every column that fits | docked panel, 360 px |

A `table` whose other priority 1 columns (the status and every column marked `priority: 1`), the actions and the toggle leave the title less
than 120 px of the container is shown as `rows` instead, so the title never shrinks to a sliver and nothing scrolls. Below 520 px a record row is a
wrapping line: the title keeps at least 11rem and wide inline actions (an Approve and a Deny with labels) move under it. Pass
`density="compact"` for a shorter row on a phone (less padding, each field label beside its value); wider screens ignore it.

The container must be usable from **320 px**. Where the width cannot be measured (a server render, jsdom) the list assumes 1280 px;
`containerWidth` forces a width for tests and documentation.

## Roles and priorities, derived from `kind`

Nothing has to be declared on an existing call site. Each column gets a `role` (where its field goes in the record row) and a
`priority` (how long it stays in the table layout):

| Column | Role | Priority |
| --- | --- | --- |
| the first data column | `title` | 1 |
| `kind: 'status'`, or a header of Status or State | `status` | 1 |
| `kind: 'money'` or `'number'` | `meta` | 1 when it is the last data column, otherwise 2 |
| `kind: 'date'` | `meta` | 2 |
| everything else | `meta` | 3 |
| `kind: 'actions'` | the caller's own controls, shown in the actions zone | 1 |

Declare `role` (`title`, `status`, `meta`, `detail`) and `priority` (1, 2, 3) on a column to override the derivation. A `detail`
field is never in the row line: it shows only in the row detail and in the detail panel (a hash, a GUID, a long note). A cell that
prints nothing is left out of the record row instead of showing an empty label. Priority 1 never leaves; keep at most two
non-wrapping priority 1 columns (numbers and dates do not break lines) so the table fits 320 px. `minWidth` is the pixel budget of
a column in the table layout (defaults: text 160, money 112, number 96, date 112, status 96, actions 92).

The title is the column with `role: 'title'` in both layouts, even when it is not the first one. A value that renders nothing to see
(an empty element, blank text, a component that returns `null`) shows a dash in a table cell, in a detail list and beside a field
label. A field whose renderer returns `null`, `false` or `''` is still left out of the record row.

## Row actions

- **Disabled** (`disabled`, `disabledReason`): the inline button keeps its place in the tab order (`aria-disabled`, not `disabled`)
  and shows the reason on hover and on focus. In the "More actions" menu the reason is printed under the label.
- **In flight**: return the promise from `onClick` (or from `onEdit` and `onDelete`) and the action shows a spinner (`aria-busy`)
  and ignores further activations until the promise settles. Use `pending` for work the caller tracks itself. A handler written as
  `() => void save(item)` returns nothing, so it shows no spinner.

## New props

All optional.

| Prop | Meaning |
| --- | --- |
| `layout` | `auto` (default), `rows` or `table` |
| `rowTitle(item)` | `{ text, subtitle?, chips?, href?, onOpen? }`: one title with a subtitle of up to two lines and chips. Without it the first column is the title |
| `detail` | `{ render(item) => { title, fields: [label, value][] }, emptyHint?, headingLevel? }`: turns on the master-detail panel or drawer. The docked panel title is a level-2 heading unless `headingLevel` (2 to 5) says otherwise; `LariAdminCard` takes the same prop for its title. The level never changes the size |
| `chipFilter` | `{ label, get(item), options }`: filter chips with counts, a labelled group of toggle buttons (`aria-pressed`). `defaultChip` starts the list with one chip selected (the Users screen opens on "Active") |
| `groupBy` | `{ get(item), label(key) }`: group headers in the record row; use it for two to six natural groups |
| `state` | `{ status: 'ready' / 'loading' / 'error' / 'partial', onRetry?, error?, empty?: { title, description?, action? } }` |
| `itemNoun` | what the rows are, for the live count ("3 of 8 campaigns shown") |
| `itemNounSingular` | the same noun for exactly one row ("1 campaign"); derived from `itemNoun` when omitted ("runs" gives "run", "memories" gives "memory"), so the count never reads "1 items" |
| `aria-label` | names the list or the table |
| `containerWidth` | forces the width instead of observing it |

`loading` still works and means `state={{ status: 'loading' }}`; `emptyState` still replaces the default empty text.

## Behavior that changed for existing call sites

- **Only the title opens a row.** The whole row used to be clickable; now the title (a button, or a link with `rowTitle.href`) is the
  one control that calls `onSelect`, or `onEdit` when there is no `onSelect`. A title that is not plain text keeps a pointer shortcut,
  and gets a button role and keyboard support only when the list selects.
- **One keyboard stop per control.** Tab reaches the title, then the primary action, then the "More actions" menu.
- **Sorting without headers.** In the record row a **Sort by** select (with a direction button) lists every column that has a
  `sortValue`. The table layout sorts from the header buttons (`aria-sort`) and shows the select only when a sortable column has moved
  to the row detail. The direction button is always named **Sort direction**; its description says the current direction, or that a
  column must be chosen first. `defaultSort` (a column key and a direction) sets the first order, and a column's `firstSort` (`ascend` or `descend`) is the direction its header applies first; numeric columns usually start descending. A third press clears the sort.
- **`expandedRow`** shows behind a "Show details" button (`aria-expanded`) in both layouts.
- **`summary(rows)`** is plain content (a footer row in the table layout, a block under the rows), no longer a set of antd table rows.
- **Text wraps.** Nothing is cut with an ellipsis; long names and unbroken words break. Technical ids belong in a `detail` field.
- `width`, `actionsColumnWidth` and `className` on a column are accepted and ignored; `LARI_TABLE_SCROLL_PROPS` stays exported,
  deprecated, for a screen that still renders a raw antd `Table`.

## Search, filter and page in the URL

A list that sets `stateKey` keeps its search, chip filter and page in the address bar, so a reload, a shared link and the back
button restore it: `<stateKey>.q`, `<stateKey>.filter` and `<stateKey>.page` (page 1 and empty values are left out). Two lists on
one page take two keys (`runs`, `approvals`) and do not touch each other. A new search or filter returns to the first page; a page past
the end is clamped and a filter that is not one of the chips is ignored. Sorting stays in memory.

The design system does not know the host's router. The host wraps the app (or the screen) once and hands over the query string and a
way to write it:

```tsx
const location = useLocation();
const navigate = useNavigate();
<LariUrlStateProvider value={{ search: location.search, onSearchChange: (search) => navigate({ search }, { replace: true }) }}>
  <LariDataTable stateKey="runs" ... />
</LariUrlStateProvider>
```

Replace the history entry instead of pushing one, or every keystroke of the search becomes a back-button stop. Without the prop, or
without the provider, the list keeps its state in memory as before. `LariDataTable.urlState.test.tsx` covers both.

## Catalog lists (Agents, Skills, Prompts)

The three catalog screens share one header, `catalogListHeader` (`features/admin/catalogList.tsx`): the search box, the All / Enabled / Disabled chips and the order by name the list opens with. Free text is cut after one or two lines with the whole of it in a tooltip (`LariClampedText`). The identifier (agent id, skill or prompt key) is not on the row: it is under **Show details**, with a copy button, and the search still finds it where the list searched it before. Row actions are named after the display name ("Edit Reconcile Bank Statement").

## States

- **Loading**: three skeleton rows (`aria-busy`); the shimmer stops with `prefers-reduced-motion`.
- **Empty**: a title, a sentence saying what the list is and one action (`state.empty`). A search or filter with no match says
  "Nothing matches" and offers **Clear filters**.
- **Error**: `role="alert"`, the message and a **Retry** button.
- **Partial**: the rows with a warning above them.

## Accessibility and targets

The record row is a `<ul>` with `aria-current` on the chosen row; the table layout is a real `<table>` with `scope="col"`,
`aria-sort`, and a detail row linked by `aria-controls`; the detail drawer is an antd drawer (`role="dialog"`, focus kept inside, Escape
closes and returns the focus to the title). A title with both `href` and `onOpen` is a link whose box covers the whole record row: a plain click runs `onOpen`, a Ctrl, Cmd, Shift or middle click opens `href` in a new tab, and the row's own links and buttons stay above it (the run history uses it). Every action carries the row name ("Edit Spring launch"), an icon-only button has an
`aria-label`, and a `role="status"` region announces the count when the search or filter changes. Controls are 32 px, and **44 px**
on a coarse pointer or a window up to 768 px (`--lari-dt-target`, one rule in `App.css`).

## Acceptance: no horizontal scroll

Two checks keep the promise.

- `LariDataTable.noHorizontalScroll.test.tsx` (vitest, jsdom, no layout) runs every layout at the container widths a 390, 768, 992,
  1024, 1280 and 1920 px window leaves for a list in a card (300, 672, 604, 636, 892 and 1232 px, plus 320 and 368) with extreme data
  (a 90 character name, a 60 character word, five tags, a 36 character GUID, a nine digit amount). It checks the column budget, that the
  markup has no scroller or fixed width, and that the shipped stylesheet has no `overflow-x`, `max-content`, pinned column or unbreakable
  text outside numbers, dates and actions. It also runs axe on the layouts and on the loading, error and empty states.
- `frontend/apps/gallery/scripts/measure-no-hscroll.mjs` measures the real page in Chrome (Playwright) for the gallery section
  "Lari: DataTable adaptive lists" and the other list sections, at the six window widths and both themes: page overflow, inner
  scrollers (code blocks and charts are the only allowed ones; a table or a list never is), cut controls, elements beyond the window,
  and row actions outside it. `node scripts/measure-no-hscroll.mjs <outDir>` from the gallery folder; the exit code is 1 on any failure.

See also [administration screens](administration.md) and the [frontend contract](index.md).
