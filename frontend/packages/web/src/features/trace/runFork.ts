import { AgentRunEventType } from '../../types';
import type { TraceStep } from '../../types/trace';

/**
 * Where a run can be repeated from: the sequence of each tool completion of this run after which no requested call is still
 * open (the server refuses a step inside a round). Each point carries the tools the run finished after it, whose effects stay.
 */
export function forkPoints(steps: TraceStep[], runId: string): Map<number, string[]> {
  const own = steps
    .filter((step) => !step.event.sourceRunId && (!step.event.runId || step.event.runId === runId))
    .sort((left, right) => left.sequence - right.sequence);
  const open = new Set<string>();
  const points: number[] = [];
  const completed: { sequence: number; name: string }[] = [];
  for (const step of own) {
    const data = step.event.data ?? {};
    if (step.type === AgentRunEventType.ToolCallRequested && Array.isArray(data.tools)) {
      for (const tool of data.tools) open.add(String(tool.callId));
    } else if (step.type === AgentRunEventType.ToolCallCompleted) {
      open.delete(String(data.toolCallId));
      completed.push({ sequence: step.sequence, name: String(data.toolName ?? '') });
      if (open.size === 0) points.push(step.sequence);
    }
  }
  return new Map(points.map((point) => [
    point,
    completed.filter((call) => call.sequence > point && call.name).map((call) => call.name),
  ]));
}
