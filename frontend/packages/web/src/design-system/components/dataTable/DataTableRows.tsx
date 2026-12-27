import { Button } from 'antd';
import { DownOutlined } from '@ant-design/icons';
import { Fragment, KeyboardEvent, ReactNode, useId, useLayoutEffect, useRef, useState } from 'react';
import { LariRowActions } from '../LariRowActions';
import { isEmptyContent, type ResolvedColumn } from './columnPlan';
import type { LariDataTableColumn, RowContext } from './types';
import { t } from '../../../i18n';

type Resolved<T> = ResolvedColumn<LariDataTableColumn<T>>;

/** Elements that show or name something without holding any text. */
const WORDLESS_CONTENT = [
  'img', 'svg', 'canvas', 'video', 'audio', 'iframe', 'input', 'select', 'textarea', 'button', 'a[href]', 'hr', 'progress', 'meter',
  '[role]:not([role="presentation"]):not([role="none"])', '[aria-label]', '[title]', '.ant-badge-status-dot', '.ant-badge-dot',
].join(',');

function drawsSomething(node: Node): boolean {
  if (node.nodeType === Node.COMMENT_NODE) return false;
  if (node.textContent?.trim()) return true;
  return node instanceof Element && (node.matches(WORDLESS_CONTENT) || node.querySelector(WORDLESS_CONTENT) !== null);
}

/**
 * A cell value as one line of the record row or of a detail list: text wraps, nothing is cut with an ellipsis. A value that
 * renders nothing to see (an empty element, a component that returns null) shows a dash. The rendered DOM decides, because the
 * React element alone does not say what it draws.
 */
export function FieldValue({ children }: { children: ReactNode }) {
  const valueRef = useRef<HTMLSpanElement>(null);
  const dashRef = useRef<HTMLSpanElement>(null);
  const [blank, setBlank] = useState(false);

  useLayoutEffect(() => {
    const value = valueRef.current;
    if (!value) return undefined;
    const check = () => setBlank(!Array.from(value.childNodes).some((node) => node !== dashRef.current && drawsSomething(node)));
    check();
    // A child may fill or empty itself later without this component rendering again.
    const observer = new MutationObserver(check);
    observer.observe(value, { childList: true, subtree: true, characterData: true });
    return () => observer.disconnect();
  }, [children]);

  return (
    <span ref={valueRef} className="lari-dt-value">
      {children}
      {blank ? <span ref={dashRef} className="lari-dt-value__blank">—</span> : null}
    </span>
  );
}

/** The title of a row: a link or a button that opens the entity, or plain text when nothing opens. */
export function RowTitle<T>({ item, ctx, fallback }: { item: T; ctx: RowContext<T>; fallback: ReactNode }) {
  const titleConfig = ctx.titleOf?.(item);
  const open = ctx.open;

  if (titleConfig) {
    const onOpen = titleConfig.onOpen;
    const control = titleConfig.href && onOpen ? (
      <a
        className="lari-dt-title__control lari-dt-title__control--row"
        href={titleConfig.href}
        onClick={(event) => {
          if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
          event.preventDefault();
          open?.(item);
          onOpen();
        }}
      >
        {titleConfig.text}
      </a>
    ) : titleConfig.href ? (
      <a className="lari-dt-title__control" href={titleConfig.href}>{titleConfig.text}</a>
    ) : (open || titleConfig.onOpen) ? (
      <button
        type="button"
        className="lari-dt-title__control"
        onClick={() => {
          open?.(item);
          titleConfig.onOpen?.();
        }}
      >
        {titleConfig.text}
      </button>
    ) : (
      <span className="lari-dt-title__text">{titleConfig.text}</span>
    );
    return (
      <div className="lari-dt-title">
        <div className="lari-dt-title__line">
          {control}
          {(titleConfig.chips ?? []).map((chip) => <span key={chip} className="lari-dt-chip-label">{chip}</span>)}
        </div>
        {titleConfig.subtitle ? <div className="lari-dt-title__subtitle">{titleConfig.subtitle}</div> : null}
      </div>
    );
  }

  const plain = typeof fallback === 'string' || typeof fallback === 'number';
  if (!open) return <div className="lari-dt-title"><div className="lari-dt-title__line"><span className="lari-dt-title__text">{fallback}</span></div></div>;
  if (plain) {
    return (
      <div className="lari-dt-title">
        <div className="lari-dt-title__line">
          <button type="button" className="lari-dt-title__control" onClick={() => open(item)}>
            {fallback}
          </button>
        </div>
      </div>
    );
  }
  // Rich title content (it may hold its own links): the pointer opens the entity; a selection also gets a keyboard route.
  const keyboard = ctx.opensWithKeyboardOnly;
  return (
    <div className="lari-dt-title">
      <div
        className="lari-dt-title__line lari-dt-title__line--rich"
        role={keyboard ? 'button' : undefined}
        tabIndex={keyboard ? 0 : undefined}
        onClick={() => open(item)}
        onKeyDown={keyboard ? (event: KeyboardEvent<HTMLDivElement>) => {
          if (event.target !== event.currentTarget || (event.key !== 'Enter' && event.key !== ' ')) return;
          event.preventDefault();
          open(item);
        } : undefined}
      >
        {fallback}
      </div>
    </div>
  );
}

