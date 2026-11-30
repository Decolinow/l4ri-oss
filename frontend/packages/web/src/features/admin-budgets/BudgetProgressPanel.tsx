import React, { useCallback, useEffect, useRef, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { LariEmptyState as EmptyState, LariLoading as LoadingState } from '../../design-system/components';
import { useFormatters } from '../../hooks/useFormatters';
import { AdminAgent, BudgetProgress, BudgetProgressReport, UserAccessProfile } from '../../types';
import { budgetAgentLabel, budgetUserLabel, describeBudgetLabel } from './budgetLabel';
import { Button, Progress, Space, Tooltip } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariAdminCard } from '../../design-system/components';
import { LoadingOutlined as Loader2, ReloadOutlined as RefreshCcw } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';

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
  const [isRefreshing, setIsRefreshing] = useState(false);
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
    setIsRefreshing(true);
    load()
      .catch((error) => onError(
        error instanceof Error ? error.message : 'Failed to refresh budget progress.'
      ))
      .finally(() => setIsRefreshing(false));
  }, [load, onError, refreshSignal]);

  if (isLoading) {
    return (
      <div className="admin-stack">
        <LoadingState className="admin-loading-inline" label="Loading budget progress..." />
      </div>
    );
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Budget progress" onRetry={loadFailure.retry} />;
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
        title={<Space><lariIcons.money className="lari-u-font-size-18px" /> Live budget progress</Space>}
        description="Spend vs limit per active budget for the current period. Spend uses the same accounting the runtime enforces: chat sessions plus the embedding ledger, with cache-read pricing included in currency budgets."
        actions={
          <Button
            size="small"
            icon={isRefreshing ? <Loader2  className="spin lari-u-font-size-16px" /> : <RefreshCcw className="lari-u-font-size-16px" />}
            onClick={() => load().catch((error) => onError(
              error instanceof Error ? error.message : 'Failed to refresh budget progress.'
            ))}
            disabled={isRefreshing}
          >
            Refresh
          </Button>
        }
      >
        {report.budgets.length === 0 && (
          <EmptyState>
            No active budgets. Configure a limit in the Budgets list above and it will appear
            here as soon as runs accumulate spend.
          </EmptyState>
        )}

        {tenantBudgets.length > 0 && (
          <div className="budget-progress__group">
            <h4 className="budget-progress__group-title">Tenant</h4>
            {tenantBudgets.map((budget) => (
              <BudgetProgressRow key={budget.budgetId} budget={budget} agents={agents} users={users} />
            ))}
          </div>
        )}

        {agentIds.map((agentId) => (
          <div className="budget-progress__group" key={`agent-${agentId}`}>
            <h4 className="budget-progress__group-title">
              <Tooltip title={`Agent id ${agentId}`}>
                <span>Agent: {budgetAgentLabel(agentId, agents)}</span>
              </Tooltip>
            </h4>
            {agentBudgets
              .filter((budget) => (budget.scopeTarget ?? budget.agentId ?? 'unknown') === agentId)
              .map((budget) => (
                <BudgetProgressRow key={budget.budgetId} budget={budget} agents={agents} users={users} />
              ))}
          </div>
        ))}

        {userIds.map((userId) => (
          <div className="budget-progress__group" key={userId}>
            <h4 className="budget-progress__group-title">
              <Tooltip title={`User id ${userId}`}>
                <span>{budgetUserLabel(userId, users)}</span>
              </Tooltip>
            </h4>
            {userBudgets
              .filter((budget) => (budget.userId ?? 'unknown') === userId)
              .map((budget) => (
                <BudgetProgressRow key={budget.budgetId} budget={budget} agents={agents} users={users} />
              ))}
          </div>
        ))}

        {hasEstimates && (
          <p className="budget-progress__footnote">
            Next-call figures are estimates for the smallest agent in scope (the cheapest one for a cost budget), computed from the agent
            definitions with an assumed typical conversation. They are not measured.
          </p>
        )}
      </LariAdminCard>
    </div>
  );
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
  const { formatMoney, formatNumber } = useFormatters();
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
  let stateLabel = 'Within limit';
  if (budget.isBreached) stateLabel = 'Breached';
  else if (blockedBeforeLimit) stateLabel = 'Next call blocked';
  else if (budget.isApproaching) stateLabel = 'Approaching limit';
  const limitLabel = budget.limitType === 'Currency'
    ? formatMoney(budget.limit, budget.currency)
    : `${formatNumber(budget.limit)} tokens`;
  const spendLabel = budget.limitType === 'Currency'
    ? `${formatMoney(budget.currentSpend, budget.currency)} of ${limitLabel}`
    : `${formatNumber(budget.currentSpend)} of ${limitLabel}`;

  return (
    <div className={`budget-progress__row budget-progress__row--${tone}`}>
      <div className="budget-progress__head">
        <Tooltip title={`Budget id ${budget.budgetId}`}>
          <strong className="budget-progress__title">
            <LimitIcon className="budget-progress__icon" />
            {describeBudgetLabel({ scope: budget.scope, target: scopeTarget, period: budget.period, limit: limitLabel })}
          </strong>
        </Tooltip>
        <LariStatusTag status={stateLabel} tone={budget.isBreached || blockedBeforeLimit ? 'error' : budget.isApproaching ? 'warning' : 'success'} />
      </div>
      <Progress
        className={`budget-progress__bar budget-progress__bar--${tone}`}
        percent={Math.min(100, Math.max(0, percentUsed))}
        showInfo={false}
        aria-label={`${spendLabel}, ${percentUsed}% used`}
      />
      <div className="budget-progress__meta">
        <span>{spendLabel}</span>
        <span>{percentUsed}% used</span>
        <span>
          {budget.limitType === 'Currency'
            ? formatMoney(budget.remaining, budget.currency)
            : `${formatNumber(budget.remaining)} tokens`} remaining
        </span>
        <span>{budget.periodLabel}</span>
        {budget.scope !== 'Agent' && agentName && <span>agent: {agentName}</span>}
        {budget.limitType === 'Tokens' && budget.estimatedNextCallTokens != null && (
          <span>
            next call ≈ {formatNumber(budget.estimatedNextCallTokens)} tokens
            {budget.largestAgentEstimateTokens != null && budget.largestAgentEstimateTokens !== budget.estimatedNextCallTokens
              ? ` (up to ${formatNumber(budget.largestAgentEstimateTokens)})`
              : ''}
          </span>
        )}
        {budget.limitType === 'Currency' && budget.estimatedNextCallUsd != null && (
          <span>next call ≈ {formatMoney(budget.estimatedNextCallUsd, budget.currency)}</span>
        )}
        {budget.agentsInScope ? <span>{formatNumber(budget.agentsBlockedCount ?? 0)} of {formatNumber(budget.agentsInScope)} agents blocked</span> : null}
        {budget.limitType === 'Tokens' && budget.heldTokens ? <span>{formatNumber(budget.heldTokens)} tokens held by calls in flight</span> : null}
      </div>
      {budget.wouldBlockNextCall && budget.blockingReason && (
        <p className="budget-progress__blocked" role="status">{budget.blockingReason}</p>
      )}
    </div>
  );
}






