import React, { useState } from 'react';
import { Button, Flex, Timeline, Typography } from 'antd';
import { LariPageHeader } from '../../design-system/layouts';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariMoney } from '../../design-system/components/LariMoney';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariErrorState } from '../../design-system/components/LariErrorState';
import { LariNotFoundState } from '../../design-system/components/LariNotFoundState';
import { errorCause } from '../../services/http/apiError';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { useShortDateTime } from '../../design-system/components/LariDateTimeCell';
import { MarkdownContent } from '../chat/MarkdownContent';
import { useCanUse } from '../admin/useCanUse';
import { t } from '../../i18n';
import { useUsdToBrlRate } from '../../utils/reais';
import { reportInReais } from './reportInReais';
import { PlanActionDialog, type PlanDialog } from './PlanActionDialog';
import { addTaskDialog, limitsDialog, taskDialog } from './planDialogs';
import { PlanDecision } from './PlanDecision';
import { PlanRequest } from './PlanRequest';
import { PlanReview } from './PlanReview';
import { PlanTaskCard } from './PlanTaskCard';
import { assigneeText, useAgents } from './useAgentNames';
import { usePlan } from './usePlan';
import {
  attentionOf, badgeOf, elapsedText, EVENT_LABELS, eventTaskId, eventText, isFinished, jsonBody, needsDecision, needsPerson, PERMISSIONS, PLAN_BADGE_LABELS, PLAN_BADGE_TONES, progressOf, stopEvent,
  TASK_GROUP_ORDER, TASK_STATUS_LABELS,
} from './plansApi';

