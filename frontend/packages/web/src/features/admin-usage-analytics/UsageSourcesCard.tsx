import React, { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { LariAdminCard, LariMoney } from '../../design-system/components';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { LariAlert } from '../../design-system/components/LariAlert';
import { msg, t } from '../../i18n';

interface SourcesCurrency {
  currency: string;
  runs: number;
  noRun: { chat: number; memory: number; rag: number; chunking: number; other: number };
  generation: number;
  whatsApp?: number;
  total: number;
}

interface SourcesReport {
  currencies: SourcesCurrency[];
  rawPurgedBefore?: string | null;
  truncated?: boolean;
}

const SOURCES: readonly { label: string; amount: (row: SourcesCurrency) => number }[] = [
  { label: msg('Runs'), amount: (row) => row.runs },
  { label: msg('Outside runs: chat'), amount: (row) => row.noRun.chat },
  { label: msg('Outside runs: memory'), amount: (row) => row.noRun.memory },
  { label: msg('Outside runs: documents'), amount: (row) => row.noRun.rag },
  { label: msg('Outside runs: chunking'), amount: (row) => row.noRun.chunking },
  { label: msg('Outside runs: other calls'), amount: (row) => row.noRun.other },
  { label: msg('Media generation'), amount: (row) => row.generation },
  { label: msg('WhatsApp messages'), amount: (row) => row.whatsApp ?? 0 },
];

/** "Where the spend comes from": the spend of the shown days split by run, by calls outside runs, by media generation and by WhatsApp messages. */
export function UsageSourcesCard({ since, until }: { since: string; until: string }) {
  const requestJson = useApiRequest();
  const { formatDate } = useAdminFormatters();
  const [report, setReport] = useState<SourcesReport | null>(null);
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    let cancelled = false;
    setReport(null);
    setFailed(false);
    // The same days the report above covers.
    const query = new URLSearchParams({ from: `${since}T00:00:00Z`, to: `${until}T23:59:59Z` });
    requestJson(`/api/admin/analytics/usage/reconciliation?${query.toString()}`)
      .then((body: unknown) => {
        const loaded = body as SourcesReport;
        if (!cancelled && Array.isArray(loaded?.currencies)) setReport(loaded);
      })
      .catch(() => { if (!cancelled) setFailed(true); });
    return () => { cancelled = true; };
  }, [since, until, requestJson]);

  if (!failed && (!report || report.currencies.length === 0)) return null;

  return (
    <LariAdminCard title={t('Where the spend comes from')} description={t('The spend of the period split by runs, calls outside runs, media generation and WhatsApp messages.')}>
      {failed && <LariAlert tone="warning">{t('Could not load where the spend comes from.')}</LariAlert>}
      {report?.rawPurgedBefore && (
        <LariAlert tone="warning">
          {t('Details before {date} were already deleted, so this split is lower than the total above.', { date: formatDate(report.rawPurgedBefore, 'date') })}
        </LariAlert>
      )}
      {report?.truncated && <LariAlert tone="warning">{t('There are too many rows to split them all; narrow the date range.')}</LariAlert>}
      {report?.currencies.some((currency) => currency.whatsApp) && (
        <LariAlert tone="info">{t('WhatsApp messages are counted by whole calendar month.')}</LariAlert>
      )}
      {report?.currencies.map((currency) => (
        <div key={currency.currency} data-testid={`usage-sources-${currency.currency}`}>
          <LariDataTable
            narrowLayout="scroll"
            items={[
              ...SOURCES.map((source) => ({ label: source.label, amount: source.amount(currency) })).filter((row) => row.amount !== 0),
              { label: msg('Total'), amount: currency.total },
            ]}
            getKey={(row) => row.label}
            columns={[
              { header: t('Source'), render: (row) => t(row.label) },
              { header: t('Cost'), kind: 'money', render: (row) => <LariMoney amount={row.amount} currency={currency.currency} /> },
            ]}
          />
        </div>
      ))}
    </LariAdminCard>
  );
}
