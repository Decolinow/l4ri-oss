import React, { useRef, useState } from 'react';
import { Alert, Select } from 'antd';
import { LariSwitchRow } from '../../../design-system/components/LariSwitchRow';
import { LariAdminCard } from '../../../design-system/components/LariAdminCard';
import { LariFormField } from '../../../design-system/components/LariForm';
import { t, msg } from '../../../i18n';
import { useVoiceSetup } from './useVoiceSetup';
import type { ApiFetch, VoicePreferences } from './voiceClient';

const VOICES = [
  { value: 'pf_dora', label: msg('Dora (female, Portuguese)') },
  { value: 'pm_alex', label: msg('Alex (male, Portuguese)') },
];
const LANGUAGES = [
  { value: 'pt-BR', label: msg('Portuguese (Brazil)') },
  { value: 'en-US', label: msg('English') },
  { value: 'es-ES', label: msg('Spanish') },
  { value: 'auto', label: msg('Detect automatically') },
];
const SPEEDS = [0.8, 0.9, 1, 1.1, 1.25, 1.5];

/** Voice choices of the signed-in person. Draws nothing when the server offers no voice. */
export function VoicePreferencesSection({ apiFetch }: { apiFetch: ApiFetch }) {
  const { setup } = useVoiceSetup(apiFetch);
  return setup ? <VoiceForm apiFetch={apiFetch} initial={setup.preferences} /> : null;
}

function VoiceForm({ apiFetch, initial }: { apiFetch: ApiFetch; initial: VoicePreferences }) {
  const [draft, setDraft] = useState(initial);
  const [outcome, setOutcome] = useState<{ tone: 'success' | 'error'; text: string } | null>(null);
  // Each choice is saved as it is made, like the rest of Preferences; one request at a time, so the last choice wins.
  const latest = useRef(initial);
  const queue = useRef(Promise.resolve());

  const save = async (next: VoicePreferences) => {
    try {
      const response = await apiFetch('/api/lari/voice/preferences', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(next),
      });
      setOutcome(response.ok
        ? { tone: 'success', text: t('Your voice preferences were saved.') }
        : { tone: 'error', text: t('Could not save your voice preferences. Try again.') });
    } catch {
      setOutcome({ tone: 'error', text: t('Could not reach the server. Try again.') });
    }
  };

  const change = (values: Partial<VoicePreferences>) => {
    const next = { ...latest.current, ...values };
    latest.current = next;
    setDraft(next);
    setOutcome(null);
    queue.current = queue.current.then(() => save(next));
  };

  const voices = VOICES.map((voice) => ({ value: voice.value, label: t(voice.label) }));
  if (!VOICES.some((voice) => voice.value === draft.voiceId)) voices.push({ value: draft.voiceId, label: draft.voiceId });
  const toggle = (key: 'readRepliesAloud' | 'sendWithoutReview' | 'replyWithAudioOnChannels', label: string, hint: string) => (
    <LariSwitchRow label={label} hint={hint} checked={draft[key]} onChange={(checked) => change({ [key]: checked })} />
  );

  return (
    <LariAdminCard title={t('Voice')} description={t('How you speak to the assistant and how it speaks to you, on every channel.')}>
      <div className="preferences-page__form">
        <LariFormField label={t('Language you speak')}>
          <Select
            aria-label={t('Language you speak')}
            value={draft.language ?? 'auto'}
            onChange={(value) => change({ language: value === 'auto' ? null : value })}
            options={LANGUAGES.map((entry) => ({ value: entry.value, label: t(entry.label) }))}
          />
        </LariFormField>
        <LariFormField label={t('Voice of the assistant')}>
          <Select aria-label={t('Voice of the assistant')} value={draft.voiceId} onChange={(voiceId) => change({ voiceId })} options={voices} />
        </LariFormField>
        <LariFormField label={t('Speaking speed')}>
          <Select
            aria-label={t('Speaking speed')}
            value={draft.speed}
            onChange={(speed) => change({ speed })}
            options={SPEEDS.map((speed) => ({ value: speed, label: `${speed.toLocaleString()}×` }))}
          />
        </LariFormField>
        {toggle('readRepliesAloud', t('Read answers aloud'), t('Each new answer in the chat plays by itself.'))}
        {toggle('sendWithoutReview', t('Send audio without checking the text'), t('The message goes as soon as it is turned into text.'))}
        {toggle('replyWithAudioOnChannels', t('Also answer with audio on WhatsApp and Telegram'), t('The text is always sent too.'))}
        {outcome && <Alert type={outcome.tone} showIcon message={outcome.text} role={outcome.tone === 'error' ? 'alert' : 'status'} />}
      </div>
    </LariAdminCard>
  );
}
