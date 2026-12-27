import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { reconstructHistory } from '../../../dist/features/chat/reconstructHistory.js';
import { AgentRunEventType } from '../../../dist/types/index.js';

function event(overrides = {}) {
  return {
    type: AgentRunEventType.OutputDeltaProduced,
    message: '',
    timestamp: '2026-01-01T00:00:00Z',
    sequence: 1,
    runId: 'root-1',
    tenantId: 'default',
    ...overrides,
  };
}

function fields(value, keys) {
  return Object.fromEntries(keys.map((key) => [key, value?.[key]]));
}

describe('reconstructHistory', () => {
  it('keeps user messages and system-less messages untouched', () => {
    const [message] = reconstructHistory(
      [{ id: 'u-1', role: 'user', content: 'Hi', createdAt: '2026-01-01T00:00:00Z' }],
      []
    );
    assert.deepEqual(fields(message, ['id', 'role', 'content']), { id: 'u-1', role: 'user', content: 'Hi' });
    assert.deepEqual(message.toolCalls, []);
    assert.deepEqual(message.timeline, []);
  });

  it('keeps what the host reports about a user message that was saved as a file', () => {
    const largeInput = { fileId: 'f1', fileName: 'message-1.txt', characters: 200000, lines: 4000, approxTokens: 50000, delivery: 'File' };
    const [message, plain] = reconstructHistory(
      [
        { id: 'u-1', role: 'user', content: 'the preview', createdAt: '2026-01-01T00:00:00Z', largeInput },
        { id: 'u-2', role: 'user', content: 'Hi', createdAt: '2026-01-01T00:00:01Z' },
      ],
      []
    );
    assert.deepEqual(message.largeInput, largeInput);
    assert.equal(message.content, 'the preview');
    assert.equal('largeInput' in plain, false);
  });

  it('reconstructs toolCalls and timeline for an assistant message by replaying its events', () => {
    const events = [
      event({ type: AgentRunEventType.ToolCallStarted, sequence: 1, runId: 'root-1',
        data: { toolCallId: 'call-1', toolName: 'search', arguments: {} } }),
      event({ type: AgentRunEventType.ToolCallCompleted, sequence: 2, runId: 'root-1',
        data: { toolCallId: 'call-1', isError: false, result: 'ok' } }),
    ];
    const [message] = reconstructHistory(
      [{ id: 'a-1', role: 'assistant', content: 'The final answer.', createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' }],
      events
    );
    assert.deepEqual(fields(message.toolCalls?.[0], ['id', 'toolName', 'status']), {
      id: 'call-1', toolName: 'search', status: 'completed',
    });
    assert.equal(message.timeline?.some((item) => item.kind === 'tool'), true);
  });

  it('reconstructs a nested delegation chain the same way the live reducer would', () => {
    const events = [
      event({ type: AgentRunEventType.DelegationStarted, sequence: 1, runId: 'root-1',
        data: { toolCallId: 'delegate-1', targetAgentName: 'Researcher', childRunId: 'child-1', task: 'Research' } }),
      event({ type: AgentRunEventType.OutputDeltaProduced, sequence: 2, runId: 'root-1', sourceRunId: 'child-1',
        agentName: 'Researcher', data: 'Corporate data found.' }),
    ];
    const [message] = reconstructHistory(
      [{ id: 'a-1', role: 'assistant', content: 'Here is what I found.', createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' }],
      events
    );
    const delegationCard = message.timeline?.find((item) => item.kind === 'delegation');
    assert.deepEqual(fields(delegationCard, ['runId', 'agentName', 'content']), {
      runId: 'child-1', agentName: 'Researcher', content: 'Corporate data found.',
    });
  });

  it('groups native child events by root and keeps their output under the delegation card', () => {
    const events = [
      event({ type: AgentRunEventType.DelegationStarted, sequence: 1, runId: 'root-1', rootRunId: 'root-1',
        data: { toolCallId: 'delegate-1', targetAgentName: 'Researcher', childRunId: 'child-1', task: 'Research' } }),
      event({ type: AgentRunEventType.OutputDeltaProduced, sequence: 2, runId: 'child-1', rootRunId: 'root-1',
        agentName: 'Researcher', data: 'Native child output.' }),
    ];
    const [message] = reconstructHistory(
      [{ id: 'a-1', role: 'assistant', content: 'Root answer.', createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' }],
      events
    );
    const delegationCard = message.timeline?.find((item) => item.kind === 'delegation');
    assert.deepEqual(fields(delegationCard, ['runId', 'content']), {
      runId: 'child-1', content: 'Native child output.',
    });
  });

  it('retains an empty assistant turn when an approval event is present', () => {
    const [message] = reconstructHistory(
      [{ id: 'a-approval', role: 'assistant', content: '', createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' }],
      [event({ type: AgentRunEventType.ApprovalRequested, runId: 'root-1',
        data: { toolCallId: 'call-1', toolName: 'send_email', arguments: { to: 'user@example.com' } } })]
    );
    assert.deepEqual(fields(message.toolCalls?.[0], ['toolCallId', 'status']), {
      toolCallId: 'call-1', status: 'pending_approval',
    });
  });

  it('always uses the persisted content, not text re-derived from replaying events', () => {
    const [message] = reconstructHistory(
      [{ id: 'a-1', role: 'assistant', content: 'Final persisted answer.', createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' }],
      [event({ type: AgentRunEventType.OutputDeltaProduced, sequence: 1, runId: 'root-1', data: 'Streamed draft text.' })]
    );
    assert.equal(message.content, 'Final persisted answer.');
  });

  it('leaves an assistant message with no runId or no matching events untouched beyond the empty defaults', () => {
    const [withoutRunId, withoutEvents] = reconstructHistory([
      { id: 'a-1', role: 'assistant', content: 'No run id on this one.', createdAt: '2026-01-01T00:00:01Z' },
      { id: 'a-2', role: 'assistant', content: 'No events for this run.', createdAt: '2026-01-01T00:00:02Z', runId: 'root-2' },
    ], []);
    assert.equal(withoutRunId.content, 'No run id on this one.');
    assert.equal(withoutEvents.content, 'No events for this run.');
    assert.deepEqual(withoutEvents.toolCalls, []);
  });

  it('only replays events belonging to the message it is reconstructing', () => {
    const events = [
      event({ type: AgentRunEventType.ToolCallStarted, sequence: 1, runId: 'root-1',
        data: { toolCallId: 'call-a', toolName: 'a', arguments: {} } }),
      event({ type: AgentRunEventType.ToolCallStarted, sequence: 1, runId: 'root-2',
        data: { toolCallId: 'call-b', toolName: 'b', arguments: {} } }),
    ];
    const [first, second] = reconstructHistory([
      { id: 'a-1', role: 'assistant', content: 'First turn.', createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' },
      { id: 'a-2', role: 'assistant', content: 'Second turn.', createdAt: '2026-01-01T00:00:02Z', runId: 'root-2' },
    ], events);
    assert.deepEqual(first.toolCalls?.map((tool) => tool.toolName), ['a']);
    assert.deepEqual(second.toolCalls?.map((tool) => tool.toolName), ['b']);
  });

  it('deduplicates repeated durable events before replaying the timeline', () => {
    const output = event({ eventId: 'event-1', type: AgentRunEventType.OutputDeltaProduced,
      sequence: 1, runId: 'root-1', data: 'Hello world' });
    const [message] = reconstructHistory(
      [{ id: 'a-1', role: 'assistant', content: 'Hello world', createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' }],
      [output, output]
    );
    const contentItems = message.timeline?.filter((item) => item.kind === 'content') ?? [];
    assert.equal(contentItems.length, 1);
    assert.equal(contentItems[0].content, 'Hello world');
  });
  describe('a tool-call turn persisted as several assistant messages of one run', () => {
    const toolRunEvents = [
      event({ type: AgentRunEventType.ToolCallStarted, sequence: 1, runId: 'root-1',
        data: { toolCallId: 'call-1', toolName: 'generate_guid', arguments: {} } }),
      event({ type: AgentRunEventType.ToolCallCompleted, sequence: 2, runId: 'root-1',
        data: { toolCallId: 'call-1', isError: false, result: 'abc' } }),
      event({ type: AgentRunEventType.OutputDeltaProduced, sequence: 3, runId: 'root-1', data: 'Final reply.' }),
    ];
    const user = { id: 'u-1', role: 'user', content: 'Run it', createdAt: '2026-01-01T00:00:00Z', runId: 'root-1' };

    it('shows the reply once: the empty tool-round message is folded into the final reply', () => {
      const result = reconstructHistory([
        user,
        { id: 'a-tool', role: 'assistant', content: '', createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' },
        { id: 'a-final', role: 'assistant', content: 'Final reply.', createdAt: '2026-01-01T00:00:02Z', runId: 'root-1' },
      ], toolRunEvents);
      assert.deepEqual(result.map((message) => message.id), ['u-1', 'a-final']);
      const replies = result.flatMap((message) => message.timeline ?? [])
        .filter((item) => item.kind === 'content');
      assert.equal(replies.length, 1);
      assert.equal(result[1].toolCalls?.length, 1);
    });

    it('also folds a tool-round message whose text is already in the replayed timeline', () => {
      const result = reconstructHistory([
        user,
        { id: 'a-tool', role: 'assistant', content: 'Final reply.', createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' },
        { id: 'a-final', role: 'assistant', content: 'Final reply.', createdAt: '2026-01-01T00:00:02Z', runId: 'root-1' },
      ], toolRunEvents);
      assert.deepEqual(result.map((message) => message.id), ['u-1', 'a-final']);
    });

    it('folds a tool-round preamble that streamed as several deltas with different whitespace', () => {
      const preamble = "  I'll look that up.\n\nChecking two sources first.\n";
      const events = [
        event({ type: AgentRunEventType.OutputDeltaProduced, sequence: 1, runId: 'root-1', data: "  I'll look" }),
        event({ type: AgentRunEventType.OutputDeltaProduced, sequence: 2, runId: 'root-1', data: ' that up.\n\n' }),
        event({ type: AgentRunEventType.OutputDeltaProduced, sequence: 3, runId: 'root-1', data: 'Checking two sources first.' }),
        event({ type: AgentRunEventType.ToolCallStarted, sequence: 4, runId: 'root-1',
          data: { toolCallId: 'call-1', toolName: 'search', arguments: {} } }),
        event({ type: AgentRunEventType.ToolCallCompleted, sequence: 5, runId: 'root-1',
          data: { toolCallId: 'call-1', isError: false, result: 'ok' } }),
        event({ type: AgentRunEventType.OutputDeltaProduced, sequence: 6, runId: 'root-1', data: 'Here is the answer.' }),
      ];
      const result = reconstructHistory([
        user,
        { id: 'a-tool', role: 'assistant', content: preamble, createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' },
        { id: 'a-final', role: 'assistant', content: 'Here is the answer.', createdAt: '2026-01-01T00:00:02Z', runId: 'root-1' },
      ], events);
      assert.deepEqual(result.map((message) => message.id), ['u-1', 'a-final']);
      const texts = (result[1].timeline ?? []).filter((item) => item.kind === 'content').map((item) => item.content);
      assert.equal(texts.length, 2);
      assert.match(texts[0], /Checking two sources first\./);
    });

    it('keeps both messages before the event log has loaded, and when text is not in the events', () => {
      const raw = [
        user,
        { id: 'a-tool', role: 'assistant', content: 'Checking now.', createdAt: '2026-01-01T00:00:01Z', runId: 'root-1' },
        { id: 'a-final', role: 'assistant', content: 'Final reply.', createdAt: '2026-01-01T00:00:02Z', runId: 'root-1' },
      ];
      assert.equal(reconstructHistory(raw, []).length, 3);
      assert.equal(reconstructHistory(raw, toolRunEvents).length, 3);
    });
  });
});

describe('reconstructHistory with media parts', () => {
  const part = (overrides = {}) => ({
    mediaId: 'm-1',
    kind: 'video',
    contentType: 'video/mp4',
    sizeBytes: 2048,
    fileName: 'clip.mp4',
    width: 640,
    height: 360,
    durationSeconds: 4,
    posterMediaId: 'm-1-poster',
    expiresAt: '2026-01-08T00:00:00Z',
    state: 'available',
    ...overrides,
  });
  const base = { role: 'assistant', content: 'Here is your video.', createdAt: '2026-01-01T00:00:00Z' };

  it('maps mediaParts to media timeline items after the message text', () => {
    const [message] = reconstructHistory([{ ...base, id: 'a-1', mediaParts: [part()] }], []);
    assert.deepEqual(message.timeline.map((item) => item.kind), ['content', 'media']);
    assert.equal(message.timeline[0].content, 'Here is your video.');
    assert.equal(message.timeline[1].media.mediaId, 'm-1');
    assert.equal(message.timeline[1].media.posterMediaId, 'm-1-poster');
    assert.ok(message.timeline[1].sequence > message.timeline[0].sequence);
    assert.equal(message.content, 'Here is your video.');
  });

  it('reads the parts from metadata as a JSON string and keeps expired and deleted states', () => {
    const parts = [part(), part({ mediaId: 'm-2', state: 'expired' }), part({ mediaId: 'm-3', state: 'deleted' })];
    const [message] = reconstructHistory([{ ...base, id: 'a-2', metadata: { mediaParts: JSON.stringify(parts) } }], []);
    assert.deepEqual(message.timeline.filter((item) => item.kind === 'media').map((item) => item.media.state), ['available', 'expired', 'deleted']);
  });

  it('drops malformed and duplicate parts and tolerates broken JSON', () => {
    const [message] = reconstructHistory([{
      ...base,
      id: 'a-3',
      mediaParts: [part(), part(), { kind: 'video' }, part({ mediaId: 'x', kind: 'hologram' }), part({ mediaId: 'y', expiresAt: 'soon' }), null],
    }], []);
    assert.deepEqual(message.timeline.filter((item) => item.kind === 'media').map((item) => item.media.mediaId), ['m-1']);
    const [broken] = reconstructHistory([{ ...base, id: 'a-4', metadata: { mediaParts: '{not json' } }], []);
    assert.deepEqual(broken.timeline, []);
  });

  it('leaves a message without media exactly as before', () => {
    const [message] = reconstructHistory([{ ...base, id: 'a-5' }], []);
    assert.deepEqual(message.timeline, []);
  });

  it('puts media after the replayed run timeline and keeps a media-only message of that run visible', () => {
    const events = [event({ runId: 'run-1', sequence: 1, message: 'Answer' })];
    const messages = reconstructHistory([
      { ...base, id: 'a-6', content: '', runId: 'run-1', mediaParts: [part()] },
      { ...base, id: 'a-7', content: 'Answer', runId: 'run-1' },
    ], events);
    assert.equal(messages.length, 2);
    const carrier = messages[1];
    assert.ok(carrier.timeline.some((item) => item.kind === 'content'));
    assert.equal(messages[0].timeline.at(-1).kind, 'media');
  });

  it('keeps an image-only user message in history', () => {
    const [message] = reconstructHistory([{ id: 'u-image', role: 'user', content: '', createdAt: base.createdAt, mediaParts: [part({ kind: 'image', mediaId: 'img' })] }], []);
    assert.equal(message.role, 'user');
    assert.equal(message.timeline[0].media.mediaId, 'img');
  });
  it('adds media to a user message without a text item', () => {
    const [message] = reconstructHistory([{ id: 'u-1', role: 'user', content: 'Look', createdAt: base.createdAt, mediaParts: [part({ kind: 'image', mediaId: 'img' })] }], []);
    assert.deepEqual(message.timeline.map((item) => item.kind), ['media']);
  });
});

describe('reconstructHistory: runs that ended without an answer', () => {
  const user = (id, runId, content) => ({ id, role: 'user', content, runId, createdAt: '2026-01-01T00:00:00Z' });
  const failedRun = (runId) => [
    event({ type: AgentRunEventType.RunStarted, sequence: 1, runId }),
    event({ type: AgentRunEventType.RunFailed, sequence: 2, runId, message: 'The model is not available.' }),
  ];

  it('shows the failed turn after the question it failed on', () => {
    const messages = reconstructHistory([user('u-1', 'root-1', 'Hi')], failedRun('root-1'));

    assert.deepEqual(messages.map((message) => message.role), ['user', 'assistant']);
    assert.deepEqual(fields(messages[1], ['runId', 'status']), { runId: 'root-1', status: 'failed' });
    assert.match(JSON.stringify(messages[1]), /The model is not available\./);
  });

  it('adds nothing for a run that is still going', () => {
    const messages = reconstructHistory([user('u-1', 'root-1', 'Hi')], failedRun('root-1').slice(0, 1));

    assert.deepEqual(messages.map((message) => message.role), ['user']);
  });

  it('shows a question that was retried once', () => {
    const messages = reconstructHistory(
      [
        user('u-1', 'root-1', 'Hi'),
        user('u-2', 'root-2', 'Hi'),
        { id: 'a-2', role: 'assistant', content: 'Hello.', runId: 'root-2', createdAt: '2026-01-01T00:00:05Z' },
      ],
      failedRun('root-1')
    );

    assert.deepEqual(messages.map((message) => message.id), ['u-2', 'a-2']);
  });

  it('keeps a failed question that was followed by a different one', () => {
    const messages = reconstructHistory([user('u-1', 'root-1', 'Hi'), user('u-2', 'root-2', 'Bye')], failedRun('root-1'));

    assert.deepEqual(messages.map((message) => message.role), ['user', 'assistant', 'user']);
  });
});
