import React, { useEffect, useState } from 'react';
import { Button, Tooltip, Typography } from 'antd';
import { CheckOutlined, CopyOutlined } from '@ant-design/icons';
import type { SecurityAuditEntry } from '../../types';
import type { UserLabelSource } from '../../utils/userLabels';
import { describeAuditActor } from './auditActor';
import { t } from '../../i18n';

/** The Actor cell: who did it, cut with an ellipsis (the tooltip has the rest), and a copy button when the text stands in for an id. */
export function AuditActorCell({ entry, users }: { entry: SecurityAuditEntry; users?: readonly UserLabelSource[] | null }) {
  const label = describeAuditActor(entry, users);
  const [copied, setCopied] = useState(false);
  useEffect(() => {
    if (!copied) return undefined;
    const timer = window.setTimeout(() => setCopied(false), 2000);
    return () => window.clearTimeout(timer);
  }, [copied]);

  const text = (
    <Typography.Text
      className="audit-actor__text"
      data-testid="audit-actor"
      type={label.readable ? undefined : 'secondary'}
    >
      {label.text}
    </Typography.Text>
  );
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(label.copyValue as string);
      setCopied(true);
    } catch {
      // The clipboard can be unavailable in an embedded browser: the short id stays in the tooltip.
    }
  };
  return (
    <span className="audit-actor">
      <Tooltip title={label.tooltip ?? label.text}>{text}</Tooltip>
      {label.copyValue ? (
        <Tooltip title={copied ? t('Copied') : t('Copy the user id')}>
          <Button
            type="text"
            size="small"
            aria-label={t('Copy the user id')}
            icon={copied ? <CheckOutlined aria-hidden /> : <CopyOutlined aria-hidden />}
            onClick={(event) => { event.stopPropagation(); void copy(); }}
          />
        </Tooltip>
      ) : null}
    </span>
  );
}
