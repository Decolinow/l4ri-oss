import React from 'react';
import { Plus } from 'lucide-react';
import { t, msg } from '../../i18n';

export interface NewConversationButtonProps {
  onClick: () => void;
  /** True while a run is in progress or waiting for an approval: the button stays focusable and says why it does nothing. */
  disabled?: boolean;
  /** `full` is the sidebar button (icon and label); `compact` is the icon-only button of the narrow header. */
  variant?: 'full' | 'compact';
  /** Why it does nothing, when that is not a run still going. */
  reason?: string;
}

const BUSY_REASON = msg('Finish or resolve the current run first');

/**
 * Starts a new conversation. The two variants are the same control: a brand-coloured plus chip, and beside it (full) the
 * label. While the chat is busy it uses `aria-disabled` instead of `disabled`, so keyboard and screen reader users can still
 * reach it and hear the reason; the click does nothing.
 */
export function NewConversationButton({ onClick, disabled = false, variant = 'full', reason }: NewConversationButtonProps) {
  const reasonId = React.useId();
  const compact = variant === 'compact';
  const why = reason ?? t(BUSY_REASON);
  return (
    <button
      type="button"
      className={compact ? 'new-chat-button new-chat-button--compact' : 'new-chat-button'}
      onClick={() => { if (!disabled) onClick(); }}
      aria-disabled={disabled || undefined}
      aria-label={compact ? t('New conversation') : undefined}
      aria-describedby={disabled ? reasonId : undefined}
      title={compact ? (disabled ? `${t('New conversation')}. ${why}` : t('New conversation')) : (disabled ? why : undefined)}
    >
      <span className="new-chat-button__icon" aria-hidden="true">
        <Plus size={compact ? 18 : 16} strokeWidth={2.25} />
      </span>
      {!compact && <span className="new-chat-button__label">{t('New conversation')}</span>}
      {disabled && <span className="sr-only" id={reasonId}>{why}</span>}
    </button>
  );
}
