import React from 'react';
import { Button, Dropdown, Flex, Typography } from 'antd';
import { LariAlert } from '../../design-system/components/LariAlert';
import { t } from '../../i18n';
import { PlanOutputs } from './PlanOutputs';
import type { TaskAction } from './PlanTaskCard';
import { eventText, humanCheckPending, needsPerson, stopEvent, type Plan, type PlanEvent, type PlanTask } from './plansApi';

/**
 * What the person is being asked to decide, with the task and the evidence beside the buttons: the task that waits, the task that
 * failed, or else the result of the whole plan that did not pass its final check.
 */
export function PlanDecision({ plan, events, canManage, busy, onTaskAction, onAccept, onOpenRun }: {
  plan: Plan;
  events: readonly PlanEvent[];
  canManage: boolean;
  busy: boolean;
  onTaskAction: (action: TaskAction, task: PlanTask) => void;
  onAccept: () => void;
  onOpenRun: (runId: string) => void;
}) {
  const task = plan.tasks.find(needsPerson) ?? plan.tasks.find((candidate) => candidate.status === 'Failed');
  const attempt = task?.attempts?.[task.attempts.length - 1];
  const failures = (attempt?.verdictReasons ?? []).filter((verdict) => !verdict.passed);
  const check = task ? humanCheckPending(task) : false;
  const failed = task?.status === 'Failed';
  const pause = stopEvent(plan.status, events);
  const done = plan.tasks.filter((candidate) => candidate.status === 'Done');
  const runId = attempt?.runIds?.[attempt.runIds.length - 1];

  const question = !task ? t('The result was not accepted on its own. Do you accept it as it is, or redo a task?')
    : check ? t('Do you accept the result of this task?')
      : failed ? t('This task failed. Redo it, or skip it?')
        : t('This task waits for your answer.');

  return (
    <LariAlert tone="warning" heading={question}>
      <Flex vertical gap="small" data-testid="plan-decision">
        {task && <Typography.Text strong>{task.title}</Typography.Text>}
        {task && <PlanOutputs task={task} />}
        {failures.map((verdict, index) => (
          <Typography.Text key={index} type="danger">{eventText(verdict.criterion)}: {eventText(verdict.reason)}</Typography.Text>
        ))}
        {!task && pause && <Typography.Text>{eventText(pause.summary)}</Typography.Text>}
        <Flex gap="small" wrap>
          {task && check && (task.canVerify ?? canManage) && (
            <>
              <Button type="primary" disabled={busy} onClick={() => onTaskAction('confirm', task)}>{t('Accept the result')}</Button>
              <Button disabled={busy} onClick={() => onTaskAction('reject', task)}>{t('Ask for changes')}</Button>
            </>
          )}
          {task && !check && failed && canManage && (
            <>
              <Button type="primary" disabled={busy} onClick={() => onTaskAction('retry', task)}>{t('Redo task')}</Button>
              <Button disabled={busy} onClick={() => onTaskAction('skip', task)}>{t('Skip')}</Button>
            </>
          )}
          {task && !check && !failed && runId && <Button type="primary" onClick={() => onOpenRun(runId)}>{t('Open run')}</Button>}
          {!task && canManage && (
            <>
              <Button type="primary" loading={busy} onClick={onAccept}>{t('Accept the result')}</Button>
              {done.length > 0 && (
                <Dropdown trigger={['click']} menu={{ items: done.map((item) => ({ key: item.id, label: item.title, onClick: () => onTaskAction('retry', item) })) }}>
                  <Button disabled={busy}>{t('Redo task')}</Button>
                </Dropdown>
              )}
            </>
          )}
        </Flex>
      </Flex>
    </LariAlert>
  );
}
