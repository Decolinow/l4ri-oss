import type { KeyboardEvent, ReactNode } from 'react';
import { LariRowActions, type LariRowAction } from './LariRowActions';

export interface LariListRowField {
  label: string;
  value: ReactNode;
}

export interface LariListRowProps {
  title: ReactNode;
  description?: ReactNode;
  /** Labelled data beside the title; at most three are shown, the rest belongs to the item's own screen. */
  fields?: readonly LariListRowField[];
  actions?: LariRowAction[];
  /** Names the row for its actions: "Approve <rowLabel>". */
  rowLabel?: string;
  maxActions?: number;
  active?: boolean;
  onSelect?: () => void;
}

/**
 * One row of a list in three parts: title and description, labelled data, actions. The parts keep a minimum width and, in a
 * container narrower than 900 px, the data and the actions move under the title instead of running over it.
 */
export function LariListRow({ title, description, fields = [], actions = [], rowLabel, maxActions, active, onSelect }: LariListRowProps) {
  const onKeyDown = (event: KeyboardEvent<HTMLLIElement>) => {
    if (event.key === 'Enter' && event.target === event.currentTarget) onSelect?.();
  };
  return (
    <li
      className={['lari-list-row', active ? 'lari-list-row--active' : '', onSelect ? 'lari-list-row--selectable' : ''].filter(Boolean).join(' ')}
      aria-current={active ? 'true' : undefined}
      tabIndex={onSelect ? 0 : undefined}
      onClick={onSelect}
      onKeyDown={onSelect ? onKeyDown : undefined}
    >
      <div className="lari-list-row__main">
        <div className="lari-list-row__title">{title}</div>
        {description && <div className="lari-list-row__description">{description}</div>}
      </div>
      {fields.length > 0 && (
        <dl className="lari-list-row__fields">
          {fields.slice(0, 3).map((field) => (
            <div key={field.label} className="lari-list-row__field">
              <dt>{field.label}</dt>
              <dd>{field.value}</dd>
            </div>
          ))}
        </dl>
      )}
      {actions.length > 0 && (
        <div className="lari-list-row__actions">
          <LariRowActions actions={actions} rowLabel={rowLabel} max={maxActions} />
        </div>
      )}
    </li>
  );
}

export interface LariListProps {
  /** Names the list for assistive technology. */
  label: string;
  children: ReactNode;
}

/** The container of `LariListRow`; its own width, not the window's, decides when the rows stack. */
export function LariList({ label, children }: LariListProps) {
  return (
    <div className="lari-list">
      <ul className="lari-list__rows" aria-label={label}>{children}</ul>
    </div>
  );
}
