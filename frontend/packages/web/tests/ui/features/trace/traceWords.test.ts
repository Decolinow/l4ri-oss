import { expect, test } from 'vitest';
import { localizeTraceDetail } from '../../../../dist/features/trace/TraceEventRow.js';
import { plainToolLabel } from '../../../../dist/utils/toolName.js';
import { describeRunAgent } from '../../../../dist/features/trace/RunHistoryPage.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';

test('the usage line of the runtime is written in words', () => {
  const text = localizeTraceDetail({ type: AgentRunEventType.UsageRecorded, detail: 'Input: 4 | Output: 1161 | Est. Cost: 0.002724 USD' });
  expect(text).toBe('Input: 4 | Output: 1161 | Estimated cost: US$\u00a00.002724');
});

test('the iteration line is rewritten and other text is kept', () => {
  expect(localizeTraceDetail({ type: AgentRunEventType.ModelRequestStarted, detail: 'Reiterating with tool results (Iteration 2).' }))
    .toBe('Continuing with the tool results (step 2).');
  expect(localizeTraceDetail({ type: AgentRunEventType.RunCompleted, detail: 'Input: kept | as is' })).toBe('Input: kept | as is');
});

test('the history names the default agent', () => {
  expect(describeRunAgent({ agent: { id: 'a1', name: 'DefaultAgent' } }).text).toBe('Default assistant');
});

test('writes the run lines of the runtime without English or agent ids', () => {
  const line = (detail: string) => localizeTraceDetail({ type: AgentRunEventType.DelegationCompleted, detail });
  expect(line("Run completed for agent 'DefaultAgent'.")).toBe('Run completed for agent Default assistant.');
  expect(line("Delegating to agent 'Marketing Director'.")).toBe('Delegating to agent Marketing Director.');
  expect(line("Delegation to agent '01a27697-edc1-7065-bdea-bd18cb669a26' completed.")).toBe('The delegation completed.');
});

test('names the built-in file tools in words for the people who approve', () => {
  expect(plainToolLabel('delete_file')).toBe('Delete a file');
  expect(plainToolLabel('move')).toBe('Move a file');
});
