import { useEffect, useState } from 'react';
import { Typography } from 'antd';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { ApiRequestError } from '../../services/http/apiError';
import { LariAlert, LariDataTable } from '../../design-system/components';
import { toolDisplay } from '../../utils/toolName';
import { msg, t } from '../../i18n';

export interface AgentProblem {
  agentId: string;
  category: string;
  toolName?: string | null;
  summary: string;
  count: number;
  firstSeenAt: string;
  lastSeenAt: string;
}

const CATEGORY_LABELS: Record<string, string> = {
  tool: msg('Broken tool'),
  data: msg('Missing or wrong data'),
  instruction: msg('Unclear instruction'),
  permission: msg('Missing permission'),
  other: msg('Other'),
};

/**
 * The problems assistants reported, grouped by the server. `absent` is true on a server without the list, or for a person who
 * may not read it, so the screen offers no tab for it.
 */
export function useAgentProblems(enabled: boolean) {
  const requestJson = useApiRequest();
  const [reports, setReports] = useState<AgentProblem[] | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [absent, setAbsent] = useState(false);

  useEffect(() => {
    if (!enabled) return;
    let active = true;
    requestJson('/api/admin/agent-problems?limit=500')
      .then((data) => {
        if (!active) return;
        if (Array.isArray(data)) setReports([...(data as AgentProblem[])].sort((a, b) => Date.parse(b.lastSeenAt) - Date.parse(a.lastSeenAt)));
        else setAbsent(true);
      })
      .catch((error) => {
        if (!active) return;
        const status = error instanceof ApiRequestError ? error.status : undefined;
        if (status === 404 || status === 403) setAbsent(true);
        else setProblem(error instanceof Error ? error.message : t('Failed to load the reported problems.'));
      });
    return () => { active = false; };
  }, [enabled, requestJson]);

  return { reports, problem, absent: !enabled || absent };
}

export function AgentProblemsList({ reports, problem, agentName }: {
  reports: AgentProblem[] | null;
  problem: string | null;
  agentName: (agentId: string) => string;
}) {
  const { formatDate, formatNumber } = useAdminFormatters();
  if (problem) return <LariAlert tone="error">{problem}</LariAlert>;
  return (
    <LariDataTable
      items={reports ?? []}
      loading={reports === null}
      getKey={(row) => [row.agentId, row.category, row.toolName ?? '', row.summary].join('|')}
      emptyState={<span className="empty-state">{t('No assistant has reported a problem.')}</span>}
      columns={[
        { header: t('Assistant'), render: (row) => agentName(row.agentId) },
        {
          header: t('Problem'),
          render: (row) => (
            <>
              <Typography.Paragraph className="lari-u-margin-0">{row.summary}</Typography.Paragraph>
              <Typography.Text type="secondary">
                {t(CATEGORY_LABELS[row.category] ?? CATEGORY_LABELS.other)}
                {row.toolName ? ` · ${toolDisplay(row.toolName).label}` : ''}
              </Typography.Text>
            </>
          ),
        },
        { header: t('Times'), kind: 'number', render: (row) => formatNumber(row.count) },
        { header: t('Last seen'), render: (row) => formatDate(row.lastSeenAt) },
      ]}
    />
  );
}
