import React from 'react';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { ConversationStrip } from '../../../../src/features/chat/voice/conversation/ConversationStrip';
import { toPcm16 } from '../../../../src/features/chat/voice/conversation/pcm';
import { summarizeTimings } from '../../../../src/features/chat/voice/conversation/timings';
import { useVoiceConversation } from '../../../../src/features/chat/voice/conversation/useVoiceConversation';
import { createVad } from '../../../../src/features/chat/voice/conversation/vad';

const hub = vi.hoisted(() => ({
  handlers: new Map<string, (payload: unknown) => void>(),
  invoke: vi.fn(),
  send: vi.fn(),
  stop: vi.fn(),
}));

vi.mock('../../../../src/services/realtime/signalr', () => ({
  loadSignalR: async () => ({
    HttpTransportType: { WebSockets: 1 },
    LogLevel: { Warning: 3 },
    HubConnectionBuilder: class {
      withUrl() { return this; }
      configureLogging() { return this; }
      build() {
        return {
          on: (name: string, handler: (payload: unknown) => void) => hub.handlers.set(name, handler),
          onclose: () => undefined,
          start: async () => undefined,
          invoke: hub.invoke,
          send: hub.send,
          stop: hub.stop,
        };
      }
    },
  }),
}));

type Process = (event: { inputBuffer: { getChannelData: () => Float32Array } }) => void;
let feedFrame: Process | null = null;
const stopTrack = vi.fn();
const pause = vi.fn();
const played: string[] = [];
const revoked = vi.fn();

class FakeAudioContext {
  sampleRate = 16000;
  destination = {};
  createMediaStreamSource() { return { connect: () => undefined, disconnect: () => undefined }; }
  createScriptProcessor() {
    return {
      set onaudioprocess(handler: Process | null) { feedFrame = handler; },
      connect: () => undefined,
      disconnect: () => undefined,
    };
  }
  async close() {}
}

class FakeAudio {
  constructor(src: string) { played.push(src); }
  onended: (() => void) | null = null;
  onerror: (() => void) | null = null;
  pause = pause;
  async play() {}
}

const sendTurn = vi.fn();

beforeEach(() => {
  window.localStorage.clear();
  hub.handlers.clear();
  hub.send.mockReset().mockResolvedValue(undefined);
  hub.stop.mockReset().mockResolvedValue(undefined);
  hub.invoke.mockReset().mockImplementation(async (method: string) => {
    if (method === 'StartSession') return { sampleRate: 16000, maxChunkBytes: 16384, endOfSpeechSilenceMilliseconds: 320, maxUtteranceSeconds: 60 };
    return method === 'EndUtterance' ? 'turn-1' : undefined;
  });
  sendTurn.mockReset().mockResolvedValue('run-1');
  feedFrame = null;
  stopTrack.mockReset();
  pause.mockReset();
  vi.stubGlobal('AudioContext', FakeAudioContext);
  vi.stubGlobal('Audio', FakeAudio);
  played.length = 0;
  revoked.mockReset();
  Object.defineProperty(URL, 'createObjectURL', { configurable: true, value: () => 'blob:segment' });
  Object.defineProperty(URL, 'revokeObjectURL', { configurable: true, value: revoked });
  Object.defineProperty(navigator, 'mediaDevices', {
    configurable: true,
    value: { getUserMedia: vi.fn().mockResolvedValue({ getTracks: () => [{ stop: stopTrack }] }) },
  });
});

afterEach(() => vi.unstubAllGlobals());

function Screen() {
  const conversation = useVoiceConversation({ accessToken: 'token', baseUrl: '', sessionId: null, chat: 'ready', sendTurn });
  return (
    <>
      <button type="button" onClick={() => void conversation.start()}>start</button>
      <ConversationStrip conversation={conversation} />
    </>
  );
}

/** `milliseconds` of audio at 16 kHz, in frames of 64 ms. */
const feed = async (level: number, milliseconds: number) => {
  await act(async () => {
    for (let done = 0; done < milliseconds; done += 64) {
      const samples = new Float32Array(1024).fill(level);
      feedFrame?.({ inputBuffer: { getChannelData: () => samples } });
    }
  });
};

const emit = async (name: string, payload: unknown) => {
  await act(async () => hub.handlers.get(name)!(payload));
};

const startConversation = async () => {
  const view = render(<Screen />);
  await act(async () => { fireEvent.click(screen.getByText('start')); });
  await screen.findByText('Microphone on');
  return view;
};

test('a sentence is sent in pieces, answered aloud and interrupted by speaking', async () => {
  await startConversation();

  await feed(0.001, 512);
  expect(hub.send).not.toHaveBeenCalled();
  await feed(0.3, 640);
  await feed(0.001, 448);
  expect(hub.send).toHaveBeenCalledWith('SendAudio', expect.any(String));
  expect(hub.invoke).toHaveBeenCalledWith('EndUtterance');

  await emit('OnFinal', { turnId: 'turn-1', text: 'turn on the light', origin: 1 });
  expect(sendTurn).toHaveBeenCalledWith('turn on the light', 1);
  expect(hub.invoke).toHaveBeenCalledWith('SpeakRun', 'run-1', 'turn-1');

  await emit('OnSegment', { runId: 'run-1', audio: 'AA==', contentType: 'audio/wav' });
  screen.getByText('The assistant is speaking');
  // The content policy of the console plays blob: and refuses data:.
  expect(played).toEqual(['blob:segment']);

  await feed(0.3, 320);
  expect(pause).toHaveBeenCalled();
  expect(hub.invoke).toHaveBeenCalledWith('Interrupt');
  screen.getByText('Hearing you');
  expect(revoked).toHaveBeenCalledWith('blob:segment');
});

test('leaving the screen switches the microphone off', async () => {
  const view = await startConversation();

  view.unmount();

  expect(stopTrack).toHaveBeenCalled();
});

test('Escape ends the conversation and the microphone', async () => {
  await startConversation();

  await act(async () => { fireEvent.keyDown(document, { key: 'Escape' }); });

  expect(stopTrack).toHaveBeenCalled();
  expect(screen.queryByText('Microphone on')).toBeNull();
});

test('a short noise is not speech, and speech ends after the silence', () => {
  const vad = createVad({ silenceMs: 300 });
  expect(vad.push(0.3, 64)).toBeNull();
  expect(vad.push(0.001, 64)).toBeNull();
  vad.push(0.3, 100);
  expect(vad.push(0.3, 100)).toEqual({ type: 'start' });
  expect(vad.push(0.001, 200)).toBeNull();
  expect(vad.push(0.001, 100)).toEqual({ type: 'end', silenceMs: 300 });
});

test('audio is brought to 16 kHz 16-bit', () => {
  expect(toPcm16(new Float32Array(480).fill(1), 48000, 16000)).toHaveLength(320);
});

test('the times are summarized per stage and engine', () => {
  const [row] = summarizeTimings([100, 300, 200].map((ms) => ({ stage: 'voice.stt_final', engine: 'local', ms })));
  expect(row).toMatchObject({ count: 3, p50: 200, p95: 300 });
});
