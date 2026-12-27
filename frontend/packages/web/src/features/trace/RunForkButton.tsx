import React, { useState } from 'react';
import { Alert, Button, Flex, Input, Typography } from 'antd';
import { RedoOutlined } from '@ant-design/icons';
import { useAuth } from '../../app/AuthContext';
import { LariModal } from '../../design-system/components/LariModal';
import { API_URL } from '../../services/http/api';
import { t } from '../../i18n';
import { friendlyToolName } from './traceProjection';

/** "Redo from here": repeats the run from this step, after the person confirms and may add a correction. */
export function RunForkButton({
  runId,
  fromSequence,
  laterTools,
  onForked,
}: {
  runId: string;
  fromSequence: number;
  /** Tools the original run finished after this step: what they changed stays changed. */
  laterTools: string[];
  onForked?: (runId: string) => void;
}) {
  const { accessToken } = useAuth();
  const [open, setOpen] = useState(false);
  const [message, setMessage] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [started, setStarted] = useState(false);

  const fork = async () => {
    setBusy(true);
    setError(null);
    try {
      const response = await fetch(`${API_URL}/api/lari/runs/${encodeURIComponent(runId)}/fork`, {
        method: 'POST',
        headers: { Authorization: `Bearer ${accessToken}`, 'Content-Type': 'application/json' },
        body: JSON.stringify({ fromSequence, message: message.trim() || null }),
      });
      const body = await response.json().catch(() => null);
      if (!response.ok) {
        setError(response.status === 404
          ? t('Only the person who started a run can redo it.')
          : response.status === 410
            ? t('What this run did up to this step is no longer kept.')
            : t('Could not redo the run from this step.'));
        return;
      }
      setOpen(false);
      setStarted(true);
      onForked?.(body.runId);
    } catch {
      setError(t('Could not redo the run from this step.'));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Flex justify="flex-end">
      <Button type="link" size="small" icon={<RedoOutlined aria-hidden />} disabled={started} onClick={() => setOpen(true)}>
        {t('Redo from here')}
      </Button>
      {open && (
        <LariModal
          title={t('Redo from here')}
          onClose={() => setOpen(false)}
          footer={(
            <Flex justify="flex-end" gap="small">
              <Button onClick={() => setOpen(false)}>{t('Cancel')}</Button>
              <Button type="primary" loading={busy} onClick={() => void fork()}>{t('Redo')}</Button>
            </Flex>
          )}
        >
          <Typography.Paragraph>
            {t('A new run starts in a new conversation, reusing the results up to this step. Every change after it asks for your approval again. The original stays as it is.')}
          </Typography.Paragraph>
          {laterTools.length > 0 && (
            <Alert
              type="warning"
              showIcon
              title={t('What already happened after this step is not undone')}
              description={laterTools.map(friendlyToolName).join(', ')}
            />
          )}
          <Typography.Paragraph>{t('Correction for the agent (optional)')}</Typography.Paragraph>
          <Input.TextArea
            aria-label={t('Correction for the agent (optional)')}
            rows={3}
            value={message}
            onChange={(event) => setMessage(event.target.value)}
          />
          {error && <Alert type="error" showIcon title={error} />}
        </LariModal>
      )}
    </Flex>
  );
}
