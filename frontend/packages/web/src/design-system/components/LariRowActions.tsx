import { Button, Dropdown, Tooltip } from 'antd';
import type { MenuProps } from 'antd';
import { LoadingOutlined, MoreOutlined } from '@ant-design/icons';
import { ReactNode, useId, useMemo, useRef, useState } from 'react';
import { useLariConfirm } from '../hooks/useLariConfirm';
import { t } from '../../i18n';

export interface LariRowActionConfirm {
  title: string;
  description: string;
  /** Label of the confirming button, e.g. "Delete agent". */
  okText: string;
}

export interface LariRowAction {
  key: string;
  /** Action name without the row label, e.g. "Edit". The accessible name becomes "Edit <row label>". */
  label: string;
  /** Icon shown on the inline button. Without it the inline button shows the label as text. */
  icon?: ReactNode;
  /** When it returns a promise, the action shows a spinner and ignores further activations until the promise settles. */
  onClick: () => void | PromiseLike<unknown>;
  /** Shows the spinner for work the caller tracks itself. */
  pending?: boolean;
  /** Destructive action: styled danger and always inside the "More actions" menu, last and separated from the others. */
  danger?: boolean;
  /**
   * Shows the label next to the icon on the inline button. For a decision (Approve, Deny) an icon alone is not enough:
   * the person must read what the control does before choosing it.
   */
  showLabel?: boolean;
  /**
   * Keeps a destructive action inline. Only for a decision that is one of two equal choices (Approve and Deny): a
   * delete or a cancel stays in the menu.
   */
  keepInline?: boolean;
  /** Asks for confirmation (naming the item) before `onClick` runs. */
  confirm?: LariRowActionConfirm;
  disabled?: boolean;
  /** Shown as a tooltip (and announced) when the action is disabled. */
  disabledReason?: string;
  /** Keeps this action inline when the list overflows. Defaults to the first non-destructive action. */
  primary?: boolean;
  /**
   * Marks the action of an item that waits for a decision (an approval, a review). The primary action of such an item
   * renders as one filled button so the person sees what to do; the other actions stay links or ghost buttons.
   * An informational row leaves this off and keeps the quiet link style.
   */
  needsDecision?: boolean;
  /**
   * Overrides how the inline button looks. `filled` is a solid button, `link` the quiet text link or ghost icon button.
   * Without it, the primary action of an item that `needsDecision` is filled and every other action is a link.
   */
  variant?: 'filled' | 'link';
}

export interface LariRowActionsProps {
  actions: LariRowAction[];
  /** Names the row for assistive technology and tooltips: "Edit <rowLabel>", "More actions for <rowLabel>". */
  rowLabel?: string;
  /**
   * Maximum number of controls rendered inline. When there are more actions
   * than this, the primary one(s) stay inline and the rest move into a
   * "More actions" menu, which counts as one control. A destructive action is
   * never inline: it always lives in the menu, so a delete is never one stray
   * click away. Defaults to 2.
   */
  max?: number;
}

const DEFAULT_MAX = 2;

/** Filled only for the primary action of an item awaiting a decision, unless the host sets `variant`. */
export function isFilledRowAction(action: LariRowAction): boolean {
  if (action.variant) return action.variant === 'filled';
  return Boolean(action.needsDecision && action.primary && !action.danger);
}

function splitActions(actions: LariRowAction[], max: number) {
  // A destructive action never stands next to the others (it is always in the menu), unless it is one half of a decision.
  const menuOnly = actions.filter((action) => action.danger && !action.keepInline);
  const candidates = actions.filter((action) => !(action.danger && !action.keepInline));
  if (menuOnly.length === 0 && candidates.length <= max) return { inline: candidates, overflow: [] as LariRowAction[] };
  const slots = Math.max(1, max - 1);
  const preferred = [
    ...candidates.filter((action) => action.primary),
    ...candidates.filter((action) => !action.primary && action.keepInline),
    ...candidates.filter((action) => !action.primary && !action.keepInline),
  ].slice(0, slots);
  const inline = candidates.filter((action) => preferred.includes(action));
  return { inline, overflow: [...candidates.filter((action) => !preferred.includes(action)), ...menuOnly] };
}

/**
 * The actions of one table row: an inline primary action, further actions in
 * a "More actions" menu, destructive actions last and separated, an optional
 * confirmation that names the item, and a tooltip explaining disabled actions.
 */
