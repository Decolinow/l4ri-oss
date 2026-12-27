# Which component for what

One page for choosing a design-system component. Everything below is exported by `@lari/web/ui`; hosts and modules import from there and do not restate these patterns. The longer rules are in [Design consistency](index.md#design-consistency) and [adaptive lists](adaptive-lists.md).

## States

| The screen is... | Use | Not |
| --- | --- | --- |
| Waiting for data, shape of the page known | `LariPageSkeleton` (`card` for the body of a card) | A spinner or a line of text |
| Waiting, nothing to draw | `LariLoader` (`page` for a tab or page, `inline` next to text, `screen` only for the bootstrap) | `Spin` on its own |
| Waiting inside a table body | `LariSkeleton` (the list itself has `loading`) | |
| Failed to load | `LariErrorState` (`retry` for "Retry"; `severity="warning"` for a refusal retrying cannot fix; `error={error}` picks the wording from the cause) | `Alert type="error"` |
| Empty because nothing exists yet | `LariEmptyState` with a `title`, a sentence in `description` and one or two `actions` | antd `Empty` |
| Empty because a filter matched nothing | The list's own state (`LariDataTable` shows "Nothing matches" with "Clear filters") | A second empty component |
| The record does not exist | `LariNotFoundState` (one sentence and the way back; it takes focus and offers no Retry) | `LariErrorState` |
| A paged list has more rows | `LariLoadMoreButton` | A bare button |

Empty-state rule, one line: use `LariEmptyState` for every empty list or panel (the first-use case is its `title`, `description` and `actions`) and never the antd `Empty`.

## Lists, dialogs and notes

| You need | Use |
| --- | --- |
| Any list of records, with search, sort, paging and row actions | `LariDataTable` (a numeric list that is compared by column passes `layout="table"`; `stateKey` keeps search, filter and page in the address) |
| A tiny read-only table inside a card | `LariDataTable` with `layout="table"`; there is no second table component |
| A dialog | `LariModal`; `useLariConfirm` for a yes or no question; `LariDrawer` for a side panel |
| A note, warning or success text | `LariAlert` |
| A section title inside a page, tab or dialog | `LariSectionTitle` (the level follows the page outline) |
| A status | `LariStatusTag` |

Raw antd `Table`, `Modal`, `Empty` and `Spin` stay out of feature code: a guard test in each host fails when one comes back.

## Icons and accessible names

`@ant-design/icons` gives every icon `role="img"` and its file name as the label, so an undecorated icon turns "New skill" into "plus New skill" for a screen reader. Every icon element therefore says which it is: decoration takes `aria-hidden`, an icon that carries information on its own takes an `aria-label`. A guard test (`tests/app/frontend/iconNames.test.mjs`) fails on an icon with neither. A control with only an icon names itself with `aria-label`, and an action repeated on many rows names the record ("Configure Qdrant").

## Navigation icons

`LariNavigationItem.icon` takes one of the `FrontendNavigationIcon` names; each name maps to its own antd icon and a test keeps the icons unique. The 12 names for host modules: `video` (video camera), `audio` (customer service), `production` (play square), `channel` (notification), `agenda` (schedule), `fraud` (safety certificate), `finance` (wallet), `crm` (contacts), `studio` (highlight), `document` (file text), `analytics` (line chart) and `advanced-settings` (control). Older names stay as they were. Modules that today repeat an icon across menu items (`chart` is used by six items) should move to the new names; the repeats are the host's choice, only the name-to-icon map is unique.

## Money, trace and lists (UX pass)

- **Cost.** Show a cost with `LariMoney` or `formatCost` from `useAdminFormatters` / `useFormatters`: the currency's own decimals, `< US$ 0.01` under the smallest unit, and the exact value (`formatCostExact`) with the currency code in a tooltip. Do not build cost text by hand.
- **Run trace.** The page opens on the final response, titles the run by its agent and start time (the run id sits behind "Run id"), and prints the cost once, in the summary strip. A usage event that reports no tokens reads "Not reported".
- **Detail routes with two parents.** A route can name `navigationFallbackRouteIds`; the shell uses the first one with a visible entry when the `navigationRouteId` entry is hidden for the person.
- **Pages the role cannot reach.** The shell asks `findRestrictedRoute` and shows "Not available for your role" instead of "Page not found".
- **`LariDataTable` sort.** With no column chosen, the sort-direction button starts a sort on the first sortable column.
