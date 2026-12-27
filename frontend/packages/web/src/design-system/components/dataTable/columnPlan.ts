import type { ReactNode } from 'react';

/** How long a column keeps its place when the container narrows: 1 never leaves, 2 and 3 move to the row detail first. */
export type LariColumnPriority = 1 | 2 | 3;

/** Where a field goes in the record row. `detail` fields are shown only in the row detail or the detail panel. */
export type LariColumnRole = 'title' | 'status' | 'meta' | 'detail';

export type LariColumnKind = 'text' | 'money' | 'number' | 'date' | 'status' | 'actions';

export type LariTableLayout = 'auto' | 'rows' | 'table';

/** The structural shape the planner needs from a `LariDataTableColumn`. */
export interface PlannableColumn {
  header: string;
  kind?: LariColumnKind;
  role?: LariColumnRole;
  priority?: LariColumnPriority;
  minWidth?: number;
  sortValue?: unknown;
}

export interface ResolvedColumn<C extends PlannableColumn> {
  column: C;
  index: number;
  /** `actions` is a column the caller rendered itself (legacy `kind: 'actions'`); it goes to the actions zone. */
  role: LariColumnRole | 'actions';
  priority: LariColumnPriority;
  /** Pixels the column needs in the table layout before it moves to the detail. */
  minWidth: number;
}

/** Preferred widths by kind: the budget the table layout spends, not a CSS width. */
export const KIND_MIN_WIDTH: Record<LariColumnKind, number> = {
  text: 160,
  money: 112,
  number: 96,
  date: 112,
  status: 96,
  actions: 92,
};

/** Width reserved for the detail toggle column of the table layout. */
export const EXPAND_COLUMN_WIDTH = 44;

/** Container width tiers (pixels) the layouts react to. See the design: 520 / 860 / 960. */
export const TIER_SM_MIN = 520;
export const TIER_MD_MIN = 860;
export const TIER_LG_MIN = 960;

export type LariWidthTier = 'xs' | 'sm' | 'md' | 'lg';

export function tierFor(width: number): LariWidthTier {
  if (width < TIER_SM_MIN) return 'xs';
  if (width < TIER_MD_MIN) return 'sm';
  if (width < TIER_LG_MIN) return 'md';
  return 'lg';
}

/** Pixels a record-row meta column needs beside the title, the status and the actions before the row falls back to two lines. */
export const ROW_META_MIN_WIDTH = 120;
/** Pixels the title, the status and the actions zones of a record row need beside its meta columns. */
export const ROW_FIXED_ZONES_WIDTH = 400;
/** Below this container width the fields of a record row go under the title. */
export const ROW_ONE_LINE_MIN_WIDTH = 900;

/**
 * The tier of the record-row layout. The one-line zoned row (md and lg) needs room for every meta column, so a list with many
 * fields keeps the two-line row (sm) until the container is wide enough for its own column count.
 */
export function rowsTierFor(width: number, metaCount: number): LariWidthTier {
  const tier = tierFor(width);
  if ((tier === 'md' || tier === 'lg') && (width < ROW_ONE_LINE_MIN_WIDTH || ROW_FIXED_ZONES_WIDTH + metaCount * ROW_META_MIN_WIDTH > width)) return 'sm';
  return tier;
}

const STATUS_HEADER = /^(status|state)$/i;

/**
 * Gives every column a role and a priority. Explicit `role`/`priority` always win; the rest is derived from `kind`, so a call
 * site written before the adaptive layouts existed needs no change:
 * - the first data column is the title (priority 1);
 * - a `status` column, or one headed Status/State, is the status (priority 1);
 * - `money` and `number` are priority 1 when they are the last data column, otherwise 2;
 * - `date` is priority 2;
 * - everything else is a plain field (priority 3).
 */
