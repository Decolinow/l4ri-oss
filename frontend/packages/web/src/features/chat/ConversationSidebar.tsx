import React, { useMemo, useState } from 'react';
import { Archive, ArchiveRestore, MessageSquare, Pencil, Pin, PinOff, Trash2, X } from 'lucide-react';
import { Button, Dropdown, Input } from 'antd';
import { EllipsisOutlined, SearchOutlined } from '@ant-design/icons';
import type { ChatSession } from '../../types';
import { LariLoader } from '../../design-system/components';
import { NewConversationButton } from './NewConversationButton';
import { TruncatedText } from './TruncatedText';
import { agentDisplayName } from '../../utils/agentName';
import { filterSessions, groupSessionsByDay } from './sessionList';
import { t } from '../../i18n';

/** The list of conversations beside the chat: search, the rows grouped by day with their menu, and the archived view. */
export function ConversationSidebar({
  isOpen,
  onClose,
  logoSrc,
  sessions: listed,
  isAutomaticTest,
  sessionsNextOffset,
  showArchived,
  isSessionsLoading,
  isLoadingMoreSessions,
  sessionQuery,
  onQueryChange,
  onToggleArchived,
  onLoadMore,
  currentSessionId,
  isChatBusy,
  busyReason,
  formatTime,
  canStart = true,
  onNewConversation,
  onOpenSession,
  onRename,
  onSetListState,
  onDelete,
}: {
  isOpen: boolean;
  onClose: () => void;
  logoSrc: string;
  sessions: ChatSession[];
  /** Says which conversations an automatic test made; without it there are none. */
  isAutomaticTest?: (session: ChatSession) => boolean;
  /** Where the next page of the list starts, or null when the list is complete. */
  sessionsNextOffset: string | null;
  showArchived: boolean;
  isSessionsLoading: boolean;
  isLoadingMoreSessions: boolean;
  sessionQuery: string;
  onQueryChange: (query: string) => void;
  onToggleArchived: () => void;
  onLoadMore: () => void;
  currentSessionId: string | null;
  /** A run or an approval is in progress: conversations cannot be switched, archived or deleted. */
  isChatBusy: boolean;
  /** Why a new conversation waits, when that is not a run still going. */
  busyReason?: string;
  formatTime: (value: string | undefined) => string;
  /** False for a person who may only read: the button that starts a conversation is not offered. */
  canStart?: boolean;
  onNewConversation: () => void;
  onOpenSession: (sessionId: string) => void;
  onRename: (session: ChatSession, returnFocusTo: HTMLElement | null) => void;
  onSetListState: (sessionId: string, change: { pinned?: boolean; archived?: boolean }) => void;
  onDelete: (sessionId: string) => void;
}) {
  const [showTests, setShowTests] = useState(false);
  const tests = useMemo(() => (isAutomaticTest ? listed.filter(isAutomaticTest) : []), [isAutomaticTest, listed]);
  // The open conversation stays listed, whoever made it.
  const sessions = useMemo(
    () => (showTests || tests.length === 0 ? listed : listed.filter((session) => session.id === currentSessionId || !tests.includes(session))),
    [currentSessionId, listed, showTests, tests],
  );
  const visibleSessions = useMemo(() => filterSessions(sessions, sessionQuery), [sessions, sessionQuery]);
  const sessionGroups = useMemo(() => groupSessionsByDay(visibleSessions), [visibleSessions]);

  return (
    <aside className={isOpen ? 'sidebar sidebar--open' : 'sidebar'}>
        <div className="sidebar__brand">
          <img src={logoSrc} alt="Lari.AI" className="brand-logo" />
          <button
            type="button"
            className="icon-button sidebar__close"
            onClick={onClose}
            aria-label={t('Close menu')}
          >
            <X size={19} />
          </button>
        </div>

        {canStart && <NewConversationButton onClick={onNewConversation} disabled={isChatBusy} reason={busyReason} />}

        <div className="sidebar__section-title">
          <span>{showArchived ? t('Archived conversations') : t('Recent conversations')}</span>
          <span>{sessions.length}{sessionsNextOffset ? '+' : ''}</span>
        </div>

        {sessions.length > 5 && (
          <Input
            allowClear
            className="session-search"
            prefix={<SearchOutlined aria-hidden />}
            placeholder={t('Search conversations')}
            aria-label={t('Search conversations')}
            value={sessionQuery}
            onChange={(event) => onQueryChange(event.target.value)}
          />
        )}

        <nav className="session-list" aria-label={t('Recent conversations')} aria-busy={isSessionsLoading}>
          {isSessionsLoading ? (
            <div className="session-list__empty">
              <LariLoader variant="inline" label={t('Loading conversations…')} delayMs={0} />
            </div>
          ) : sessions.length === 0 ? (
            <div className="session-list__empty">
              <MessageSquare size={18} />
              <p>{showArchived ? t('No archived conversations.') : t('Your conversations will appear here.')}</p>
            </div>
          ) : (
            <div className="session-list__items">
              {visibleSessions.length === 0 && (
                <div className="session-list__empty"><p>{t('No conversation matches "{query}".', { query: sessionQuery.trim() })}</p></div>
              )}
              {sessionGroups.map((group) => (
                <section key={group.label} className="session-group" aria-label={t(group.label)}>
                  <h3 className="session-group__title">{t(group.label)}</h3>
                  {group.sessions.map((session) => {
                    const label = session.title || t('Untitled conversation');
                    return (
                      <div
                        key={session.id}
                        className={currentSessionId === session.id ? 'session-item session-item--active' : 'session-item'}
                      >
                        <a
                          className="session-item__main"
                          href={`/chat/${encodeURIComponent(session.id)}`}
                          aria-current={currentSessionId === session.id ? 'page' : undefined}
                          aria-disabled={isChatBusy ? true : undefined}
                          onClick={(event) => {
                            // A modified click (new tab, new window) keeps the browser's own link behaviour.
                            if (event.metaKey || event.ctrlKey || event.shiftKey || event.altKey || event.button !== 0) return;
                            event.preventDefault();
                            onOpenSession(session.id);
                          }}
                        >
                          <MessageSquare size={15} />
                          <span className="session-item__text">
                            <TruncatedText text={label} />
                            <span className="session-item__meta">
                              {[agentDisplayName(session.agentName), formatTime(session.createdAt)].filter(Boolean).join(' · ')}
                            </span>
                          </span>
                        </a>
                        <Dropdown
                          trigger={['click']}
                          menu={{
                            items: [
                              { key: 'rename', label: t('Rename'), icon: <Pencil size={14} /> },
                              session.pinnedAt
                                ? { key: 'unpin', label: t('Unpin'), icon: <PinOff size={14} /> }
                                : { key: 'pin', label: t('Pin'), icon: <Pin size={14} /> },
                              session.archivedAt
                                ? { key: 'restore', label: t('Restore'), icon: <ArchiveRestore size={14} /> }
                                : { key: 'archive', label: t('Archive'), icon: <Archive size={14} />, disabled: isChatBusy },
                              { key: 'delete', label: t('Delete'), icon: <Trash2 size={14} />, danger: true, disabled: isChatBusy },
                            ],
                            onClick: ({ key }) => {
                              if (key === 'rename') {
                                onRename(session, document.querySelector<HTMLElement>(`[data-session-more="${session.id}"]`));
                              }
                              if (key === 'pin' || key === 'unpin') onSetListState(session.id, { pinned: key === 'pin' });
                              if (key === 'archive' || key === 'restore') onSetListState(session.id, { archived: key === 'archive' });
                              if (key === 'delete') onDelete(session.id);
                            },
                          }}
                        >
                          <button
                            type="button"
                            className="icon-button icon-button--tiny session-item__more"
                            aria-label={t('More actions for {name}', { name: label })}
                            aria-haspopup="menu"
                            data-session-more={session.id}
                          >
                            <EllipsisOutlined aria-hidden />
                          </button>
                        </Dropdown>
                      </div>
                    );
                  })}
                </section>
              ))}
              {sessionsNextOffset && (
                <Button className="session-list__more" onClick={onLoadMore} loading={isLoadingMoreSessions}>
                  {t('Show more conversations')}
                </Button>
              )}
            </div>
          )}
        </nav>

        {tests.length > 0 && (
          <Button type="text" size="small" className="session-list__archived" onClick={() => setShowTests((current) => !current)}>
            {showTests ? t('Hide automatic tests') : t('Show automatic tests')}
          </Button>
        )}
        <Button type="text" size="small" className="session-list__archived" onClick={onToggleArchived}>
          {showArchived ? t('Back to conversations') : t('Show archived')}
        </Button>
      </aside>
  );
}
