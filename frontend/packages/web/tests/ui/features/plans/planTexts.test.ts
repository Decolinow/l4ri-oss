import { expect, test } from 'vitest';
import { invalidLimitLines } from '../../../../dist/features/admin-settings/planLimitProblems.js';
import { storageNoteText } from '../../../../dist/features/admin-status/storageNote.js';
import { eventTaskId } from '../../../../dist/features/plans/plansApi.js';

test('every limit out of range is one line with the name of the form', () => {
  expect(invalidLimitLines(
    [{ message: 'MaxTasks must be between 1 and 100.' }, { message: 'PlannerModel is required.' }],
    [{ name: 'maxTasks', label: 'Most tasks in a plan' }],
  )).toEqual(['Most tasks in a plan: must be between 1 and 100.', 'PlannerModel is required.']);
});

test('a journal line without a task id takes it from the sentence', () => {
  expect(eventTaskId({ sequence: 1, kind: 'TaskReported', at: '2026-12-24T00:00:00Z', summary: 'Task t4 reported.' })).toBe('t4');
});

test('a storage note keeps its figure and any sentence it does not know', () => {
  expect(storageNoteText('A listing stops after 100,000 objects; the figures of a truncated provider are lower bounds. Something new.'))
    .toBe('A listing stops after 100,000 objects; the figures of a truncated provider are lower bounds. Something new.');
});