export function RowActionsZone<T>({ item, ctx }: { item: T; ctx: RowContext<T> }) {
  const actions = ctx.actionsOf(item);
  if (actions.length === 0) return null;
  return <LariRowActions actions={actions} rowLabel={ctx.label(item)} max={ctx.maxRowActions} />;
}

/** The fields kept out of the row line (detail role, and the columns the table layout demoted) as a definition list. */
export function DetailList<T>({ item, columns }: { item: T; columns: readonly Resolved<T>[] }) {
  const entries = columns
    .map((entry) => ({ entry, content: entry.column.render(item) }))
    .filter(({ content }) => !isEmptyContent(content));
  if (entries.length === 0) return null;
  return (
    <dl className="lari-dt-fields">
      {entries.map(({ entry, content }) => (
        <div key={entry.column.key ?? entry.column.header} className="lari-dt-fields__pair">
          <dt>{entry.column.header}</dt>
          <dd><FieldValue>{content}</FieldValue></dd>
        </div>
      ))}
    </dl>
  );
}

export function useRowToggle() {
  const baseId = useId();
  const [open, setOpen] = useState<ReadonlySet<string>>(new Set());
  const toggle = (key: string) => setOpen((previous) => {
    const next = new Set(previous);
    if (next.has(key)) next.delete(key);
    else next.add(key);
    return next;
  });
  return { open, toggle, idFor: (key: string) => `${baseId}-${key.replace(/[^a-zA-Z0-9_-]/g, '_')}` };
}

/** The most meta columns the stylesheet gives their own track; a longer list wraps inside the zone. */
const MAX_META_TRACKS = 8;

export interface RowsProps<T> {
  rows: readonly T[];
  columns: readonly Resolved<T>[];
  ctx: RowContext<T>;
  ariaLabel?: string;
  group?: { get: (item: T) => string; label: (key: string) => string; collapsible?: boolean };
  /** Number of rows per group over the whole filtered set (for the group header). */
  groupCounts?: ReadonlyMap<string, number>;
}

