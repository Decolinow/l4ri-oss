import React from 'react';
import { beforeEach, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { PlanDetailPage } from '../../../../dist/features/plans/PlanDetailPage.js';
import { PlanListPage } from '../../../../dist/features/plans/PlanListPage.js';
import { PlanChatCard, planIdOfCall } from '../../../../dist/features/chat/PlanChatCard.js';
import { attentionOf, eventText, minutesToSpan, progressOf, readPlan, spanMinutes } from '../../../../dist/features/plans/plansApi.js';

const auth = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  profile: { roles: [] as string[], permissions: [] as string[] },
}));

vi.mock('../../../../dist/app/AuthContext.js', () => ({ useAuth: () => auth }));

const planId = `plan_${'a'.repeat(32)}`;
const task = (id: string, title: string, status: string, extra: object = {}) => ({
  id, title, status, instructions: 'Do it.', assignee: { kind: 'Agent', agentId: 'agent-1' },
  doneWhen: [{ kind: 'Rubric', description: 'Cites sources' }], ...extra,
});
const plan = (extra: object = {}) => ({
  id: planId, title: 'Editorial week', goal: 'Five posts.', status: 'AwaitingApproval', version: 4, spentUsd: 0, estimatedUsd: 3,
  limits: { maxPlanCostUsd: 20, maxPlanDuration: '1.00:00:00', maxParallelTasks: 3, maxAttemptsPerTask: 3 },
  tasks: [task('t1', 'Research sources', 'Pending'), task('t2', 'Write posts', 'Pending', { dependsOn: ['t1'] })],
  ...extra,
});

const answer = (body: unknown, status = 200) => ({ ok: status < 300, status, json: async () => body, headers: new Headers() });
let current: ReturnType<typeof plan>;
let approveStatus = 200;

beforeEach(() => {
  current = plan();
  approveStatus = 200;
  auth.profile = { roles: [], permissions: ['lari.plans.read', 'lari.plans.manage', 'lari.plans.approve'] };
  auth.apiFetch.mockReset().mockImplementation(async (path: string) => {
    if (path === '/api/lari/agents') return answer([{ id: 'agent-1', name: 'Researcher' }]);
    if (path.includes('/events')) return answer([]);
    if (path.endsWith('/approve')) return answer({}, approveStatus);
    if (path.startsWith('/api/lari/plans?')) return answer({ items: [current], total: 1 });
    return answer(current);
  });
});

const calls = (suffix: string) => auth.apiFetch.mock.calls.filter(([path]) => String(path).endsWith(suffix));
const detail = () => render(<PlanDetailPage planId={planId} onBack={vi.fn()} onOpenRun={vi.fn()} />);

