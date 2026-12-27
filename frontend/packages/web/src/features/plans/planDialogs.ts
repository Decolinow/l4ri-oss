import { t } from '../../i18n';
import { agentDisplayName } from '../../utils/agentName';
import type { PlanDialog } from './PlanActionDialog';
import type { TaskAction } from './PlanTaskCard';
import type { PlanAgent } from './useAgentNames';
import { jsonBody, minutesToSpan, spanMinutes, type Plan, type PlanTask } from './plansApi';

type Act = (suffix: string, init: RequestInit) => Promise<boolean>;

const text = (value: unknown) => String(value ?? '').trim();

const agentOptions = (agents: readonly PlanAgent[]) =>
  agents.filter((agent) => agent.isEnabled !== false).map((agent) => ({ value: agent.id, label: agentDisplayName(agent.name) }));

/** A change of the tasks: the same operations the planner uses, written against the version on screen. */
const patch = (plan: Plan, act: Act, operation: Record<string, unknown>) =>
  act('', jsonBody('PATCH', { expectedVersion: plan.version, ops: [operation] }));

export function taskDialog(action: TaskAction, plan: Plan, task: PlanTask, agents: readonly PlanAgent[], act: Act): PlanDialog {
  const post = (path: string, body: unknown) => act(`/tasks/${encodeURIComponent(task.id)}/${path}`, jsonBody('POST', body));
  const reason = { name: 'reason', label: t('Reason'), kind: 'area' as const, required: true };
  switch (action) {
    case 'edit':
      return {
        title: t('Edit task'),
        confirmLabel: t('Save task'),
        fields: [
          { name: 'title', label: t('Title'), required: true, initial: task.title },
          { name: 'instructions', label: t('Instructions'), kind: 'area', required: true, initial: task.instructions },
        ],
        submit: (v) => patch(plan, act, { op: 'edit_task', taskId: task.id, title: text(v.title), instructions: text(v.instructions) }),
      };
    case 'reassign':
      return {
        title: t('Change who does it'),
        subtitle: task.title,
        confirmLabel: t('Change'),
        fields: [{ name: 'agent', label: t('Agent'), kind: 'select', required: true, options: agentOptions(agents) }],
        submit: (v) => patch(plan, act, { op: 'reassign', taskId: task.id, assignee: { kind: 'Agent', agentId: v.agent } }),
      };
    case 'skip':
      return {
        title: t('Skip task'),
        subtitle: task.title,
        confirmLabel: t('Skip'),
        fields: [reason],
        submit: (v) => post('skip', { reason: text(v.reason) }),
      };
    case 'retry':
      return {
        title: t('Redo task'),
        subtitle: t('Writes already made are not repeated without a new approval.'),
        confirmLabel: t('Redo task'),
        fields: [{ name: 'instructions', label: t('Instructions'), kind: 'area', initial: task.instructions }],
        submit: (v) => post('retry', text(v.instructions) && text(v.instructions) !== task.instructions
          ? { changes: { instructions: text(v.instructions) } }
          : {}),
      };
    case 'complete':
      return {
        title: t('Mark as done'),
        subtitle: task.title,
        confirmLabel: t('Mark as done'),
        fields: [reason, { name: 'summary', label: t('What was done'), kind: 'area' }],
        submit: (v) => post('complete', { reason: text(v.reason), summary: text(v.summary) || undefined }),
      };
    case 'confirm':
      return {
        title: t('Accept the result'),
        subtitle: task.title,
        confirmLabel: t('Accept the result'),
        fields: [{ name: 'reason', label: t('Comment'), kind: 'area' }],
        submit: (v) => post('verify', { decision: 'approve', reason: text(v.reason) }),
      };
    default:
      return {
        title: t('Ask for changes'),
        subtitle: task.title,
        confirmLabel: t('Ask for changes'),
        fields: [reason],
        submit: (v) => post('verify', { decision: 'reject', reason: text(v.reason) }),
      };
  }
}

export function addTaskDialog(plan: Plan, agents: readonly PlanAgent[], act: Act): PlanDialog {
  return {
    title: t('Add task'),
    confirmLabel: t('Add task'),
    fields: [
      { name: 'title', label: t('Title'), required: true },
      { name: 'instructions', label: t('Instructions'), kind: 'area', required: true },
      { name: 'agent', label: t('Agent'), kind: 'select', required: true, options: agentOptions(agents) },
      { name: 'after', label: t('Starts after'), kind: 'multiple', options: plan.tasks.map((task) => ({ value: task.id, label: task.title })) },
      { name: 'done', label: t('Done when'), kind: 'area', required: true, hint: t('A person checks this criterion.') },
    ],
    submit: (v) => {
      let number = plan.tasks.length + 1;
      while (plan.tasks.some((task) => task.id === `t${number}`)) number += 1;
      return patch(plan, act, {
        op: 'add_task',
        task: {
          id: `t${number}`,
          title: text(v.title),
          instructions: text(v.instructions),
          dependsOn: v.after,
          assignee: { kind: 'Agent', agentId: v.agent },
          doneWhen: [{ kind: 'Human', description: text(v.done) }],
        },
      });
    },
  };
}

export function limitsDialog(plan: Plan, act: Act): PlanDialog {
  return {
    title: t('Raise limits'),
    confirmLabel: t('Save limits'),
    fields: [
      { name: 'cost', label: t('Cost limit'), inDollars: true, kind: 'number', required: true, initial: plan.limits?.maxPlanCostUsd },
      { name: 'hours', label: t('Time limit (hours)'), kind: 'number', required: true, initial: spanMinutes(plan.limits?.maxPlanDuration) / 60 },
    ],
    submit: (v) => patch(plan, act, {
      op: 'set_limits',
      limits: { ...plan.limits, maxPlanCostUsd: Number(v.cost), maxPlanDuration: minutesToSpan(Number(v.hours) * 60) },
    }),
  };
}
