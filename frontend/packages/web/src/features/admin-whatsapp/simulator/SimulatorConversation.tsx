import React, { useEffect, useRef } from 'react';
import { Button, Typography } from 'antd';
import { LinkOutlined } from '@ant-design/icons';
import { t } from '../../../i18n';
import { formatDisplayDate } from '../../../utils/formatting';
import {
  buttonAction,
  statusMark,
  statusWord,
  templateLabel,
  type SimulatedInbound,
  type SimulatedMessage,
} from './simulatorModel';

/** The chat of one fake phone, seen from the phone: what it sent is on the right. */
export function SimulatorConversation({
  phoneId,
  messages,
  busy,
  onSend,
}: {
  phoneId: string;
  messages: SimulatedMessage[];
  busy: boolean;
  onSend: (inbound: SimulatedInbound) => void;
}) {
  const end = useRef<HTMLLIElement>(null);
  const last = messages[messages.length - 1]?.id;
  useEffect(() => {
    end.current?.scrollIntoView?.({ block: 'nearest' });
  }, [last]);

  return (
    <ol className="lari-wasim__chat" aria-label={t('Conversation')} aria-live="polite">
      {messages.length === 0 ? (
        <li className="lari-wasim__empty">{t('No messages yet. Write one below.')}</li>
      ) : null}
      {messages.map((message) => {
        const quoted = message.replyToId ? messages.find((other) => other.id === message.replyToId) : undefined;
        const isTemplate = !message.inbound && message.type === 'template';
        return (
          <li key={message.id} className={`lari-wasim__bubble lari-wasim__bubble--${message.inbound ? 'phone' : 'lari'}`}>
            <Typography.Text strong className="lari-wasim__from">{message.inbound ? t('This phone') : 'Lari'}</Typography.Text>
            {quoted ? <blockquote className="lari-wasim__quote">{quoted.text}</blockquote> : null}
            <div className="lari-wasim__text">
              {isTemplate ? t('Template: {name}', { name: templateLabel(message.text) }) : message.text}
            </div>
            {message.buttons.length > 0 || isTemplate ? (
              <div className="lari-wasim__buttons">
                {message.buttons.map((button) => {
                  const action = buttonAction(message, button, phoneId);
                  return 'href' in action ? (
                    <Button key={button.id} href={action.href} target="_blank" rel="noopener noreferrer" icon={<LinkOutlined aria-hidden />}>
                      {button.title}
                    </Button>
                  ) : (
                    <Button key={button.id} disabled={busy} onClick={() => onSend(action.inbound)}>{button.title}</Button>
                  );
                })}
                {isTemplate ? (
                  <Button
                    disabled={busy}
                    onClick={() => onSend({ phoneId, kind: 'template_button', text: 'Ver pedido', buttonId: 'Ver pedido', replyToId: message.id })}
                  >
                    Ver pedido
                  </Button>
                ) : null}
              </div>
            ) : null}
            <div className="lari-wasim__meta">
              <span>{formatDisplayDate(message.at)}</span>
              {!message.inbound && message.status ? (
                <span className={`lari-wasim__status lari-wasim__status--${message.status}`}>
                  <span aria-hidden="true">{statusMark(message.status)} </span>{statusWord(message.status)}
                </span>
              ) : null}
              {!message.inbound ? (
                <Button
                  type="text"
                  size="small"
                  disabled={busy}
                  aria-label={t('React with a thumbs up')}
                  onClick={() => onSend({ phoneId, kind: 'reaction', text: '👍', replyToId: message.id })}
                >
                  👍
                </Button>
              ) : null}
            </div>
          </li>
        );
      })}
      <li ref={end} aria-hidden="true" />
    </ol>
  );
}