/** Layout A: the record row. A title, a status, label/value fields and the actions, in one separated list. */
export function DataTableRows<T>({ rows, columns, ctx, ariaLabel, group, groupCounts }: RowsProps<T>) {
  const toggles = useRowToggle();
  const groups = useRowToggle();
  const titleColumn = columns.find((entry) => entry.role === 'title');
  const statusColumns = columns.filter((entry) => entry.role === 'status');
  // A column that says nothing on any row only costs width, so it is left out of the whole list.
  const metaColumns = columns.filter((entry) => entry.role === 'meta'
    && (rows.length === 0 || rows.some((item) => !isEmptyContent(entry.column.render(item)))));
  const detailColumns = columns.filter((entry) => entry.role === 'detail');
  const actionColumns = columns.filter((entry) => entry.role === 'actions');

  /*
   * The zones of every row sit on shared tracks (the list is the grid and each row a subgrid of it), so the status tag, each
   * meta column and the actions start at the same x on every row. A row with no value for a meta column keeps the empty cell
   * instead of pulling the next field to the left; the modifier classes tell the stylesheet how many columns the zone has.
   */
  const listClass = [
    'lari-dt-rows',
    `lari-dt-rows--meta-${Math.min(metaColumns.length, MAX_META_TRACKS)}`,
    statusColumns.length === 0 ? 'lari-dt-rows--no-status' : '',
  ].filter(Boolean).join(' ');

  let lastGroup: string | undefined;
  return (
    <ul className={listClass} aria-label={ariaLabel}>
      {metaColumns.length > 0 && rows.length > 0 ? (
        /*
         * The column names, once, for a list wide enough to read as a table (the stylesheet shows it there and hides the label
         * of each field). The text is drawn from data-label, and each field keeps its own label for assistive technology.
         */
        <li className="lari-dt-head" aria-hidden="true">
          <span className="lari-dt-head__title" data-label={titleColumn?.column.header ?? ''} />
          <span className="lari-dt-head__meta">
            {metaColumns.map((entry) => <span key={entry.column.key ?? entry.column.header} data-label={entry.column.header} />)}
          </span>
        </li>
      ) : null}
      {rows.map((item) => {
        const key = ctx.keyOf(item);
        const groupKey = group?.get(item);
        const header = group && groupKey !== undefined && groupKey !== lastGroup ? (
          <li key={`group-${groupKey}`} role="presentation" className="lari-dt-group">
            {group.collapsible ? (
              <button type="button" className="lari-dt-group__toggle" aria-expanded={!groups.open.has(groupKey)} onClick={() => groups.toggle(groupKey)}>
                <DownOutlined aria-hidden className={groups.open.has(groupKey) ? 'lari-dt-toggle__icon lari-dt-toggle__icon--closed' : 'lari-dt-toggle__icon'} />
                {group.label(groupKey)} <span className="lari-dt-group__count">{groupCounts?.get(groupKey) ?? ''}</span>
              </button>
            ) : (
              <>{group.label(groupKey)} <span className="lari-dt-group__count">{groupCounts?.get(groupKey) ?? ''}</span></>
            )}
          </li>
        ) : null;
        lastGroup = groupKey;
        // For groups the toggle set holds the closed ones.
        if (group?.collapsible && groupKey !== undefined && groups.open.has(groupKey)) return <Fragment key={key}>{header}</Fragment>;

        const meta = metaColumns.map((entry) => ({ entry, content: entry.column.render(item) }));
        const extra = ctx.expandedRow?.(item);
        const hasMore = detailColumns.length > 0 || (extra !== null && extra !== undefined);
        const expanded = toggles.open.has(key);
        const moreId = `${toggles.idFor(key)}-more`;
        const active = ctx.isActive(item);
        const name = ctx.label(item);

        return (
          <Fragment key={key}>
            {header}
            <li
              className={['lari-dt-row', active ? 'lari-dt-row--active lari-data-table__row--active' : '', ctx.rowClassName?.(item) ?? ''].filter(Boolean).join(' ')}
              aria-current={active ? 'true' : undefined}
              data-row-key={key}
            >
              <div className="lari-dt-row__title">
                <RowTitle item={item} ctx={ctx} fallback={titleColumn ? titleColumn.column.render(item) : null} />
              </div>
              {statusColumns.length > 0 ? (
                <div className="lari-dt-row__status">
                  {statusColumns.map((entry) => <Fragment key={entry.column.key ?? entry.column.header}>{entry.column.render(item)}</Fragment>)}
                </div>
              ) : null}
              {meta.length > 0 ? (
                <dl className="lari-dt-row__meta">
                  {meta.map(({ entry, content }) => (isEmptyContent(content) ? (
                    <div key={entry.column.key ?? entry.column.header} className="lari-dt-row__pair lari-dt-row__pair--empty" aria-hidden="true" />
                  ) : (
                    <div key={entry.column.key ?? entry.column.header} className={`lari-dt-row__pair lari-dt-row__pair--${entry.column.kind ?? 'text'}`}>
                      <dt>{entry.column.header}</dt>
                      <dd><FieldValue>{content}</FieldValue></dd>
                    </div>
                  )))}
                </dl>
              ) : null}
              <div className="lari-dt-row__actions">
                {actionColumns.map((entry) => <Fragment key={entry.column.key ?? entry.column.header}>{entry.column.render(item)}</Fragment>)}
                <RowActionsZone item={item} ctx={ctx} />
                {hasMore ? (
                  <Button
                    type="text"
                    size="small"
                    className="lari-dt-toggle"
                    icon={<DownOutlined aria-hidden className={expanded ? 'lari-dt-toggle__icon lari-dt-toggle__icon--open' : 'lari-dt-toggle__icon'} />}
                    aria-expanded={expanded}
                    aria-controls={expanded ? moreId : undefined}
                    aria-label={name
  ? (expanded ? t('Hide details of {name}', { name }) : t('Show details of {name}', { name }))
  : (expanded ? t('Hide details') : t('Show details'))}
                    title={expanded ? t('Hide details') : t('Show details')}
                    onClick={() => toggles.toggle(key)}
                  />
                ) : null}
              </div>
              {expanded ? (
                <div id={moreId} className="lari-dt-row__more">
                  <DetailList item={item} columns={detailColumns} />
                  {extra ? <div className="lari-data-table__expanded">{extra}</div> : null}
                </div>
              ) : null}
            </li>
          </Fragment>
        );
      })}
    </ul>
  );
}

