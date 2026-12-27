import React, { useEffect, useState } from 'react';
import { useAuth } from '../../app/AuthContext';
import { CONSOLE_NOTICE_KEYS, consoleNoticeOn, registeredConsoleNotices, type ConsoleNotice } from '../../app/preferences/consoleNotices';
import { useUserPreferences } from '../../app/preferences/userPreferences';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { LariSwitchRow } from '../../design-system/components/LariSwitchRow';
import { msg, t } from '../../i18n';
import { WhatsAppNoticeChoices } from './WhatsAppNoticeChoices';
import './preferences.css';

const CONSOLE_LABELS: Record<ConsoleNotice, string> = {
  approvals: msg('Approvals waiting for you'),
  failures: msg('Publications that failed'),
  videoReady: msg('Videos that are ready'),
};

/** Whether the person has a connected WhatsApp number; null while unknown or where the server has no WhatsApp. */
function useWhatsAppConnected(): boolean | null {
  const { apiFetch } = useAuth();
  const [connected, setConnected] = useState<boolean | null>(null);
  useEffect(() => {
    let live = true;
    void (async () => {
      try {
        const response = await apiFetch('/api/me/channels/links');
        if (!response.ok) return;
        const body = (await response.json()) as { channel: string; state: string }[];
        if (live && Array.isArray(body)) setConnected(body.some((link) => link.channel === 'whatsapp' && link.state === 'Active'));
      } catch {
        // The WhatsApp card of the account section reports the failure.
      }
    })();
    return () => { live = false; };
  }, [apiFetch]);
  return connected;
}

/** Preferences > Notices: where each event reaches the person. Every choice is saved as it is made. */
export function NoticePreferencesSection() {
  const [preferences, update] = useUserPreferences();
  const connected = useWhatsAppConnected();
  const kinds = registeredConsoleNotices();

  return (
    <LariAdminCard title={t('Notices')} description={t('What you are told about, and where. E-mail and Telegram do not send these notices.')}>
      <div className="preferences-page__form">
        {kinds.length > 0 && (
          <fieldset className="whatsapp-link whatsapp-link__notices">
            <legend>{t('In the console')}</legend>
            {/* Said once: it holds for every row but the video one, which has its own words. */}
            {kinds.some((kind) => kind !== 'videoReady') && <p>{t('Approvals and failures show as a number beside the menu entry.')}</p>}
            {kinds.map((kind) => (
              <LariSwitchRow
                key={kind}
                label={t(CONSOLE_LABELS[kind])}
                hint={kind === 'videoReady' ? t('A message on the screen you are on.') : undefined}
                checked={consoleNoticeOn(preferences, kind)}
                onChange={(on) => update({ [CONSOLE_NOTICE_KEYS[kind]]: on ? 'on' : 'off' })}
              />
            ))}
          </fieldset>
        )}
        {connected === true && <WhatsAppNoticeChoices />}
        {connected === false && <p>{t('Connect your WhatsApp number under Account and security to receive notices there.')}</p>}
      </div>
    </LariAdminCard>
  );
}
