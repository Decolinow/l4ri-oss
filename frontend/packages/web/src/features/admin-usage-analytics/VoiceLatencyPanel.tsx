import React, { useState } from 'react';
import { Button } from 'antd';
import { LariAdminCard } from '../../design-system/components';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { msg, t } from '../../i18n';
import { clearTimings, readTimings, summarizeTimings } from '../chat/voice/conversation/timings';

/** Each stage with its typical goal in milliseconds. */
const STAGES: Record<string, { label: string; goal: number }> = {
  'voice.vad_end': { label: msg('End of speech noticed'), goal: 600 },
  'voice.stt_final': { label: msg('Speech turned into text'), goal: 1000 },
  'run.first_token': { label: msg('First word of the answer'), goal: 2500 },
  'voice.tts_first_audio': { label: msg('First sentence turned into audio'), goal: 2900 },
  'voice.playback_start': { label: msg('From the end of your speech to the first sound'), goal: 3500 },
  'voice.barge_in': { label: msg('Speech stopped on interruption'), goal: 150 },
};

export function VoiceLatencyPanel() {
  const [timings, setTimings] = useState(readTimings);
  const rows = summarizeTimings(timings);
  const seconds = (ms: number) => t('{value} s', { value: (ms / 1000).toFixed(2) });

  return (
    <LariAdminCard
      title={t('Voice timings')}
      description={t('How long each stage of the voice conversations held in this browser took: half of the times were within "typical" and 95 in 100 within "slow cases". Conversations of other people and devices are not counted.')}
    >
      <LariDataTable
        narrowLayout="scroll"
        items={rows}
        getKey={(row) => row.key}
        emptyState={<span className="empty-state">{t('No voice conversation was measured in this browser yet.')}</span>}
        columns={[
          { header: t('Stage'), minWidth: 200, render: (row) => (STAGES[row.stage] ? t(STAGES[row.stage].label) : row.stage) },
          { header: t('Voice engine'), render: (row) => row.engine },
          { header: t('Measurements'), kind: 'number', render: (row) => row.count },
          { header: t('Typical'), kind: 'number', render: (row) => seconds(row.p50) },
          { header: t('Slow cases'), kind: 'number', render: (row) => seconds(row.p95) },
          { header: t('Goal (typical)'), kind: 'number', render: (row) => (STAGES[row.stage] ? seconds(STAGES[row.stage].goal) : '—') },
        ]}
      />
      {rows.length > 0 && (
        <Button onClick={() => { clearTimings(); setTimings([]); }}>{t('Clear measurements')}</Button>
      )}
    </LariAdminCard>
  );
}
