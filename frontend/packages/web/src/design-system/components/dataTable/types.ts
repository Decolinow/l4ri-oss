import type { ReactNode } from 'react';
import type { LariHeadingLevel } from '../LariAdminCard';
import type { LariRowAction } from '../LariRowActions';
import type { LariColumnKind, LariColumnPriority, LariColumnRole, LariTableLayout, LariWidthTier } from './columnPlan';

export type LariDataTableColumnKind = LariColumnKind;

export interface LariDataTableColumn<T> {
  header: string;
  render: (item: T) => ReactNode;
  className?: string;
  key?: string;
  /** When provided, enables real sorting using this comparable value. Every sortable column is listed in "Sort by". */
  sortValue?: (item: T) => string | number | boolean | null | undefined;
  align?: 'left' | 'right' | 'center';
  /** Kept for compatibility. The layouts size columns themselves; use `minWidth` to change the budget of a column. */
  width?: number | string;
  /**
   * Column preset. `money` and `number` right-align with tabular numerals, `date` never wraps, `status` is the record
   * status, and `actions` marks a column whose renderer holds the row's own controls. Columns without a kind render as plain
   * fields. The kind also drives the default priority (see `priority`).
   */
  kind?: LariDataTableColumnKind;
  /** Pixels the column needs in the table layout before it moves to the row detail. Defaults to a value for the `kind`. */
  minWidth?: number;
  /**
   * Where the field goes in the record row: `title`, `status`, `meta` (a label/value pair) or `detail` (only in the row detail
   * and the detail panel). Derived when omitted: the first column is the title, a status column is the status, the rest are `meta`.
   */
  role?: LariColumnRole;
  /** 1 never leaves the table layout; 2 and 3 move to the row detail first. Derived from `kind` when omitted. */
  priority?: LariColumnPriority;
  /** The direction of the first click on the sortable header. Defaults to ascending; a column of amounts usually reads best from the largest. */
  firstSort?: 'ascend' | 'descend';
}

export interface LariDataTableRowTitle {
  text: string;
  subtitle?: ReactNode;
  /** Short labels shown next to the title (a kind, an environment). */
  chips?: string[];
  /**
   * Makes the title a link. With `onOpen` as well, the link covers the whole row: a plain click runs `onOpen` (in-app
   * navigation) and a modified or middle click opens `href` in a new tab.
   */
  href?: string;
  /** Makes the title a button that opens the entity. Runs after `onSelect`. */
  onOpen?: () => void;
}

export interface LariDataTableDetail<T> {
  render: (item: T) => { title: string; fields: [label: string, value: ReactNode][] };
  /** Shown in the docked panel while no row is selected. */
  emptyHint?: string;
  /** Heading level of the docked panel's title; the size stays the same. Defaults to 2, a section under the page title. */
  headingLevel?: LariHeadingLevel;
}

export interface LariDataTableChipFilter<T> {
  label: string;
  get: (item: T) => string;
  options: { value: string; label: string }[];
}

export interface LariDataTableGroupBy<T> {
  get: (item: T) => string;
  label: (key: string) => string;
  /** Each group header opens and closes its rows. All start open, and a search opens them again so no match stays hidden. */
  collapsible?: boolean;
}

export interface LariDataTableState {
  /** `partial` shows the rows with a warning above them. */
  status: 'ready' | 'loading' | 'error' | 'partial';
  onRetry?: () => void;
  error?: string;
  empty?: { title: string; description?: string; action?: { label: string; onClick: () => void } };
}

