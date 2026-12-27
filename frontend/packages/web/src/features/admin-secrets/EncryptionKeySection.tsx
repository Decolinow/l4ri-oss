import { useCallback, useEffect, useRef, useState } from 'react';
import { Button, Space, Typography } from 'antd';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { ApiRequestError } from '../../services/http/apiError';
import { LariAdminCard, LariAlert } from '../../design-system/components';
import { useLariConfirm } from '../../design-system/hooks';
import { t, tn } from '../../i18n';

/** How often a run that is going on is read again. */
export const RECRYPTION_POLL_MS = 1500;

interface Source { source: string; rewritten?: number; unreadable: number; skipped?: number; error?: string | null }
interface Run {
  state: string;
  dryRun: boolean;
  remainingUnderOldKeys: number;
  canRemovePreviousKeys: boolean;
  error?: string | null;
  sources: Source[];
}
interface Status { supported: boolean; latest: Run | null }

const ROUTE = '/api/admin/encryption/recryption';

/**
 * The last step of changing the encryption key: how many stored values still depend on the old one, and writing them again
 * under the current one. Only counts are read; no stored value or key reaches the screen.
 */
export function EncryptionKeySection({ pollMs = RECRYPTION_POLL_MS }: { pollMs?: number }) {
  const requestJson = useApiRequest();
  const { formatNumber } = useAdminFormatters();
  const { confirm } = useLariConfirm();
  const [status, setStatus] = useState<Status | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [starting, setStarting] = useState(false);
  const mounted = useRef(true);

  const load = useCallback(async () => {
    const data = await requestJson(ROUTE) as Status;
    if (mounted.current) setStatus(data);
  }, [requestJson]);

  useEffect(() => {
    mounted.current = true;
    load().catch((error) => {
      // A server without the route, or a person who may not rotate keys, sees no section.
      const code = error instanceof ApiRequestError ? error.status : undefined;
      if (mounted.current && code !== 404 && code !== 403) setProblem(error instanceof Error ? error.message : t('Failed to read the encryption key state.'));
    });
    return () => { mounted.current = false; };
  }, [load]);

  const run = status?.latest ?? null;
  const running = run?.state === 'Running';

  useEffect(() => {
    if (!running) return;
    const timer = window.setTimeout(() => {
      load().catch(() => {
        // Keeps polling: the run goes on in the server whatever one read says.
        if (mounted.current) setStatus((current) => (current ? { ...current } : current));
      });
    }, pollMs);
    return () => window.clearTimeout(timer);
  }, [status, running, pollMs, load]);

  if (!status) return problem ? <LariAlert tone="error">{problem}</LariAlert> : null;
  if (!status.supported) return null;

  const start = async (dryRun: boolean) => {
    setProblem(null);
    setStarting(true);
    try {
      const report = await requestJson(ROUTE, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ dryRun }),
      }) as Run;
      if (mounted.current) setStatus({ supported: true, latest: report });
    } catch (error) {
      if (mounted.current) setProblem(error instanceof Error ? error.message : t('Failed to start.'));
      // A run that another person started is shown from here on.
      await load().catch(() => undefined);
    } finally {
      if (mounted.current) setStarting(false);
    }
  };

  const rewrite = async (count: number) => {
    const accepted = await confirm(t('Write {count} stored values again with the current key? Secrets keep their content; this is recorded in the activity log.', { count: formatNumber(count) }), { confirmLabel: t('Write again'), title: t('Encryption key'), danger: false });
    if (accepted) await start(false);
  };

  const pending = run?.remainingUnderOldKeys ?? 0;
  const unreadable = (run?.sources ?? []).reduce((sum, source) => sum + source.unreadable, 0);
  const written = (run?.sources ?? []).reduce((sum, source) => sum + (source.rewritten ?? 0), 0);
  const failed = run?.error ?? run?.sources.find((source) => source.error)?.error;

  let summary = t('Check how many stored values still depend on an old key. The check writes nothing.');
  if (running) summary = run.dryRun ? t('Checking…') : tn(written, 'Writing again: {count} value done.', 'Writing again: {count} values done.', { count: formatNumber(written) });
  else if (run?.canRemovePreviousKeys) summary = t('No stored value depends on an old key. The old key can be removed from the server configuration.');
  else if (run && pending > 0) summary = tn(pending, '{count} value depends on an old key.', '{count} values depend on an old key.', { count: formatNumber(pending) });
  else if (run) summary = t('The last check could not confirm that the old key can be removed.');

  return (
    <LariAdminCard title={t('Encryption key')} description={t('After the server gets a new encryption key, the values stored with the old one have to be written again.')}>
      <Space orientation="vertical" size="middle" className="lari-u-max-width-100-percent">
        <Typography.Text role="status">{summary}</Typography.Text>
        {problem && <LariAlert tone="error">{problem}</LariAlert>}
        {!running && failed && <LariAlert tone="error">{failed}</LariAlert>}
        {!running && unreadable > 0 && (
          <LariAlert tone="warning">{tn(unreadable, '{count} value could not be read with any configured key. Keep the old keys until it is replaced.', '{count} values could not be read with any configured key. Keep the old keys until they are replaced.', { count: formatNumber(unreadable) })}</LariAlert>
        )}
        <Space wrap>
          <Button loading={starting || (running && run.dryRun)} disabled={running || starting} onClick={() => void start(true)}>{t('Check')}</Button>
          {!running && run && pending > 0 && (
            <Button type="primary" disabled={starting} onClick={() => void rewrite(pending)}>{t('Write again with the current key')}</Button>
          )}
        </Space>
      </Space>
    </LariAdminCard>
  );
}