test('reviews everything before approving and sends the version that was seen', async () => {
  detail();
  const review = await screen.findByTestId('plan-review');
  expect(within(review).getAllByText(/Researcher/).length).toBeGreaterThan(0);
  expect(within(review).getByText(/after: Research sources/)).toBeInTheDocument();
  fireEvent.click(within(review).getByRole('button', { name: /^Approve plan \(estimated/ }));
  await waitFor(() => expect(calls('/approve')).toHaveLength(1));
  expect(JSON.parse(calls('/approve')[0][1].body)).toEqual({ version: 4 });
});

test('names the writing tools outside the table and shows what the reviewer scores', async () => {
  current = plan({
    tasks: [task('t1', 'Save the draft', 'Pending', {
      writeTools: ['marketing_save_copy_draft'],
      doneWhen: [{ kind: 'Rubric', description: 'The draft is good', criteria: [{ name: 'Slogan', description: 'Holds the slogan' }] }],
    })],
  });
  detail();
  const tools = await screen.findByTestId('plan-write-tools');
  expect(within(tools).getByText('Marketing save copy draft')).toBeInTheDocument();
  expect(tools.closest('table')).toBeNull();
  expect(screen.queryByText('marketing_save_copy_draft')).toBeNull();
  expect(screen.getByText('Slogan: Holds the slogan')).toBeInTheDocument();
});

test('a plan that needs nothing has no attention label in the list', async () => {
  current = plan({ status: 'Completed' });
  render(<PlanListPage onOpenPlan={vi.fn()} />);
  await screen.findByText('Editorial week');
  expect(screen.queryByText('Needs attention')).toBeNull();
});

test('rereads the plan when the approval was for an old version', async () => {
  approveStatus = 409;
  detail();
  fireEvent.click(await screen.findByRole('button', { name: /^Approve plan \(estimated/ }));
  expect(await screen.findByText(/changed in the meantime/)).toBeInTheDocument();
});

test('offers no decision without the permissions', async () => {
  auth.profile = { roles: [], permissions: ['lari.plans.read'] };
  detail();
  await screen.findByTestId('plan-review');
  expect(screen.queryByRole('button', { name: /^Approve plan \(estimated/ })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Cancel plan' })).toBeNull();
});

test('the list says why a plan needs attention and never approves', async () => {
  const onOpen = vi.fn();
  render(<PlanListPage onOpenPlan={onOpen} />);
  expect(await screen.findByText('Waiting for your approval')).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: /approve/i })).toBeNull();
});

test('the list hides test plans until "Show tests" is turned on', async () => {
  current = plan({ title: 'QA plan' });
  render(<PlanListPage onOpenPlan={vi.fn()} />);
  expect(await screen.findByText('Only tests here. Turn on "Show tests" to see them.')).toBeInTheDocument();
  fireEvent.click(screen.getByRole('switch', { name: 'Show tests' }));
  expect(await screen.findByText('Waiting for your approval')).toBeInTheDocument();
  fireEvent.click(screen.getByRole('switch', { name: 'Show tests' }));
});

test('a task that waits for a person shows the full output and its actions', async () => {
  current = plan({
    status: 'Running',
    tasks: [task('t1', 'Research sources', 'Verifying', {
      doneWhen: [{ kind: 'Human', description: 'You like it' }], outputs: { summary: 'Ten sources found.' },
    })],
  });
  detail();
  expect((await screen.findAllByText('Ten sources found.')).length).toBeGreaterThan(0);
  expect(screen.getByRole('button', { name: 'Accept the result' })).toBeInTheDocument();
});

test('the chat card approves with the version it shows and leads to the plan', async () => {
  const onOpen = vi.fn();
  render(<PlanChatCard planId={planId} onOpenPlan={onOpen} />);
  fireEvent.click(await screen.findByRole('button', { name: 'Open the plan' }));
  expect(onOpen).toHaveBeenCalledWith(planId);
  fireEvent.click(screen.getByRole('button', { name: /^Approve plan \(estimated/ }));
  await waitFor(() => expect(calls('/approve')).toHaveLength(1));
  expect(JSON.parse(calls('/approve')[0][1].body)).toEqual({ version: 4 });
});

test('reads ids, spans, progress and reasons', () => {
  expect(planIdOfCall('plan_start', `Plan ${planId}: Draft`)).toBe(planId);
  expect(planIdOfCall('other', planId)).toBeNull();
  expect(spanMinutes('1.02:30:00')).toBe(1590);
  expect(minutesToSpan(1590)).toBe('1.02:30:00');
  const read = readPlan(plan({ status: 'paused', pausedReason: 'Budget' }));
  expect(attentionOf(read)).toBe('Cost limit reached');
  expect(progressOf(read)).toEqual({ done: 0, total: 2 });
});

test('the sentences of the planner and of a check read without ids', () => {
  expect(eventText('Plan validated with 2 tasks.')).toBe('Plan validated with 2 tasks.');
  expect(eventText('Edited: edit_task.')).toBe('');
  expect(eventText('Task t1 reported.')).toBe('');
  expect(eventText('Task Write the text was approved by a person.')).toBe('Approved by a person.');
});
