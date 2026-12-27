import React, { useMemo } from 'react';
import { useFrontendHost } from '../../app/frontend/frontendHostContext';
import type { LariChatMessageActionContext } from '../../app/frontend/frontendContracts';
import type { ChatMessage } from '../../types/chat';
import { t } from '../../i18n';
import '../touchTargets.css';

/** The row of module-contributed controls under a finished message; draws nothing when no module adds one. */
export function ChatMessageActions({ message, sessionId }: { message: ChatMessage; sessionId: string | null }) {
  const { registry, context } = useFrontendHost();
  const actions = useMemo(() => registry?.getChatMessageActions(context) ?? [], [registry, context]);
  if (actions.length === 0) return null;

  const actionContext: LariChatMessageActionContext = {
    message: {
      id: message.id,
      role: message.role,
      content: message.content,
      createdAt: message.createdAt,
      runId: message.runId,
      correlationId: message.correlationId,
      agentName: message.agentName,
      toolCalls: message.toolCalls?.map(({ toolName, status, result }) => ({ toolName, status, result })),
    },
    sessionId,
    frontend: context,
  };
  const shown = actions.filter((action) => (action.roles ?? ['assistant']).includes(message.role)
    && (action.visibleWhen?.(actionContext) ?? true));
  if (shown.length === 0) return null;

  return (
    <div className="message__actions" role="group" aria-label={t('Message actions')}>
      {shown.map((action) => <React.Fragment key={action.id}>{action.render(actionContext)}</React.Fragment>)}
    </div>
  );
}
