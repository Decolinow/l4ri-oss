import React from 'react';
import { Typography } from 'antd';
import { t } from '../../../i18n';
import { formatDisplayDate } from '../../../utils/formatting';
import { isRepeat, maskNumbers, resultLabel, stepSummary, type SimulatorStep } from './simulatorModel';

/** What went in and out, newest first, with every number masked. */
export function SimulatorTimeline({ steps }: { steps: SimulatorStep[] }) {
  if (steps.length === 0) return <Typography.Text type="secondary">{t('Nothing has happened yet.')}</Typography.Text>;
  return (
    <ol className="lari-wasim__timeline">
      {steps.map((step, index) => (
        <li key={index}>
          <div className="lari-wasim__step">
            <span>{stepSummary(step)}</span>
            <Typography.Text type={step.result === 'accepted' ? 'secondary' : 'danger'}>
              {isRepeat(steps, index) && step.result === 'accepted' ? t('repeated: ignored') : resultLabel(step.result)}
            </Typography.Text>
          </div>
          <details>
            <summary>{t('Technical detail')} · {formatDisplayDate(step.at)}</summary>
            <pre className="lari-wasim__payload">{maskNumbers(step.payload)}</pre>
          </details>
        </li>
      )).reverse()}
    </ol>
  );
}
