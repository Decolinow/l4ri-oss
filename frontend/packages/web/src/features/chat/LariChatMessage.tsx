import React, { ReactNode } from 'react';

/** Shared message frame for the chat timeline.
 * The body stays composable so streaming content, tools, delegations and RAG
 * sources can keep their existing behavior while sharing one accessible shell.
 */
export function LariChatMessage({
  role,
  avatar,
  children,
}: {
  role: 'user' | 'assistant' | 'system';
  avatar: ReactNode;
  children: ReactNode;
}) {
  return (
    <article
      className={`message message--${role}`}
      aria-label={role === 'user' ? 'Your message' : role === 'assistant' ? 'Agent response' : 'System message'}
    >
      <div className="message__avatar" aria-hidden="true">
        {avatar}
      </div>
      <div className="message__body">{children}</div>
    </article>
  );
}