export function resolveColumns<C extends PlannableColumn>(columns: readonly C[]): ResolvedColumn<C>[] {
  const dataIndexes = columns.map((column, index) => (column.kind === 'actions' ? -1 : index)).filter((index) => index >= 0);
  const firstData = dataIndexes[0];
  const lastData = dataIndexes[dataIndexes.length - 1];
  let titleTaken = columns.some((column) => column.role === 'title');

  return columns.map((column, index) => {
    const minWidth = column.minWidth ?? KIND_MIN_WIDTH[column.kind ?? 'text'];
    if (column.kind === 'actions') {
      return { column, index, role: 'actions', priority: column.priority ?? 1, minWidth: column.minWidth ?? KIND_MIN_WIDTH.actions };
    }
    let role: LariColumnRole = column.role ?? 'meta';
    let priority: LariColumnPriority = column.priority ?? 3;
    if (!column.role) {
      if (!titleTaken && index === firstData) {
        role = 'title';
        titleTaken = true;
      } else if (column.kind === 'status' || STATUS_HEADER.test(column.header.trim())) {
        role = 'status';
      } else if (column.kind === 'money' || column.kind === 'number') {
        role = 'meta';
      }
    }
    if (column.priority === undefined) {
      if (role === 'title' || role === 'status') priority = 1;
      else if (column.kind === 'money' || column.kind === 'number') priority = index === lastData ? 1 : 2;
      else if (column.kind === 'date') priority = 2;
      else priority = 3;
    }
    return { column, index, role, priority, minWidth };
  });
}

/**
 * `auto` picks the numeric table when at least half of the data columns are money, number or date (values compared across
 * rows) and the record row otherwise. A `detail` configuration always means the record row plus the detail panel.
 */
export function chooseLayout<C extends PlannableColumn>(
  layout: LariTableLayout,
  columns: readonly C[],
  hasDetail: boolean,
): 'rows' | 'table' {
  if (layout === 'rows' || layout === 'table') return layout;
  if (hasDetail) return 'rows';
  const data = columns.filter((column) => column.kind !== 'actions');
  if (data.length === 0) return 'rows';
  const numeric = data.filter((column) => column.kind === 'money' || column.kind === 'number' || column.kind === 'date').length;
  return numeric * 2 >= data.length ? 'table' : 'rows';
}

export interface ColumnPlan<C extends PlannableColumn> {
  visible: ResolvedColumn<C>[];
  demoted: ResolvedColumn<C>[];
}

/**
 * The column budget of the table layout. Priority 1 columns always stay. The others are added by priority and then by their
 * original order while the sum of their minimum widths still fits in `available`; the first column that does not fit ends the
 * walk, so a narrower container never shows a lower-priority column that a wider priority-first one lost. `reserved` is what the
 * detail toggle and the actions column take.
 */
export function planColumns<C extends PlannableColumn>(
  resolved: readonly ResolvedColumn<C>[],
  available: number,
  reserved = 0,
): ColumnPlan<C> {
  const data = resolved.filter((entry) => entry.role !== 'actions');
  const keep = new Set<ResolvedColumn<C>>(data.filter((entry) => entry.priority === 1 && entry.role !== 'detail'));
  let used = reserved + [...keep].reduce((sum, entry) => sum + entry.minWidth, 0);
  const candidates = data
    .filter((entry) => !keep.has(entry) && entry.role !== 'detail')
    .sort((left, right) => left.priority - right.priority || left.index - right.index);
  for (const entry of candidates) {
    if (used + entry.minWidth > available) break;
    keep.add(entry);
    used += entry.minWidth;
  }
  return {
    visible: data.filter((entry) => keep.has(entry)),
    demoted: data.filter((entry) => !keep.has(entry)),
  };
}

/** The least width the title of a table row may be squeezed to before the table gives way to record rows. */
export const TABLE_TITLE_MIN_WIDTH = 120;

/**
 * True when the table layout can keep its title readable: what is left of `available` after `reserved` (the actions and the toggle)
 * and the other columns it must keep (priority 1) is at least `TABLE_TITLE_MIN_WIDTH`. When it is not, the table would scroll
 * sideways or squeeze the title to a sliver, so the list falls back to record rows.
 */
export function tableFits<C extends PlannableColumn>(
  data: readonly ResolvedColumn<C>[],
  available: number,
  reserved = 0,
): boolean {
  const others = data
    .filter((entry) => entry.role !== 'actions' && entry.role !== 'detail' && entry.role !== 'title' && entry.priority === 1)
    .reduce((sum, entry) => sum + entry.minWidth, 0);
  return available - reserved - others >= TABLE_TITLE_MIN_WIDTH;
}

/** Comparable sort of two `sortValue` results; empty values sort first. */
export function compareSortValues(
  left: string | number | boolean | null | undefined,
  right: string | number | boolean | null | undefined,
): number {
  if (left == null && right == null) return 0;
  if (left == null) return -1;
  if (right == null) return 1;
  if (typeof left === 'string' || typeof right === 'string') return String(left).localeCompare(String(right));
  return Number(left) - Number(right);
}

/** True when a cell would print nothing: such a field is left out of the record row instead of showing an empty label. */
export function isEmptyContent(content: ReactNode): boolean {
  return content === null || content === undefined || content === false || content === '';
}
