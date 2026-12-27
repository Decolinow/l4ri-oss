import React, { useCallback, useEffect, useState } from 'react';
import { Button, Flex, Input, Progress, Switch, Typography } from 'antd';
import { LariPageHeader } from '../../design-system/layouts';
import { LariDataTable, type LariDataTableColumn } from '../../design-system/components/LariDataTable';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariMoney } from '../../design-system/components/LariMoney';
import { LariModal } from '../../design-system/components/LariModal';
import { LariFormField as FormField } from '../../design-system/components/LariForm';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { LariErrorState } from '../../design-system/components/LariErrorState';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFrontendHost } from '../../app/frontend/frontendHostContext';
import { useCanUse } from '../admin/useCanUse';
import { useRefreshOnReturn } from '../admin/useRefreshOnReturn';
import { t } from '../../i18n';
import { useShowTests } from '../../utils/showTests';
import { isTestName } from '../../utils/testData';
import {
  attentionOf, badgeOf, elapsedText, PLAN_BADGE_LABELS, PLAN_BADGE_TONES, jsonBody, PERMISSIONS, PLAN_STATUS_LABELS, PLAN_STATUS_TONES, progressOf, readItems, readPlan, type Plan,
} from './plansApi';

function NewPlanDialog({ onClose, onCreated }: { onClose: () => void; onCreated: (planId: string) => void }) {
  const request = useApiRequest();
  // The plan belongs to what the person is working in (`X-Lari-Brand-Id`), as a run started from the chat does.
  const getRunHeaders = useFrontendHost().chat?.getRunHeaders;
  const [title, setTitle] = useState('');
  const [goal, setGoal] = useState('');
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const create = async () => {
    setSending(true);
    setError(null);
    try {
      let hostHeaders: Record<string, string> = {};
      try {
        hostHeaders = (await getRunHeaders?.()) ?? {};
      } catch {
        // A host hook that fails only means no extra header; the plan is still created.
      }
      const init = jsonBody('POST', { goal: goal.trim(), title: title.trim() || undefined });
      const created = readPlan(await request('/api/lari/plans', { ...init, headers: { ...hostHeaders, ...init.headers as Record<string, string> } }));
      onCreated(created.id);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : t('Could not change the plan.'));
      setSending(false);
    }
  };

  return (
    <LariModal
      title={t('New plan')}
      subtitle={t('The planner splits the goal into tasks. Writing the plan already uses the AI model and counts as spend; no task runs before the plan is approved.')}
      error={error}
      onClose={onClose}
      footer={(
        <Flex justify="flex-end" gap={8}>
          <Button onClick={onClose}>{t('Close')}</Button>
          <Button type="primary" disabled={!goal.trim()} loading={sending} onClick={() => void create()}>{t('Create plan')}</Button>
        </Flex>
      )}
    >
      <Flex vertical gap="middle">
        <FormField label={t('Goal')} required>
          <Input.TextArea aria-label={t('Goal')} autoSize={{ minRows: 4, maxRows: 14 }} value={goal} onChange={(e) => setGoal(e.target.value)} />
        </FormField>
        <FormField label={t('Title')} hint={t('Optional. The planner names the plan when this is empty.')}>
          <Input aria-label={t('Title')} value={title} onChange={(e) => setTitle(e.target.value)} />
        </FormField>
      </Flex>
    </LariModal>
  );
}