export function PlanDetailPage({ planId, onBack, onOpenRun }: {
  planId: string;
  onBack: () => void;
  onOpenRun: (runId: string) => void;
}) {
  const { plan, events, error, notice, setNotice, busy, reload, act } = usePlan(planId);
  const agents = useAgents();
  const can = useCanUse();
  const formatDateTime = useShortDateTime();
  const usdToBrl = useUsdToBrlRate();
  const [dialog, setDialog] = useState<PlanDialog | null>(null);
  // The server also knows whose plan this is.
  const canManage = can(PERMISSIONS.plansManage) && plan?.canManage !== false;
  const canApprove = can(PERMISSIONS.plansApprove) && plan?.canApprove !== false;
  const back = { label: t('Plans'), onClick: onBack };

  if (!plan) {
    return (
      <Flex vertical gap="large">
        <LariPageHeader title={t('Plan')} back={back} />
        {errorCause(error) === 'not-found'
          ? <LariNotFoundState what={t('plan')} backLabel={t('Back to plans')} onBack={onBack} />
          : error ? <LariErrorState error={error} subject={t('Plan')} variant="panel" retry={() => void reload()} /> : <LariPageSkeleton label={t('Loading plan')} />}
      </Flex>
    );
  }

  const open = (next: PlanDialog) => { setNotice(null); setDialog(next); };
  const titleOf = (id: string) => plan.tasks.find((task) => task.id === id)?.title ?? id;
  const finished = isFinished(plan.status);
  const reviewing = plan.status === 'AwaitingApproval';
  const attention = reviewing ? '' : attentionOf(plan);
  const { done, total } = progressOf(plan);
  const deciding = needsDecision(plan);
  const asked = deciding ? plan.tasks.find(needsPerson)?.id : undefined;
  // When a plan was paused or cancelled, and why, is in its journal; the badge alone does not say it.
  const stop = stopEvent(plan.status, events);

  const rejectDialog = (): PlanDialog => ({
    title: t('Reject plan'),
    confirmLabel: t('Reject plan'),
    danger: true,
    fields: [{ name: 'reason', label: t('Reason'), kind: 'area', required: true }],
    submit: (v) => act('/reject', jsonBody('POST', { version: plan.version, reason: String(v.reason).trim() })),
  });
  const pauseDialog = (): PlanDialog => ({
    title: t('Pause plan'),
    confirmLabel: t('Pause'),
    fields: [{
      name: 'mode', label: t('Running tasks'), kind: 'select', required: true, initial: 'drain',
      options: [{ value: 'drain', label: t('Let them finish') }, { value: 'now', label: t('Stop them now') }],
    }],
    submit: (v) => act('/pause', jsonBody('POST', { mode: v.mode })),
  });
  const cancelDialog = (): PlanDialog => ({
    title: t('Cancel plan'),
    subtitle: t('A cancelled plan cannot be resumed.'),
    confirmLabel: t('Cancel plan'),
    danger: true,
    fields: [{ name: 'reason', label: t('Reason (optional)'), kind: 'area', suggestions: [t('No longer needed'), t('The request changed'), t('Costs too much')] }],
    // The server keeps a reason with every cancellation, so an empty field says that none was given.
    submit: (v) => act('/cancel', jsonBody('POST', { reason: String(v.reason).trim() || t('No reason given') })),
  });

  return (
    <Flex vertical gap="large">
      <LariPageHeader
        title={plan.title}
        back={back}
        status={<LariStatusTag status={badgeOf(plan)} labels={PLAN_BADGE_LABELS} toneMap={PLAN_BADGE_TONES} />}
        primaryAction={canManage && plan.status === 'Paused' && !deciding
          ? <Button type="primary" loading={busy} onClick={() => void act('/resume', jsonBody('POST', {}))}>{t('Resume')}</Button>
          : undefined}
        extra={canManage && !finished ? (
          <Flex gap="small" wrap>
            {plan.status === 'Running' && <Button onClick={() => open(pauseDialog())}>{t('Pause')}</Button>}
            {!reviewing && <Button onClick={() => open(addTaskDialog(plan, agents, act))}>{t('Add task')}</Button>}
            {!reviewing && <Button onClick={() => open(limitsDialog(plan, act))}>{t('Raise limits')}</Button>}
            {!(reviewing && canApprove) && <Button danger onClick={() => open(cancelDialog())}>{t('Cancel plan')}</Button>}
          </Flex>
        ) : undefined}
      />
      {notice && !dialog && <LariAlert tone="warning" onDismiss={() => setNotice(null)}>{notice}</LariAlert>}
      {Boolean(error) && (
        <LariAlert action={{ label: t('Retry'), onClick: () => void reload() }}>{t('This page may be out of date.')}</LariAlert>
      )}
      {deciding && (
        <PlanDecision
          plan={plan}
          events={events}
          canManage={canManage}
          busy={busy}
          onTaskAction={(action, target) => open(taskDialog(action, plan, target, agents, act))}
          onAccept={() => void act('/resume', jsonBody('POST', {}))}
          onOpenRun={onOpenRun}
        />
      )}
      {attention && !deciding && !stop && <LariAlert tone="warning">{attention}</LariAlert>}
      {stop && !deciding && (
        <LariAlert
          tone={plan.status === 'Paused' ? 'warning' : 'note'}
          heading={plan.status === 'Paused'
            ? t('Paused on {date}', { date: formatDateTime(stop.at) })
            : t('Cancelled on {date}', { date: formatDateTime(stop.at) })}
        >
          {eventText(stop.summary) || attention}
        </LariAlert>
      )}
      {(plan.problems ?? []).map((problem, index) => (
        <LariAlert key={index}>{problem.taskId ? `${titleOf(problem.taskId)}: ` : ''}{eventText(problem.message)}</LariAlert>
      ))}
      {reviewing && (
        <PlanReview
          plan={plan}
          agents={agents}
          canApprove={canApprove}
          busy={busy}
          onApprove={() => void act('/approve', jsonBody('POST', { version: plan.version }))}
          onReject={() => open(rejectDialog())}
        />
      )}
      {plan.status === 'Draft' && canManage && (
        <LariAlert
          tone="note"
          action={{ label: t('Ask for approval again'), onClick: () => void act('/submit', jsonBody('POST', { expectedVersion: plan.version })) }}
        >
          {t('This plan is a draft. Change or skip tasks if needed, then ask for approval again.')}
        </LariAlert>
      )}
      <Flex vertical gap="small">
        <PlanRequest text={plan.goal} />
        <Typography.Text type="secondary">
          {t('{done} of {total} tasks done', { done, total })}
          {' · '}{t('Spent')} <LariMoney amount={plan.spentUsd ?? 0} currency="USD" />
          {plan.limits && <> / <LariMoney amount={plan.limits.maxPlanCostUsd} currency="USD" /></>}
          {elapsedText(plan) && <> · {elapsedText(plan)}</>}
        </Typography.Text>
      </Flex>
      {plan.finalReport && (
        <Flex vertical className="lari-plan-report">
          <Typography.Title level={2}>{t('Final report')}</Typography.Title>
          <MarkdownContent markdown={reportInReais(plan.finalReport, usdToBrl, plan.spentUsd)} />
        </Flex>
      )}
      {!reviewing && TASK_GROUP_ORDER.map((status) => {
        const tasks = plan.tasks.filter((task) => task.status === status);
        if (!tasks.length) return null;
        return (
          <section key={status} aria-label={t(TASK_STATUS_LABELS[status])}>
            <Flex vertical gap="small">
              <Typography.Title level={2}>{t(TASK_STATUS_LABELS[status])} ({tasks.length})</Typography.Title>
              {tasks.map((task) => (
                <PlanTaskCard
                  key={task.id}
                  task={task}
                  assignee={assigneeText(task, agents)}
                  dependsOn={(task.dependsOn ?? []).map(titleOf)}
                  canManage={canManage}
                  planFinished={finished}
                  onAction={(action, target) => open(taskDialog(action, plan, target, agents, act))}
                  onOpenRun={onOpenRun}
                  askedAbove={task.id === asked}
                />
              ))}
            </Flex>
          </section>
        );
      })}
      {events.length > 0 && (
        <section aria-label={t('Timeline')}>
          <Typography.Title level={2}>{t('Timeline')}</Typography.Title>
          <Timeline
            items={[...events].sort((a, b) => b.sequence - a.sequence).map((event) => ({
              key: event.sequence,
              content: (
                <Flex vertical>
                  <Typography.Text strong>
                    {t(EVENT_LABELS[event.kind] ?? event.kind)}{eventTaskId(event) ? `: ${titleOf(eventTaskId(event)!)}` : ''}
                  </Typography.Text>
                  <Typography.Text>{eventText(event.summary)}</Typography.Text>
                  <Typography.Text type="secondary">{formatDateTime(event.at)}</Typography.Text>
                </Flex>
              ),
            }))}
          />
        </section>
      )}
      {dialog && <PlanActionDialog dialog={dialog} error={notice} onClose={() => { setDialog(null); setNotice(null); }} />}
    </Flex>
  );
}
