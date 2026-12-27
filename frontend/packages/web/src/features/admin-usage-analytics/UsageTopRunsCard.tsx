import { useEffect, useState } from 'react';
import { Button, Typography } from 'antd';
import { useApiRequest } from '../../hooks/useApiRequest';
import { ApiRequestError } from '../../services/http/apiError';
import { LariAdminCard, LariAlert, LariMoney } from '../../design-system/components';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { t } from '../../i18n';
import { useShowTests } from '../../utils/showTests';
import { isTestName } from '../../utils/testData';

interface CostPart { modelCost: number; mediaCost: number }
interface RunCost extends CostPart { runId: string; agentId?: string | null; cost: number; unpricedRecords: number }
interface RunsReport {
  currency: string;
  runs: RunCost[];
  otherRuns?: CostPart & { cost: number };
  withoutRun?: CostPart & { cost: number };
  truncated?: boolean;
}

const SHOWN = 10;

/** The runs of the period that cost the most, with what the list leaves out added up below it. */
export function UsageTopRunsCard({ since, until, agentName, onOpenRun }: {
  /** Days as YYYY-MM-DD. */
  since: string;
  until: string;
  agentName: (agentId?: string | null) => string;
  onOpenRun?: (runId: string) => void;
}) {
  const requestJson = useApiRequest();
  const [report, setReport] = useState<RunsReport | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [showTests] = useShowTests();

  useEffect(() => {
    let active = true;
    setReport(null);
    setProblem(null);
    const query = new URLSearchParams({ since: `${since}T00:00:00Z`, until: `${until}T23:59:59Z`, limit: String(SHOWN) });
    requestJson(`/api/admin/analytics/usage/runs?${query.toString()}`)
      .then((data) => { if (active && Array.isArray((data as RunsReport | null)?.runs)) setReport(data as RunsReport); })
      .catch((error) => {
        // A server without the route (404) or a person without the permission (403) sees no section at all.
        const status = error instanceof ApiRequestError ? error.status : undefined;
        if (active && status !== 404 && status !== 403) setProblem(error instanceof Error ? error.message : t('Failed to load the runs.'));
      });
    return () => { active = false; };
  }, [since, until, requestJson]);

  if (!report && !problem) return null;
  // A test run leaves the list, not the money: its cost joins the other runs, so the figures still add up.
  const runs = (report?.runs ?? []).filter((row) => showTests || !isTestName(agentName(row.agentId)));
  // Runs of the same assistant read as one line, with their sum; it opens the most expensive of them.
  const groups = runs.reduce<Array<RunCost & { name: string; times: number }>>((lines, row) => {
    const name = agentName(row.agentId);
    const line = lines.find((candidate) => candidate.name === name);
    if (!line) lines.push({ ...row, name, times: 1 });
    else {
      line.times += 1;
      line.modelCost += row.modelCost;
      line.mediaCost += row.mediaCost;
      line.cost += row.cost;
    }
    return lines;
  }, []);
  const others = (report?.otherRuns?.cost ?? 0) + (report?.runs ?? []).filter((row) => !runs.includes(row)).reduce((sum, row) => sum + row.cost, 0);
  return (
    <LariAdminCard title={t('Most expensive runs')} description={t('The runs of the period that cost the most, models and media together.')}>
      {problem && <LariAlert tone="error">{problem}</LariAlert>}
      {report && (
        <>
          {report.truncated && <LariAlert tone="warning">{t('The period has more records than can be read at once: only the oldest ones are counted. Choose a shorter period.')}</LariAlert>}
          <LariDataTable
            items={groups}
            getKey={(row) => row.runId}
            emptyState={<span className="empty-state">{t('No run cost anything in this period.')}</span>}
            columns={[
              { header: t('Assistant'), render: (row) => <><span>{row.name}</span>{row.times > 1 ? ` ×${row.times}` : ''} · <LariMoney amount={row.cost} currency={report.currency} /></> },
              { header: t('Model cost'), kind: 'money', render: (row) => <LariMoney amount={row.modelCost} currency={report.currency} /> },
              { header: t('Media cost'), kind: 'money', render: (row) => <LariMoney amount={row.mediaCost} currency={report.currency} /> },
              { header: t('Total'), kind: 'money', render: (row) => <LariMoney amount={row.cost} currency={report.currency} /> },
              ...(onOpenRun ? [{ header: t('Run'), render: (row: RunCost) => <Button type="link" className="lari-u-padding-0" onClick={() => onOpenRun(row.runId)}>{t('Open')}</Button> }] : []),
            ]}
          />
          {others > 0 && (
            <Typography.Paragraph type="secondary">{t('All other runs:')} <LariMoney amount={others} currency={report.currency} /></Typography.Paragraph>
          )}
          {(report.withoutRun?.cost ?? 0) > 0 && (
            <Typography.Paragraph type="secondary">{t('Cost outside any run:')} <LariMoney amount={report.withoutRun!.cost} currency={report.currency} /></Typography.Paragraph>
          )}
        </>
      )}
    </LariAdminCard>
  );
}
