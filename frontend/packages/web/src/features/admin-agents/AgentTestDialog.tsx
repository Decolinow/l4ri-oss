import { useEffect, useRef, useState } from 'react';
import { Button, Flex, Input, Typography } from 'antd';
import { LariDrawer } from '../../design-system/components/LariDrawer';
import { LariAlert } from '../../design-system/components';
import { LariLoader } from '../../design-system/components/LariLoader';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { normalizeAgentRunEvent } from '../../utils/normalizeRunEvent';
import { plainToolLabel } from '../../utils/toolName';
import { t } from '../../i18n';
import { useUsdToBrlRate } from '../../utils/reais';
import type { AdminAgent, AgentRunEvent } from '../../types';

const POLL_MS = 1000;
const ENDED = ['RunCompleted', 'RunFailed', 'RunCancelled'];

const dataOf = (event: AgentRunEvent) => (event.data ?? {}) as Record<string, unknown>;

/** What a test run has produced so far, read from its events. */
export function testResult(events: AgentRunEvent[]) {
  const end = events.find((event) => ENDED.includes(String(event.type)));
  const streamed = events.filter((event) => String(event.type) === 'OutputDeltaProduced').map((event) => event.message).join('');
  const tools = events
    .filter((event) => String(event.type) === 'ToolCallStarted')
    .map((event) => String(dataOf(event).toolName ?? ''))
    .filter(Boolean);
  const costUsd = events
    .filter((event) => String(event.type) === 'UsageRecorded' && dataOf(event).currency === 'USD')
    .reduce((sum, event) => sum + (Number(dataOf(event).estimatedCost) || 0), 0);
  const waiting = events.some((event) => String(event.type) === 'ApprovalRequested');
  return {
    ended: Boolean(end),
    failure: end && String(end.type) !== 'RunCompleted' ? end.message : null,
    output: String((end ? dataOf(end).output : undefined) ?? streamed),
    tools: Array.from(new Set(tools)),
    costUsd,
    waiting: !end && waiting,
  };
}

/**
 * Sends one message to the agent, in a new conversation, and shows the answer, the tools used and the cost. Inside the
 * editor it is a panel of the form (`inline`); from the list it is a side panel. With `draft` (the body a save would send) the
 * unsaved agent is run and nothing is saved.
 */
export function AgentTestDialog({ agent, onClose, inline = false, draft }: {
  agent: AdminAgent;
  onClose: () => void;
  inline?: boolean;
  draft?: () => Record<string, unknown>;
}) {
  const requestJson = useApiRequest();
  const { formatCost } = useAdminFormatters();
  const rate = useUsdToBrlRate();
  const [input, setInput] = useState('');
  const [runId, setRunId] = useState<string | null>(null);
  const [events, setEvents] = useState<AgentRunEvent[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [sending, setSending] = useState(false);
  const cursor = useRef(0);
  const sessionId = useRef<string | null>(null);
  const result = testResult(events);
  const running = sending || Boolean(runId && !result.ended && !result.waiting);

  useEffect(() => {
    if (!runId || result.ended) return undefined;
    let current = true;
    const timer = window.setTimeout(() => {
      requestJson(`/api/lari/runs/${runId}/events?afterSequence=${cursor.current}`)
        .then((value) => {
          if (!current) return;
          const next = (Array.isArray(value) ? value : [])
            .map(normalizeAgentRunEvent)
            .filter((event): event is AgentRunEvent => Boolean(event) && event!.sequence > cursor.current);
          cursor.current = Math.max(cursor.current, ...next.map((event) => event.sequence));
          // A new array even when nothing arrived: it schedules the next read.
          setEvents((previous) => [...previous, ...next]);
        })
        .catch((failure) => {
          if (current) setError(failure instanceof Error ? failure.message : t('Failed to read the test run.'));
        });
    }, POLL_MS);
    return () => { current = false; window.clearTimeout(timer); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [runId, events]);

  // A test is not one of the person's conversations: once it ends it is named as a test and archived out of the list.
  useEffect(() => {
    const id = sessionId.current;
    if (!result.ended || !id) return;
    sessionId.current = null;
    Promise.resolve(requestJson(`/api/lari/sessions/${id}`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ title: `[test] ${agent.name}`.slice(0, 100), archived: true }),
    })).catch(() => undefined);
  }, [agent.name, requestJson, result.ended]);

  const send = async () => {
    setSending(true);
    setError(null);
    setEvents([]);
    setRunId(null);
    cursor.current = 0;
    try {
      const drafted = draft
        ? await requestJson(`/api/admin/agents/${agent.id}/draft-test`, {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(draft()),
        }) as { versionId: string }
        : null;
      const started = await requestJson('/api/lari/runs', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ agentId: agent.id, input: input.trim(), ...(drafted ? { draftVersionId: drafted.versionId } : {}) }),
      }) as { runId?: string | { value?: string }; sessionId?: string };
      sessionId.current = started.sessionId ?? null;
      setRunId(typeof started.runId === 'string' ? started.runId : started.runId?.value ?? null);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : t('Failed to start the test.'));
    } finally {
      setSending(false);
    }
  };

  const title = t('Test {name}', { name: agent.name });
  const actions = (
    <>
      <Button onClick={onClose}>{t('Close')}</Button>
      <Button type="primary" loading={running} disabled={!input.trim() || running} onClick={() => void send()}>{t('Send')}</Button>
    </>
  );
  const body = (
    <>
      <Typography.Paragraph type="secondary">
        {draft
          ? t('The test uses what is in the editor without saving it (memory settings stay as saved), runs for real and counts in usage.')
          : t('The test uses the saved agent, runs for real and counts in usage.')}
      </Typography.Paragraph>
      {error && <LariAlert tone="error">{error}</LariAlert>}
      <Input.TextArea aria-label={t('Test message')} rows={3} value={input} onChange={(event) => setInput(event.target.value)} />
      <div aria-live="polite">
        {running && <LariLoader variant="inline" />}
        {result.waiting && <Typography.Paragraph>{t('The run is waiting for an approval.')}</Typography.Paragraph>}
        {result.failure && <Typography.Paragraph type="danger">{result.failure}</Typography.Paragraph>}
        {result.output && <Typography.Paragraph className="lari-u-pre-wrap">{result.output}</Typography.Paragraph>}
        {result.ended && (
          <Typography.Paragraph type="secondary">
            {[
              result.tools.length > 0 ? t('Tools used: {names}', { names: result.tools.map((name) => plainToolLabel(name)).join(', ') }) : t('No tools used'),
              result.costUsd > 0 ? t('Cost: {cost}', { cost: formatCost(rate === null ? result.costUsd : result.costUsd * rate, rate === null ? 'USD' : 'BRL') }) : '',
            ].filter(Boolean).join(' · ')}
          </Typography.Paragraph>
        )}
      </div>
    </>
  );

  return inline ? (
    <section className="agent-editor__test" aria-label={title}>
      <h2 className="agent-editor__group-title">{title}</h2>
      {body}
      <Flex gap="small" justify="flex-end">{actions}</Flex>
    </section>
  ) : (
    <LariDrawer title={title} onClose={onClose} footer={<Flex gap="small" justify="flex-end">{actions}</Flex>}>{body}</LariDrawer>
  );
}