/** The plans of the person. It only opens them: approving happens on the review screen of the plan. */
export function PlanListPage({ onOpenPlan }: { onOpenPlan: (planId: string) => void }) {
  const request = useApiRequest();
  const can = useCanUse();
  const canManage = can(PERMISSIONS.plansManage);
  const [plans, setPlans] = useState<Plan[] | null>(null);
  const [total, setTotal] = useState(0);
  const [pages, setPages] = useState(1);
  const [error, setError] = useState<unknown>(null);
  const [creating, setCreating] = useState(false);
  const [showTests, setShowTests] = useShowTests();
  const testCount = (plans ?? []).filter((plan) => isTestName(plan.title, plan.goal)).length;
  const shown = showTests ? plans ?? [] : (plans ?? []).filter((plan) => !isTestName(plan.title, plan.goal));

  const load = useCallback(async (upTo: number) => {
    try {
      const loaded: Plan[] = [];
      let count = 0;
      for (let current = 1; current <= upTo; current += 1) {
        const data = await request(`/api/lari/plans?page=${current}`);
        const items = readItems<Plan>(data).map(readPlan);
        loaded.push(...items);
        const answer = data as { total?: number; totalCount?: number };
        count = Number(answer.total ?? answer.totalCount ?? loaded.length);
        if (!items.length) break;
      }
      setPlans(loaded);
      setTotal(count);
      setError(null);
    } catch (failure) {
      setError(failure);
    }
  }, [request]);

  useEffect(() => { void load(pages); }, [load, pages]);

  const updatedAt = useRefreshOnReturn(() => load(pages), plans);

  const columns: LariDataTableColumn<Plan>[] = [
    { header: t('Plan'), render: (plan) => plan.title },
    {
      header: t('Status'),
      kind: 'status',
      render: (plan) => <LariStatusTag status={badgeOf(plan)} labels={PLAN_BADGE_LABELS} toneMap={PLAN_BADGE_TONES} />,
    },
    {
      header: t('Needs attention'),
      // Null, not a dash: a row with nothing to say shows no label either.
      render: (plan) => (attentionOf(plan) ? <Typography.Text type="warning">{attentionOf(plan)}</Typography.Text> : null),
    },
    {
      header: t('Progress'),
      render: (plan) => {
        const { done, total: tasks } = progressOf(plan);
        return (
          <Flex vertical>
            <Typography.Text>{t('{done} of {total} tasks done', { done, total: tasks })}</Typography.Text>
            <Progress percent={tasks ? Math.round((done / tasks) * 100) : 0} showInfo={false} size="small" aria-label={t('Progress')} />
          </Flex>
        );
      },
    },
    {
      header: t('Spent of limit'),
      render: (plan) => (
        <span>
          <LariMoney amount={plan.spentUsd ?? 0} currency="USD" />
          {plan.limits && <> / <LariMoney amount={plan.limits.maxPlanCostUsd} currency="USD" /></>}
        </span>
      ),
    },
    { header: t('Time'), render: (plan) => elapsedText(plan) || null },
  ];

  return (
    <Flex vertical gap="large">
      <LariPageHeader
        title={t('Plans')}
        subtitle={t('Long tasks split into steps, each one done and checked, up to the end.')}
        extra={<Typography.Text type="secondary">{updatedAt}</Typography.Text>}
        primaryAction={canManage ? <Button type="primary" onClick={() => setCreating(true)}>{t('New plan')}</Button> : undefined}
      />
      {error ? <LariErrorState error={error} subject={t('Plans')} variant="panel" retry={() => void load(pages)} />
        : plans === null ? <LariPageSkeleton label={t('Loading plans')} />
          : (
            <>
              {testCount > 0 && (
                <label>
                  <Switch size="small" checked={showTests} onChange={setShowTests} aria-label={t('Show tests')} />{' '}
                  {t('Show tests ({count})', { count: testCount })}
                </label>
              )}
              <LariDataTable
                items={shown}
                getKey={(plan) => plan.id}
                columns={columns}
                layout="rows"
                pageSize={Math.max(plans.length, 25)}
                getSearchText={(plan) => `${plan.title} ${plan.goal}`}
                rowTitle={(plan) => ({ text: plan.title, onOpen: () => onOpenPlan(plan.id) })}
                itemNoun={t('plans')}
                emptyState={<Typography.Text type="secondary">{testCount > 0 ? t('Only tests here. Turn on "Show tests" to see them.') : t('No plans yet. Create one here or ask for a plan in the chat.')}</Typography.Text>}
              />
              {plans.length < total && (
                <Button onClick={() => setPages((current) => current + 1)}>
                  {t('Load more ({shown} of {total})', { shown: plans.length, total })}
                </Button>
              )}
            </>
          )}
      {creating && <NewPlanDialog onClose={() => setCreating(false)} onCreated={onOpenPlan} />}
    </Flex>
  );
}
