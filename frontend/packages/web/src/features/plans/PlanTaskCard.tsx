import React from 'react';
import { Button, Card, Flex, Tag, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariMoney } from '../../design-system/components/LariMoney';
import { t } from '../../i18n';
import { PlanOutputs } from './PlanOutputs';
import { PlanRequest } from './PlanRequest';
import { TASK_STATUS_LABELS, TASK_STATUS_TONES, VERDICT_LABELS, eventText, humanCheckPending, isEditableTask, type PlanTask } from './plansApi';

export type TaskAction = 'edit' | 'reassign' | 'skip' | 'retry' | 'complete' | 'confirm' | 'reject';

export function TaskChecks({ task }: { task: PlanTask }) {
  return (
    <Flex vertical>
      <Typography.Text strong>{t('Done when')}</Typography.Text>
      <ul>
        {(task.doneWhen ?? []).map((check, index) => (
          <li key={index}>
            {check.description}
            {' '}
            <Tag>{check.kind === 'Human' ? t('A person checks') : check.kind === 'Rubric' ? t('Reviewer') : check.kind === 'ToolCheck' ? t('Tool check') : t('Delivered file')}</Tag>
            {Boolean(check.criteria?.length) && (
              <ul aria-label={t('What the reviewer scores')}>
                {check.criteria?.map((criterion) => (
                  <li key={criterion.name}>
                    {criterion.name}{criterion.description ? `: ${criterion.description}` : ''}
                  </li>
                ))}
              </ul>
            )}
          </li>
        ))}
      </ul>
    </Flex>
  );
}

export function PlanTaskCard({ task, assignee, dependsOn, canManage, planFinished, onAction, onOpenRun, askedAbove }: {
  task: PlanTask;
  assignee: string;
  dependsOn: string[];
  canManage: boolean;
  planFinished: boolean;
  onAction: (action: TaskAction, task: PlanTask) => void;
  onOpenRun: (runId: string) => void;
  /** The check of this task is already asked at the top of the plan. */
  askedAbove?: boolean;
}) {
  const manage = canManage && !planFinished;
  const editable = manage && isEditableTask(task.status);
  const button = (action: TaskAction, label: string, primary = false) => (
    <Button type={primary ? 'primary' : 'default'} onClick={() => onAction(action, task)}>{label}</Button>
  );
  return (
    <Card
      size="small"
      title={<span className="lari-u-white-space-pre-wrap">{task.title}</span>}
      extra={<LariStatusTag status={task.status} labels={TASK_STATUS_LABELS} toneMap={TASK_STATUS_TONES} />}
      data-testid={`plan-task-${task.id}`}
    >
      <Flex vertical gap="small">
        <Typography.Text type="secondary">
          {t('Assigned to {name}', { name: assignee })}
          {dependsOn.length > 0 && <> · {t('after: {tasks}', { tasks: dependsOn.join(', ') })}</>}
          {task.estimatedUsd ? <> · {t('estimated')} <LariMoney amount={task.estimatedUsd} currency="USD" /></> : null}
        </Typography.Text>
        <PlanOutputs task={task} />
        <PlanRequest text={task.instructions} />
        <TaskChecks task={task} />
        {task.skippedReason && <Typography.Text>{t('Skipped: {reason}', { reason: task.skippedReason })}</Typography.Text>}
        {task.manualCompletion && <Typography.Text>{t('Marked done by hand: {reason}', { reason: task.manualCompletion.reason })}</Typography.Text>}
        {(task.attempts ?? []).map((attempt) => (
          <Flex key={attempt.number} vertical>
            <Flex gap="small" wrap align="center">
              <Typography.Text strong>{t('Attempt {number}', { number: attempt.number })}</Typography.Text>
              {attempt.verdict && <Tag>{t(VERDICT_LABELS[attempt.verdict] ?? attempt.verdict)}</Tag>}
              <LariMoney amount={attempt.costUsd ?? 0} currency="USD" />
              {(attempt.runIds ?? []).map((runId, index) => (
                <Button key={runId} type="link" onClick={() => onOpenRun(runId)}>
                  {index === 0 ? t('Open run') : t('Open continuation {number}', { number: index })}
                </Button>
              ))}
            </Flex>
            {(attempt.verdictReasons ?? []).map((verdict, index) => (
              <Typography.Text key={index} type={verdict.passed ? 'secondary' : 'danger'}>
                {verdict.passed ? '✓' : '✗'} {eventText(verdict.criterion)}{verdict.score != null ? ` (${verdict.score}/10)` : ''}: {eventText(verdict.reason)}
              </Typography.Text>
            ))}
          </Flex>
        ))}
        {(task.notes ?? []).map((note, index) => <Typography.Text key={index} type="secondary">{note.text}</Typography.Text>)}
        {!askedAbove && !planFinished && humanCheckPending(task) && (task.canVerify ?? canManage) && (
          <Flex gap="small" wrap>{button('confirm', t('Accept the result'), true)}{button('reject', t('Ask for changes'))}</Flex>
        )}
        {manage && (
          <Flex gap="small" wrap>
            {(task.status === 'Failed' || task.status === 'Done' || task.status === 'Running' || task.status === 'WaitingForInput')
              && button('retry', t('Redo task'))}
            {editable && <>{button('edit', t('Edit'))}{button('reassign', t('Change who does it'))}{button('skip', t('Skip'))}</>}
            {task.status !== 'Done' && task.status !== 'Skipped' && task.status !== 'Cancelled' && button('complete', t('Mark as done'))}
          </Flex>
        )}
      </Flex>
    </Card>
  );
}
