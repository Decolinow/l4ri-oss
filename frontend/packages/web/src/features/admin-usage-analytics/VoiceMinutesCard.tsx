import React, { useEffect, useState } from 'react';
import { Typography } from 'antd';
import { LariAdminCard } from '../../design-system/components';
import { useApiRequest } from '../../hooks/useApiRequest';
import { getLanguage, t } from '../../i18n';
import { VOICE_SETTINGS_PATH, type VoiceSettings } from '../admin-voice/voiceAdminApi';

/** The voice minutes of today, next to the spend: they are not part of its money figures. Hidden without a voice service or access. */
export function VoiceMinutesCard() {
  const requestJson = useApiRequest();
  const [usage, setUsage] = useState<VoiceSettings['usageToday']>(null);

  useEffect(() => {
    requestJson(VOICE_SETTINGS_PATH)
      .then((settings) => setUsage((settings as Partial<VoiceSettings> | null)?.usageToday ?? null))
      .catch(() => undefined);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  if (!usage) return null;
  const shown = (value: number) => new Intl.NumberFormat(getLanguage(), { maximumFractionDigits: 1 }).format(value);
  return (
    <LariAdminCard title={t('Voice today')}>
      <Typography.Text>
        {t('Minutes: {minutes}. People: {people}. The count restarts at midnight (Brasília time).', { minutes: shown(usage.seconds / 60), people: shown(usage.people) })}
      </Typography.Text>
    </LariAdminCard>
  );
}