export function LariRowActions({ actions, rowLabel, max = DEFAULT_MAX }: LariRowActionsProps) {
  const { confirm } = useLariConfirm();
  const baseId = useId();
  const name = rowLabel?.trim();
  // The ref blocks a second activation before the state update is rendered.
  const runningRef = useRef(new Set<string>());
  const [running, setRunning] = useState<ReadonlySet<string>>(new Set());
  const { inline, overflow } = useMemo(() => splitActions(actions, Math.max(1, max)), [actions, max]);

  if (actions.length === 0) return null;

  const fullName = (action: LariRowAction) => (name ? `${action.label} ${name}` : action.label);

  const isPending = (action: LariRowAction) => Boolean(action.pending) || running.has(action.key);

  const run = async (action: LariRowAction) => {
    if (action.disabled || action.pending || runningRef.current.has(action.key)) return;
    if (action.confirm) {
      const accepted = await confirm(action.confirm.description, {
        title: action.confirm.title,
        confirmLabel: action.confirm.okText,
        danger: action.danger ?? true,
      });
      if (!accepted || runningRef.current.has(action.key)) return;
    }
    const result = action.onClick();
    if (typeof result?.then !== 'function') return;
    runningRef.current.add(action.key);
    setRunning(new Set(runningRef.current));
    try {
      await result;
    } finally {
      runningRef.current.delete(action.key);
      setRunning(new Set(runningRef.current));
    }
  };

  const renderInline = (action: LariRowAction, index: number) => {
    const accessibleName = fullName(action);
    const reasonId = action.disabled && action.disabledReason ? `${baseId}-${index}-reason` : undefined;
    const pending = isPending(action);
    const filled = isFilledRowAction(action);
    const button = (
      <Button
        type={filled ? 'primary' : action.icon ? 'text' : 'link'}
        size="small"
        danger={action.danger}
        icon={action.icon}
        loading={pending}
        aria-busy={pending ? true : undefined}
        className={[
          'lari-row-actions__button',
          action.showLabel || (filled && !action.icon) ? 'lari-row-actions__button--labelled' : '',
          filled ? 'lari-row-actions__button--filled' : '',
          action.disabled ? 'lari-row-actions__button--disabled' : '',
        ].filter(Boolean).join(' ')}
        aria-label={accessibleName}
        aria-disabled={action.disabled ? true : undefined}
        aria-describedby={reasonId}
        title={reasonId || action.showLabel ? undefined : accessibleName}
        onClick={(event) => {
          event.stopPropagation();
          void run(action);
        }}
      >
        {action.icon && !action.showLabel ? null : action.label}
      </Button>
    );
    // Enabled actions carry the full name as a native tooltip (title); a disabled action with a
    // reason gets a themed tooltip that explains why instead, announced through aria-describedby.
    // The tooltip wrapper is always there so that becoming disabled does not remount a focused button.
    return (
      <>
        <Tooltip title={reasonId ? action.disabledReason : undefined} trigger={['hover', 'focus']}>{button}</Tooltip>
        {reasonId ? <span id={reasonId} className="sr-only">{action.disabledReason}</span> : null}
      </>
    );
  };

  const hasPrimaryGroup = inline.some((action) => !action.danger);
  const items: MenuProps['items'] = [];
  overflow.forEach((action, index) => {
    if (action.danger && index > 0 && !overflow[index - 1].danger) {
      items.push({ type: 'divider', key: `divider-${action.key}` });
    }
    const reasonId = action.disabled && action.disabledReason ? `${baseId}-menu-${index}-reason` : undefined;
    const pending = isPending(action);
    // A disabled menu item takes neither hover help nor keyboard focus everywhere, so its reason is printed under the label.
    const label: ReactNode = reasonId ? (
      <span>
        {action.label}
        <span id={reasonId} className="lari-row-actions__reason" aria-hidden="true">{action.disabledReason}</span>
      </span>
    ) : action.label;
    items.push({
      key: action.key,
      label,
      icon: pending ? <LoadingOutlined aria-hidden /> : action.icon,
      danger: action.danger,
      disabled: action.disabled || pending,
      ...(reasonId ? { 'aria-describedby': reasonId } : {}),
    });
  });

  const moreLabel = name ? t('More actions for {name}', { name }) : t('More actions');
  const overflowPending = overflow.some(isPending);
  const firstDangerInline = inline.findIndex((action) => action.danger);

  return (
    <span
      className="lari-row-actions"
      onClick={(event) => event.stopPropagation()}
      onKeyDown={(event) => event.stopPropagation()}
    >
      {inline.map((action, index) => (
        <span key={action.key} className="lari-row-actions__item">
          {index === firstDangerInline && hasPrimaryGroup
            ? <span className="lari-row-actions__separator" role="separator" aria-orientation="vertical" />
            : null}
          {renderInline(action, index)}
        </span>
      ))}
      {overflow.length > 0 ? (
        <Dropdown
          trigger={['click']}
          menu={{
            items,
            onClick: ({ key }) => {
              const action = overflow.find((candidate) => candidate.key === key);
              if (action) void run(action);
            },
          }}
        >
          <Button
            type="text"
            size="small"
            icon={overflowPending ? <LoadingOutlined aria-hidden /> : <MoreOutlined aria-hidden />}
            aria-busy={overflowPending ? true : undefined}
            className="lari-row-actions__button"
            aria-label={moreLabel}
            aria-haspopup="menu"
            title={moreLabel}
          />
        </Dropdown>
      ) : null}
    </span>
  );
}
