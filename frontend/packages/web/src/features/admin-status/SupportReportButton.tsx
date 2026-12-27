import React, { useState } from 'react';
import { Alert, Button, Input, Typography } from 'antd';
import { CopyOutlined } from '@ant-design/icons';
import { useAuth } from '../../app/AuthContext';
import { LariModal } from '../../design-system/components/LariModal';
import { t } from '../../i18n';

const SUPPORT_REPORT_PATH = '/api/admin/system/status/support-report';

/**
 * Copies the support report (Markdown, built by the API from the same sections as this screen, with no secret in it) to the
 * clipboard. A browser that refuses the clipboard gets the text in a read-only box to copy by hand.
 */
export function SupportReportButton() {
  const { apiFetch } = useAuth();
  const [busy, setBusy] = useState(false);
  const [copied, setCopied] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [manualText, setManualText] = useState<string | null>(null);

  const copy = async () => {
    setBusy(true);
    setError(null);
    setCopied(false);
    try {
      const response = await apiFetch(SUPPORT_REPORT_PATH, { headers: { Accept: 'text/markdown' } });
      if (!response.ok) {
        setError(t('The report could not be built (request failed with {status}).', { status: response.status }));
        return;
      }

      const text = await response.text();
      try {
        await navigator.clipboard.writeText(text);
        setCopied(true);
      } catch {
        // The clipboard is optional in embedded browsers and refused without a user gesture: offer the text instead.
        setManualText(text);
      }
    } catch (failure) {
      setError(failure instanceof Error && failure.message ? failure.message : t('The report could not be built.'));
    } finally {
      setBusy(false);
    }
  };

  return (
    <>
      <Button icon={<CopyOutlined aria-hidden />} onClick={() => void copy()} loading={busy}>
        {copied ? t('Copied') : t('Copy support report')}
      </Button>
      {error && <Alert type="error" showIcon title={error} closable onClose={() => setError(null)} />}
      {manualText !== null && (
        <LariModal title={t('Support report')} wide onClose={() => setManualText(null)}>
          <Typography.Paragraph type="secondary">
            {t('Your browser did not allow copying. Select the text below and copy it. It carries no password, key or connection string.')}
          </Typography.Paragraph>
          <Input.TextArea
            readOnly
            aria-label={t('Copyable status text')}
            value={manualText}
            autoSize={{ minRows: 10, maxRows: 24 }}
            onFocus={(event) => event.target.select()}
          />
        </LariModal>
      )}
    </>
  );
}