export interface LariDataTableProps<T> {
  newLabel?: string;
  onNew?: () => void;
  /**
   * Secondary toolbar controls (import, refresh) rendered before the primary
   * "new" button. Keep them default or link buttons: the toolbar has one primary action.
   */
  toolbarExtra?: ReactNode;
  /**
   * Filter controls (a status select, a date range) shown in the toolbar between the search and the sort, so the search, the
   * filters, the sort and the actions share one line.
   */
  filters?: ReactNode;
  canCreate?: boolean;
  items: T[];
  getKey: (item: T) => string;
  columns: LariDataTableColumn<T>[];
  onEdit?: (item: T) => void;
  onSelect?: (item: T) => void;
  isActive?: (item: T) => boolean;
  onDelete?: (item: T) => void;
  canDelete?: (item: T) => boolean;
  canEdit?: (item: T) => boolean;
  /**
   * Names a row for its action buttons. When provided, the edit and delete
   * buttons read "Edit <label>" and "Delete <label>" (accessible name and
   * tooltip) so they are distinguishable from row to row. Without it they stay
   * plain "Edit" and "Delete". It also names the row for the list's own controls.
   */
  getRowLabel?: (item: T) => string;
  /**
   * Extra per-row actions, rendered after Edit and before Delete. Together with `onEdit`/`onDelete` they follow the
   * LariRowActions rules (one inline primary action, the rest in a menu, danger last).
   */
  rowActions?: (item: T) => LariRowAction[];
  /**
   * Secondary details of a row (rarely used prices, long notes) shown behind a "Show details" control, so the main
   * fields stay short. Return `null` for a row with nothing more to show: it gets no control.
   */
  expandedRow?: (item: T) => ReactNode;
  /** Maximum inline controls before the rest move to a menu. Defaults to 2. */
  maxRowActions?: number;
  /** Kept for compatibility; the layouts size the actions zone themselves. */
  actionsColumnWidth?: number;
  emptyState?: ReactNode;
  /** Adds a class to a row, for example to emphasise an overdue item. */
  rowClassName?: (item: T) => string | undefined;
  /** Rendered under the rows (totals, notes); receives the rows currently shown. */
  summary?: (rows: readonly T[]) => ReactNode;
  searchPlaceholder?: string;
  getSearchText?: (item: T) => string;
  /** The search shows only from this many items on. 10 by default; 0 always shows it. */
  searchMinItems?: number;
  pageSize?: number;
  /** Shows the loading state while the collection is fetched. Shorthand for `state={{ status: 'loading' }}`. */
  loading?: boolean;
  /**
   * `compact` renders tighter rows and 32 px controls for dense lists. Inherits the ambient density.
   */
  density?: 'comfortable' | 'compact';
  /** Kept for compatibility: `scroll` is the same as `layout="table"`. No layout scrolls sideways any more. */
  narrowLayout?: 'cards' | 'scroll';
  /**
   * `rows` is the record row (a title, a status, label/value fields and one primary action), `table` is the numeric table whose
   * columns leave by priority, `auto` (the default) picks `table` when at least half of the columns are money, number or date,
   * and `rows` otherwise. Nothing scrolls sideways in any of them.
   */
  layout?: LariTableLayout;
  /** One title for the row, with an optional subtitle and chips. Without it the first column is the title. */
  rowTitle?: (item: T) => LariDataTableRowTitle;
  /** Master-detail: choosing a row shows every field and action in a panel docked from 960 px of container width, a drawer below. */
  detail?: LariDataTableDetail<T>;
  /** Filter chips on one field, with counts. */
  chipFilter?: LariDataTableChipFilter<T>;
  /** The value of `chipFilter` selected when the list first shows, for local state (with `stateKey` in the address bar the address decides). Pressing the chip again clears it. */
  defaultChip?: string;
  /** Groups the record rows under headers; use it for two to six natural groups. */
  groupBy?: LariDataTableGroupBy<T>;
  /** Explicit loading, error, partial and empty states. */
  state?: LariDataTableState;
  /** The sort applied before anyone clicks a header: a column key (or header) and a direction. */
  defaultSort?: { key: string; direction: 'ascend' | 'descend' };
  /**
   * Where the sort control lives. `auto` (the default) shows the toolbar "Sort by" select only where the column headers cannot
   * sort (record rows, or sortable columns that left the table). `multiple` shows the single select whenever two or more
   * columns can be sorted, so a list never asks the reader to find the sort among several header buttons.
   */
  sortSelect?: 'auto' | 'multiple';
  /** What the rows are, for the live count: "3 of 8 campaigns shown". Defaults to "items". */
  itemNoun?: string;
  /** The same noun for exactly one row ("1 campaign"). Derived from `itemNoun` when omitted ("memories" gives "memory"). */
  itemNounSingular?: string;
  /**
   * Keeps the search, the chip filter and the page in the address bar under this prefix (`<stateKey>.q`, `<stateKey>.filter`,
   * `<stateKey>.page`), so a reload, a shared link and the back button restore the list. Give each list on a page its own key. It
   * works when the host wraps the app in `LariUrlStateProvider`; without the prop or the provider the list keeps its state in memory.
   */
  stateKey?: string;
  /** Names the list for assistive technology. */
  'aria-label'?: string;
  /** Forces the container width instead of observing it (tests, documentation). */
  containerWidth?: number;
}

/** What the layout parts share about one row. */
export interface RowContext<T> {
  keyOf: (item: T) => string;
  label: (item: T) => string | undefined;
  titleOf?: (item: T) => LariDataTableRowTitle;
  /** Opens the entity: selects it for the panel, then runs `onSelect`/`onEdit`. Undefined when nothing opens. */
  open?: (item: T) => void;
  opensWithKeyboardOnly: boolean;
  actionsOf: (item: T) => LariRowAction[];
  maxRowActions?: number;
  isActive: (item: T) => boolean;
  rowClassName?: (item: T) => string | undefined;
  expandedRow?: (item: T) => ReactNode;
  tier: LariWidthTier;
}
