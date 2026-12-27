import React, { useCallback, useEffect, useRef, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { LariEmptyState as EmptyState, LariLoader } from '../../design-system/components';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { useUsdToBrlRate } from '../../utils/reais';
import { getLanguage } from '../../app/preferences/userPreferences';
import { AdminAgent, BudgetProgress, BudgetProgressReport, UserAccessProfile } from '../../types';
import { budgetAgentLabel, budgetUserLabel, describeBudgetLabel } from './budgetLabel';
import { formatBudgetMoney } from './budgetMoney';
import { Progress, Space, Tooltip } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariAdminCard } from '../../design-system/components';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { msg, t } from '../../i18n';

export default function BudgetProgressPanel({
  agents = [],
  users = [],
  refreshSignal,
  onError,
}: {
  agents?: AdminAgent[];
  users?: UserAccessProfile[];
  refreshSignal?: number;
  onError: (message: string | null) => void;
}) {
  const [report, setReport] = useState<BudgetProgressReport | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const firstRender = useRef(true);
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();

  const load = useCallback(async () => {
    const data = await requestJson('/api/admin/budgets/progress') as BudgetProgressReport;
    setReport(data);
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    load()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [loadFailure.attempt]);

  useEffect(() => {
    if (firstRender.current) {
      firstRender.current = false;
      return;
    }
    load()
      .catch((error) => onError(
        error instanceof Error ? error.message : t('Failed to refresh budget progress.')
      ));
  }, [load, onError, refreshSignal]);

  if (isLoading) {
    return (
      <div className="admin-stack">
        <LariLoader variant="page" delayMs={0} label={t('Loading budget progress...')} />
      </div>
    );
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Budget progress')} onRetry={loadFailure.retry} />;
  }

  if (!report) {
    return null;
  }

  const tenantBudgets = report.budgets.filter((budget) => budget.scope === 'Tenant');
  const userBudgets = report.budgets.filter((budget) => budget.scope === 'User');
  const agentBudgets = report.budgets.filter((budget) => budget.scope === 'Agent');
  const agentIds = Array.from(new Set(agentBudgets.map((budget) => budget.scopeTarget ?? budget.agentId ?? 'unknown')));
  const userIds = Array.from(new Set(userBudgets.map((budget) => budget.userId ?? 'unknown')));
  const hasEstimates = report.budgets.some((budget) => (budget.limitType === 'Tokens' ? budget.estimatedNextCallTokens : budget.estimatedNextCallUsd) != null);

  return (
    <div className="admin-stack">
      <LariAdminCard
        title={<Space><lariIcons.money aria-hidden className="lari-u-font-size-18px" /> {t('Live budget progress')}</Space>}
        description={t('Spend against each active ceiling in the current period.')}
      >
        {report.budgets.length === 0 && (
          <EmptyState>
            {t('No active budgets. Configure a limit in the Budgets list above and it will appear here as soon as runs accumulate spend.')}
          </EmptyState>
        )}

        {tenantBudgets.length > 0 && (
          <div className="budget-progress__group">
            <h3 className="budget-progress__group-title">{t('Organization')}</h3>
            {tenantBudgets.map((budget) => (
              <BudgetProgressRow key={budget.budgetId} budget={budget} agents={agents} users={users} />
            ))}
          </div>
        )}

        {agentIds.map((agentId) => (
          <div className="budget-progress__group" key={`agent-${agentId}`}>
            <h3 className="budget-progress__group-title">
              <Tooltip title={t('Agent id {id}', { id: agentId })}>
                <span>{t('Agent: {name}', { name: budgetAgentLabel(agentId, agents) })}</span>
              </Tooltip>
            </h3>
            {agentBudgets
              .filter((budget) => (budget.scopeTarget ?? budget.agentId ?? 'unknown') === agentId)
              .map((budget) => (
                <BudgetProgressRow key={budget.budgetId} budget={budget} agents={agents} users={users} />
              ))}
          </div>
        ))}

        {userIds.map((userId) => (
          <div className="budget-progress__group" key={userId}>
            <h3 className="budget-progress__group-title">
              <Tooltip title={t('User id {id}', { id: userId })}>
                <span>{budgetUserLabel(userId, users)}</span>
              </Tooltip>
            </h3>
            {userBudgets
              .filter((budget) => (budget.userId ?? 'unknown') === userId)
              .map((budget) => (
                <BudgetProgressRow key={budget.budgetId} budget={budget} agents={agents} users={users} />
              ))}
          </div>
        ))}

        <details className="budget-progress__footnote">
          <summary>{t('How it is calculated')}</summary>
          <p>{t('Spend vs limit per active budget for the current period. Spend uses the same accounting the runtime enforces: chat sessions plus the embedding ledger, with cache-read pricing included in currency budgets.')}</p>
          {hasEstimates && <p>{t('Next-call figures are estimates for the smallest agent in scope (the cheapest one for a cost budget), computed from the agent definitions with an assumed typical conversation. They are not measured.')}</p>}
        </details>
      </LariAdminCard>
    </div>
  );
}

const MONTHS = ['jan', 'feb', 'mar', 'apr', 'may', 'jun', 'jul', 'aug', 'sep', 'oct', 'nov', 'dec'];

/** The server writes the window in English ("Monthly · December 2026"): it is read back and written in the reader's language. */
export function periodText(label: string): string {
  if (label === 'Lifetime') return t('Lifetime');
  const found = /^(Daily|Weekly|Monthly) · (?:from )?([A-Za-z]{3})[a-z]*(?: (\d{1,2}))?,?(?: (\d{4}))?$/.exec(label);
  const month = found ? MONTHS.indexOf(found[2].toLowerCase()) : -1;
  if (!found || month < 0) return label;
  const [, kind, , day, year] = found;
  const date = new Intl.DateTimeFormat(getLanguage(), {
    month: kind === 'Monthly' ? 'long' : 'short',
    ...(day ? { day: 'numeric' as const } : {}),
    ...(year ? { year: 'numeric' as const } : {}),
  }).format(new Date(year ? Number(year) : new Date().getFullYear(), month, day ? Number(day) : 1));
  if (kind === 'Monthly') return t('Monthly · {date}', { date });
  return kind === 'Daily' ? t('Daily · {date}', { date }) : t('Weekly · from {date}', { date });
}

function BudgetProgressRow({
  budget,
  agents,
  users,
}: {
  budget: BudgetProgress;
  agents: AdminAgent[];
  users: UserAccessProfile[];
}) {
  const { formatMoney, formatNumber } = useAdminFormatters();
  const inReais = useUsdToBrlRate() !== null && budget.limitType === 'Currency' && budget.currency?.toUpperCase() === 'USD';
  const agentName = budget.agentId ? budgetAgentLabel(budget.agentId, agents) : undefined;
  const scopeTargetId = budget.scopeTarget ?? (budget.scope === 'Agent' ? budget.agentId : budget.userId);
  const scopeTarget = budget.scope === 'Agent' && scopeTargetId ? budgetAgentLabel(scopeTargetId, agents)
    : budget.scope === 'User' && scopeTargetId ? budgetUserLabel(scopeTargetId, users)
      : null;
  const percentUsed = Math.round(budget.usagePercentage * 100);
  const LimitIcon = budget.limitType === 'Tokens' ? lariIcons.tokens : lariIcons.money;
  // The pre-flight check can refuse the next call while the budget is not yet used up (see the blocking reason below).
  const blockedBeforeLimit = Boolean(budget.wouldBlockNextCall) && !budget.isBreached;
  const tone = budget.isBreached || blockedBeforeLimit ? 'breached' : budget.isApproaching ? 'approaching' : 'healthy';
  let stateLabel: string = msg('Within limit');
  if (budget.isBreached) stateLabel = msg('Breached');
  else if (blockedBeforeLimit) stateLabel = msg('Next call blocked');
  else if (budget.isApproaching) stateLabel = msg('Approaching limit');
  const limitLabel = budget.limitType === 'Currency'
    ? formatBudgetMoney(budget.limit, budget.currency, formatMoney)
    : t('{count} tokens', { count: formatNumber(budget.limit) });
  const spendLabel = budget.limitType === 'Currency'
    ? t('{spent} of {limit}', { spent: formatBudgetMoney(budget.currentSpend, budget.currency, formatMoney), limit: limitLabel })
    : t('{spent} of {limit}', { spent: formatNumber(budget.currentSpend), limit: limitLabel });

  // Blocked agents are said on the row; with none blocked the count is a detail of the calculation.
  const blockedAgents = budget.agentsBlockedCount ?? 0;
  const agentsLine = budget.agentsInScope ? <span>{t('{blocked} of {total} agents blocked', { blocked: formatNumber(blockedAgents), total: formatNumber(budget.agentsInScope) })}</span> : null;
  const hasDetails = (budget.limitType === 'Tokens' ? budget.estimatedNextCallTokens : budget.estimatedNextCallUsd) != null || (blockedAgents === 0 && agentsLine !== null);

  return (
    <div className={`budget-progress__row budget-progress__row--${tone}`}>
      <div className="budget-progress__head">
        <Tooltip title={t('Budget id {id}', { id: budget.budgetId })}>
          <strong className="budget-progress__title">
            <LimitIcon aria-hidden className="budget-progress__icon" />
            {describeBudgetLabel({ scope: budget.scope, target: scopeTarget, period: budget.period, limit: limitLabel })}
          </strong>
        </Tooltip>
        <LariStatusTag status={stateLabel} labels={{ [stateLabel]: t(stateLabel) }} tone={budget.isBreached || blockedBeforeLimit ? 'error' : budget.isApproaching ? 'warning' : 'success'} />
      </div>
      <Progress
        className={`budget-progress__bar budget-progress__bar--${tone}`}
        percent={Math.min(100, Math.max(0, percentUsed))}
        showInfo={false}
        aria-label={t('{spend}, {percent}% used', { spend: spendLabel, percent: percentUsed })}
      />
      <div className="budget-progress__meta">
        <span title={inReais ? t('{spent} of {limit}', { spent: formatMoney(budget.currentSpend, 'USD'), limit: formatMoney(budget.limit, 'USD') }) : undefined}>{spendLabel}</span>
        <span>{t('{percent}% used', { percent: percentUsed })}</span>
        <span>
          {t('{amount} remaining', {
            amount: budget.limitType === 'Currency'
              ? formatBudgetMoney(budget.remaining, budget.currency, formatMoney)
              : t('{count} tokens', { count: formatNumber(budget.remaining) }),
          })}
        </span>
        <span>{periodText(budget.periodLabel)}</span>
        {budget.scope !== 'Agent' && agentName && <span>{t('agent: {name}', { name: agentName })}</span>}
        {blockedAgents > 0 && agentsLine}
        {budget.limitType === 'Tokens' && budget.heldTokens ? <span>{t('{count} tokens held by calls in flight', { count: formatNumber(budget.heldTokens) })}</span> : null}
      </div>
      {hasDetails && (
        <div className="budget-progress__meta">
          {budget.limitType === 'Tokens' && budget.estimatedNextCallTokens != null && (
            <span>
              {t('next call ≈ {count} tokens', { count: formatNumber(budget.estimatedNextCallTokens) })}
              {budget.largestAgentEstimateTokens != null && budget.largestAgentEstimateTokens !== budget.estimatedNextCallTokens
                ? ` ${t('(up to {count})', { count: formatNumber(budget.largestAgentEstimateTokens) })}`
                : ''}
            </span>
          )}
          {budget.limitType === 'Currency' && budget.estimatedNextCallUsd != null && (
            <span>{t('next call ≈ {amount}', { amount: formatBudgetMoney(budget.estimatedNextCallUsd, budget.currency, formatMoney) })}</span>
          )}
          {blockedAgents === 0 && agentsLine}
        </div>
      )}
      {budget.wouldBlockNextCall && budget.blockingReason && (
        <p className="budget-progress__blocked" role="status">{budget.blockingReason}</p>
      )}
    </div>
  );
}






