// Long input: a 40,000-character message is saved as a file; the agent gets a notice with the path and reads the
// pieces it needs with read_file; the original stays readable through the large-inputs route; over the limit is a 413.
import { useFixture } from '../lib/fixtures.mjs';
import { buildNeedleText } from '../lib/text.mjs';
import { outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';

export const suite = 'long-input';

const NEEDLES = {
  87: 'NEEDLE-ONE: the vault door code is 7413-KESTREL.',
  311: 'NEEDLE-TWO: the night shift lead is called Ingrid Valtonen.',
  548: 'NEEDLE-THREE: the backup tape is stored in locker 29B.'
};

// The reader is the ops assistant of the base data: its system prompt tells it to read a saved long message in pieces.

const QUESTION = 'Question: from the log below, give (1) the vault door code, (2) the name of the night shift lead, (3) the locker of the backup tape. Quote each value exactly.\n\n';

export const scenarios = [
  {
    id: 'long-input.needles',
    title: '40k-character message: file notice, piecewise reading, needle answers, original via the large-inputs route',
    needs: ['agent:ops-assistant'],
    async run(t, ctx) {
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      const built = buildNeedleText({ lineCount: 620, needles: NEEDLES });
      const message = QUESTION + built.text;
      t.metric('messageCharacters', message.length);
      t.must('the test message is long enough to be saved as a file (over 12,000 characters)', message.length > 30_000, message.length);

      const agent = await useFixture(t, ctx, 'agent:ops-assistant');
      const started = await startRun(ctx.client, { agent: { name: agent.name }, input: message });
      const info = started.response.json.largeInput;
      t.addEvidence('runId', started.runId);
      t.addEvidence('sessionId', started.sessionId);
      t.check('the create response reports the message as saved as a file', info?.delivery === 'File', started.response.json);
      t.check('the response reports the character and line counts', info?.characters === message.length && info.lines >= 600, info);
      t.check('the response reports the host threshold (inlineInputCharacters)', started.response.json.inlineInputCharacters === 12000 || started.response.json.inlineInputCharacters > 0, started.response.json.inlineInputCharacters);

      const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 300_000 });
      const usage = usageOf(done.events);
      t.addRun(started, usage);
      t.must('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);

      // The notice, not the text, is what the history holds.
      const history = (await ctx.client.get(`/api/lari/sessions/${started.sessionId}/history`, { expect: 200 })).json;
      // The history route shows the preview plus a large-input descriptor (the model gets the notice, the UI the preview).
      const userMessage = (history ?? []).find((message) => message.role === 'user');
      t.check('the chat history holds the preview and a large-input descriptor, not the full text', Boolean(userMessage?.largeInput) && !String(userMessage.content).includes('Line 0300'), { contentLength: String(userMessage?.content ?? '').length, largeInput: userMessage?.largeInput });
      t.check('the descriptor names the saved file', Boolean(userMessage?.largeInput?.fileId), userMessage?.largeInput);

      if (info?.fileId) {
        const original = await ctx.client.get(`/api/lari/sessions/${started.sessionId}/large-inputs/${info.fileId}`, { expect: 200 });
        const body = original.text;
        t.check('the original text is visible through GET large-inputs (all needles present)', Object.values(NEEDLES).every((needle) => body.includes(needle)), `${body.length} characters`);
      }

      if (ctx.offline) {
        t.check('the offline provider received the notice as the user message (echoed)', outputText(done.events).includes('LARGE USER MESSAGE'), outputText(done.events).slice(0, 200));
        t.skipCheck('the agent reads pieces with read_file and answers the three needles', 'needs a real model', 'requires-real-provider');
      } else {
        const calls = toolCalls(done.events);
        const reads = calls.filter((call) => ['read_file', 'grep_search', 'find_in_file'].includes(call.name));
        t.check('the agent used read_file, grep_search or find_in_file on the saved file', reads.length > 0, calls.map((call) => call.name).join(','));
        const ranges = calls.filter((call) => call.name === 'read_file').map((call) => Math.abs(Number(call.args?.endLine ?? 0) - Number(call.args?.startLine ?? 0)));
        t.check('no single read_file call covered the whole file (pieces of at most 150 lines)', ranges.every((range) => range <= 150), ranges);
        t.check('no tool call failed', calls.every((call) => call.isError === false), calls.filter((call) => call.isError).map((call) => `${call.name}: ${String(call.result).slice(0, 120)}`));
        const answer = outputText(done.events);
        t.check('answer 1: the vault door code 7413-KESTREL', answer.includes('7413-KESTREL'), answer.slice(0, 400));
        t.check('answer 2: the night shift lead Ingrid Valtonen', /Ingrid Valtonen/i.test(answer), answer.slice(0, 400));
        t.check('answer 3: locker 29B', /29B/i.test(answer), answer.slice(0, 400));
        t.metric('toolCalls', calls.length);
      }
    }
  },
  {
    id: 'long-input.over-limit',
    title: 'A message over the absolute limit is refused with 413 and nothing is saved',
    needs: ['agent:minimal'],
    async run(t, ctx) {
      // No model is called: the request is refused before a run exists, so any agent will do (the minimal agent of the base data).
      const agent = await useFixture(t, ctx, 'agent:minimal');
      const sessionsBefore = (await ctx.client.get('/api/lari/sessions', { expect: 200 })).json;
      const text = 'x'.repeat(5_000_001);
      const response = await ctx.client.post('/api/lari/runs', { agentName: agent.name, input: text }, { timeoutMs: 120_000 });
      t.check('the request is refused with HTTP 413', response.status === 413, `HTTP ${response.status} ${response.text.slice(0, 200)}`);
      t.check("the error code is 'input_too_large' and names the limit", response.json?.code === 'input_too_large' && /5,?000,?000/.test(JSON.stringify(response.json)), response.json);
      const sessionsAfter = (await ctx.client.get('/api/lari/sessions', { expect: 200 })).json;
      const count = (list) => (Array.isArray(list) ? list.length : (list?.items?.length ?? 0));
      t.check('no session was left behind by the refused request', count(sessionsAfter) === count(sessionsBefore), `${count(sessionsBefore)} -> ${count(sessionsAfter)}`);
    }
  }
];
