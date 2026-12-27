import React, { useRef } from 'react';
import { Dropdown, type MenuProps } from 'antd';
import { Archive, Check, MoreHorizontal, Pencil, Plus } from 'lucide-react';
import type { ChatDisplayMode } from '../../app/preferences/userPreferences';
import { t } from '../../i18n';
import './composer.css';

/**
 * The "More actions" menu of the chat header: a new conversation, the name and the archive of the open one, how much of the
 * assistant's steps is shown and, where the host keeps it here, who answers.
 */
export function ChatHeaderMenu({ canStart, isChatBusy, hasConversation, onNewConversation, onRename, onArchive,
  chatDisplayMode, onChatDisplayModeChange, agentChoice, memory, onOpen }: {
  canStart: boolean;
  isChatBusy: boolean;
  /** False on a conversation that was not saved yet: there is nothing to rename or archive. */
  hasConversation: boolean;
  onNewConversation: () => void;
  onRename: (returnFocusTo: HTMLElement | null) => void;
  onArchive: () => void;
  chatDisplayMode: ChatDisplayMode;
  onChatDisplayModeChange: (mode: ChatDisplayMode) => void;
  agentChoice?: { value: string; options: ReadonlyArray<{ value: string; label: string }>; onChange: (value: string) => void } | null;
  /** Keeping this conversation out of the memory; null where the server does not offer it. */
  memory?: { excluded: boolean; onToggle: () => void } | null;
  onOpen?: () => void;
}) {
  const button = useRef<HTMLButtonElement>(null);
  const choice = (selected: boolean, label: string) => ({
    icon: <Check size={14} aria-hidden className={selected ? undefined : 'chat-header__unchecked'} />,
    label: <>{label}{selected && <span className="sr-only">, {t('selected')}</span>}</>,
  });

  const items: NonNullable<MenuProps['items']> = [
    ...(canStart ? [{ key: 'new', label: t('New conversation'), icon: <Plus size={14} />, disabled: isChatBusy }] : []),
    ...(hasConversation ? [{ key: 'rename', label: t('Rename'), icon: <Pencil size={14} /> }] : []),
    {
      type: 'group',
      key: 'steps',
      label: t('Assistant steps'),
      children: [
        { key: 'steps:default', ...choice(chatDisplayMode === 'default', t('Summary')) },
        { key: 'steps:debug', ...choice(chatDisplayMode === 'debug', t('Everything')) },
      ],
    },
    ...(agentChoice ? [{
      type: 'group' as const,
      key: 'agent',
      label: t('Who answers'),
      children: agentChoice.options.map((option) => ({
        key: `agent:${option.value}`,
        disabled: isChatBusy,
        ...choice(option.value === agentChoice.value, option.label),
      })),
    }] : []),
    ...(memory ? [{ key: 'memory', ...choice(memory.excluded, t('Do not remember this conversation')) }] : []),
    ...(hasConversation ? [{ key: 'archive', label: t('Archive'), icon: <Archive size={14} />, disabled: isChatBusy }] : []),
  ];

  return (
    <Dropdown
      trigger={['click']}
      placement="bottomRight"
      onOpenChange={(open) => { if (open) onOpen?.(); }}
      menu={{
        items,
        onClick: ({ key }) => {
          if (key === 'new') onNewConversation();
          if (key === 'rename') onRename(button.current);
          if (key === 'archive') onArchive();
          if (key === 'memory') memory?.onToggle();
          if (key === 'steps:default' || key === 'steps:debug') onChatDisplayModeChange(key === 'steps:debug' ? 'debug' : 'default');
          if (key.startsWith('agent:')) agentChoice?.onChange(key.slice('agent:'.length));
        },
      }}
    >
      <button
        ref={button}
        type="button"
        className="icon-button chat-header__more"
        data-display-mode={chatDisplayMode}
        aria-label={t('Conversation actions')}
        aria-haspopup="menu"
        title={chatDisplayMode === 'debug' ? t('Conversation actions (all steps shown)') : t('Conversation actions')}
      >
        <MoreHorizontal size={20} aria-hidden />
      </button>
    </Dropdown>
  );
}
