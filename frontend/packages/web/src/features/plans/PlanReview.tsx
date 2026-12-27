import React from 'react';
import { Card, Descriptions, Flex, Typography } from 'antd';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariMoney } from '../../design-system/components/LariMoney';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { t, tn } from '../../i18n';
import { PlanApproveButtons } from './planDecisionButtons';
import { PlanRequest } from './PlanRequest';
import { PlanWriteTools } from './PlanWriteTools';
import { TaskChecks } from './PlanTaskCard';
import { assigneeText, type PlanAgent } from './useAgentNames';
import { estimatedOf, spanMinutes, type Plan } from './plansApi';

/**
 * Where a plan is approved or refused, and the only place: everything that will run, who does it, what it may change and what it may
 * cost is on the screen before the buttons.
 */
export function PlanReview({ plan, agents, canApprove, busy, onApprove, onReject }: {
  plan: Plan;
  agents: readonly PlanAgent[];
  canApprove: boolean;
  busy: boolean;
  onApprove: () => void;
  onReject: () => void;
}) {
  const estimated = estimatedOf(plan);
  const titleOf = (id: string) => plan.tasks.find((task) => task.id === id)?.title ?? id;
  return (
    <Flex vertical gap="middle" data-testid="plan-review">
      <LariAlert tone="warning" heading={t('This plan waits for your approval')}>
        {t('Nothing runs until it is approved. Writes that need approval still ask for it inside the tasks.')}
      </LariAlert>
      {canApprove ? (
        <PlanApproveButtons plan={plan} busy={busy} onApprove={onApprove} onReject={onReject} className="lari-plan-decide" />
      ) : (
        <Typography.Text type="secondary">{t('Only a person who may approve plans can approve this one.')}</Typography.Text>
      )}
      <Descriptions column={{ xs: 1, md: 2 }} bordered size="small">
        <Descriptions.Item label={t('Estimated cost')}><LariMoney amount={estimated} currency="USD" /></Descriptions.Item>
        <Descriptions.Item label={t('Cost limit')}><LariMoney amount={plan.limits?.maxPlanCostUsd ?? 0} currency="USD" /></Descriptions.Item>
        <Descriptions.Item label={t('Time limit')}>
          {spanMinutes(plan.limits?.maxPlanDuration) <= 0 ? t('No time limit') : spanMinutes(plan.limits?.maxPlanDuration) < 60
            ? tn(spanMinutes(plan.limits?.maxPlanDuration), '{count} minute', '{count} minutes')
            : tn(Math.round(spanMinutes(plan.limits?.maxPlanDuration) / 60), '{count} hour', '{count} hours')}
        </Descriptions.Item>
        <Descriptions.Item label={t('Tasks at the same time')}>{plan.limits?.maxParallelTasks ?? '—'}</Descriptions.Item>
        <Descriptions.Item label={t('Attempts per task')}>{plan.limits?.maxAttemptsPerTask ?? '—'}</Descriptions.Item>
      </Descriptions>
      {/* Outside the table: a long list of names inside a cell squeezes every other column. */}
      <PlanWriteTools plan={plan} />
      <Typography.Title level={2}>{tn(plan.tasks.length, '{count} task', '{count} tasks')}</Typography.Title>
      {plan.tasks.map((task) => (
        <Card key={task.id} size="small" title={<span className="lari-u-white-space-pre-wrap">{task.title}</span>}
          extra={task.status === 'Done' ? <LariStatusTag status="Done" tone="success" labels={{ Done: t('Already done') }} /> : undefined}>
          <Typography.Text type="secondary">
            {t('Assigned to {name}', { name: assigneeText(task, agents) })}
            {(task.dependsOn ?? []).length > 0 && <> · {t('after: {tasks}', { tasks: (task.dependsOn ?? []).map(titleOf).join(', ') })}</>}
            {' · '}{t('estimated')} <LariMoney amount={task.estimatedUsd ?? 0} currency="USD" />
          </Typography.Text>
          <PlanRequest text={task.instructions} />
          <TaskChecks task={task} />
        </Card>
      ))}
    </Flex>
  );
}
