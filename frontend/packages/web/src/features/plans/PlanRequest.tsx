import React from 'react';
import { Typography } from 'antd';
import { t } from '../../i18n';

/** The words the planner was given, folded: a person reads the title and the result first. */
export function PlanRequest({ text }: { text: string }) {
  return (
    <details className="lari-plan-request">
      <summary>{t('View the original request')}</summary>
      <Typography.Paragraph className="lari-u-white-space-pre-wrap">{text}</Typography.Paragraph>
    </details>
  );
}
