import { Button, Dropdown, Tooltip } from 'antd';
import type { MenuProps } from 'antd';
import { MoreOutlined } from '@ant-design/icons';
import { ReactNode, useId, useMemo } from 'react';
import { useLariConfirm } from '../hooks/useLariConfirm';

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
  onClick: () => void;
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
  const { inline, overflow } = useMemo(() => splitActions(actions, Math.max(1, max)), [actions, max]);

  if (actions.length === 0) return null;

  const fullName = (action: LariRowAction) => (name ? `${action.label} ${name}` : action.label);

  const run = async (action: LariRowAction) => {
    if (action.disabled) return;
    if (action.confirm) {
      const accepted = await confirm(action.confirm.description, {
        title: action.confirm.title,
        confirmLabel: action.confirm.okText,
        danger: action.danger ?? true,
      });
      if (!accepted) return;
    }
    action.onClick();
  };

  const renderInline = (action: LariRowAction, index: number) => {
    const accessibleName = fullName(action);
    const reasonId = action.disabled && action.disabledReason ? `${baseId}-${index}-reason` : undefined;
    const button = (
      <Button
        type={action.icon ? 'text' : 'link'}
        size="small"
        danger={action.danger}
        icon={action.icon}
        className={[
          'lari-row-actions__button',
          action.showLabel ? 'lari-row-actions__button--labelled' : '',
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
    if (!reasonId) return button;
    return (
      <>
        <Tooltip title={action.disabledReason}>{button}</Tooltip>
        <span id={reasonId} className="sr-only">{action.disabledReason}</span>
      </>
    );
  };

  const hasPrimaryGroup = inline.some((action) => !action.danger);
  const items: MenuProps['items'] = [];
  overflow.forEach((action, index) => {
    if (action.danger && index > 0 && !overflow[index - 1].danger) {
      items.push({ type: 'divider', key: `divider-${action.key}` });
    }
    const label: ReactNode = action.disabled && action.disabledReason
      ? <Tooltip title={action.disabledReason}><span>{action.label}</span></Tooltip>
      : action.label;
    items.push({
      key: action.key,
      label,
      icon: action.icon,
      danger: action.danger,
      disabled: action.disabled,
    });
  });

  const moreLabel = name ? `More actions for ${name}` : 'More actions';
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
            icon={<MoreOutlined />}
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
