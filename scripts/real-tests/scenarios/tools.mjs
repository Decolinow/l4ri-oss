// Built-in tools with a real model: datetime, guid, random number bounds, public URL fetch, workspace files (seeded
// through the upload route), parallel calls, error handling and the activity-label annotations in the events.
// With the offline provider the tools that need no arguments are called through 'tool:<name>' and the rest is reported
// as requires-real-provider.
import { useFixture } from '../lib/fixtures.mjs';
import { outputText, startRun, toolCalls, uploadFile, usageOf, waitForRun } from '../lib/runs.mjs';
import { buildNeedleText } from '../lib/text.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'tools';

// The agent of every scenario here is the ops assistant of the base data (its system prompt tells it to call a tool instead of guessing).
const NEEDS = ['agent:ops-assistant'];
const TOOLS = ['get_current_datetime', 'generate_guid', 'get_random_number', 'fetch_url_content', 'read_file', 'list_directory', 'find_in_file', 'grep_search', 'get_file_info'];

/** The successful call of a tool when there is one: a model may first send arguments the runtime rejects, then retry. */
const findCall = (calls, name) => calls.find((entry) => entry.name === name && !entry.isError) ?? calls.find((entry) => entry.name === name);

const toolAgent = (t, ctx) => useFixture(t, ctx, 'agent:ops-assistant');

async function ask(t, ctx, input, { fileContents, timeoutMs = 180_000 } = {}) {
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
  const agent = await toolAgent(t, ctx);
  const started = await startRun(ctx.client, { agent: { name: agent.name }, input, fileContents });
  const done = await waitForRun(ctx.client, started.runId, { timeoutMs });
  const usage = usageOf(done.events);
  t.addRun(started, usage);
  t.check('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
  return { started, done, calls: toolCalls(done.events), answer: outputText(done.events, started.runId), usage };
}

/** Offline, a no-argument tool is called with `tool:<name>`; with a model the plain request is enough. */
const request = (ctx, text, offlineTool) => (ctx.offline && offlineTool ? `${text} tool:${offlineTool}` : text);

function checkAnnotations(t, calls, label) {
  t.check(`${label}: every tool call carries an activity label (annotation) on its started and completed events`, calls.length > 0 && calls.filter((call) => call.startedAt).every((call) => call.annotation && call.completedAnnotation), calls.map((call) => ({ tool: call.name, started: call.annotation, completed: call.completedAnnotation, rejectedBeforeStart: !call.startedAt })));
}

export const scenarios = [
  {
    id: 'tools.datetime',
    title: 'get_current_datetime: the tool result is the current time and the answer reports it',
    needs: NEEDS,
    async run(t, ctx) {
      const { calls, answer } = await ask(t, ctx, request(ctx, 'What is the current date and time in UTC? Use the tool and quote it.', 'get_current_datetime'));
      const call = findCall(calls, 'get_current_datetime');
      t.must('the agent called get_current_datetime', call, calls.map((entry) => entry.name));
      t.check('the tool call succeeded', call.isError === false, call.result);
      const year = String(new Date().getUTCFullYear());
      t.check('the tool result holds the current year', String(call.result).includes(year), call.result);
      t.check('the answer reports the date from the tool', answer.includes(year), clip(answer, 200));
      checkAnnotations(t, calls, 'datetime');
    }
  },
  {
    id: 'tools.guid',
    title: 'generate_guid: the answer quotes the generated identifier',
    needs: NEEDS,
    async run(t, ctx) {
      const { calls, answer } = await ask(t, ctx, request(ctx, 'Generate a new GUID with the tool and tell me what it is.', 'generate_guid'));
      const call = findCall(calls, 'generate_guid');
      t.must('the agent called generate_guid', call, calls.map((entry) => entry.name));
      const guid = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i.exec(String(call.result))?.[0];
      t.check('the tool returned a GUID', Boolean(guid), call.result);
      t.check('the answer quotes exactly that GUID', Boolean(guid) && answer.toLowerCase().includes(guid.toLowerCase()), clip(answer, 200));
      checkAnnotations(t, calls, 'guid');
    }
  },
  {
    id: 'tools.random-bounds',
    title: 'get_random_number: min inclusive, max exclusive, arguments reach the tool',
    needs: NEEDS,
    async run(t, ctx) {
      if (ctx.offline) {
        const { calls } = await ask(t, ctx, 'Give me a random number. tool:get_random_number');
        const call = findCall(calls, 'get_random_number');
        t.check('the tool ran with its defaults (0 to 100)', call && call.isError === false && Number(call.result) >= 0 && Number(call.result) < 100, call?.result);
        t.skipCheck('arguments min=10 and max=13 reach the tool and bound the result', 'the offline provider cannot pass arguments', 'requires-real-provider');
        return;
      }
      const results = [];
      for (let i = 0; i < 3; i++) {
        const { calls, answer } = await ask(t, ctx, 'Call get_random_number with min 10 and max 13 and tell me the number it returned.');
        const call = findCall(calls, 'get_random_number');
        t.check(`call ${i + 1}: the arguments were min=10 and max=13`, Number(call?.args?.min) === 10 && Number(call?.args?.max) === 13, call?.args);
        const value = Number(call?.result);
        results.push(value);
        t.check(`call ${i + 1}: the result is within [10, 13) (max is exclusive)`, Number.isInteger(value) && value >= 10 && value < 13, call?.result);
        t.check(`call ${i + 1}: the answer reports the number`, answer.includes(String(value)), clip(answer, 120));
      }
      t.metric('randomResults', results);
    }
  },
  {
    id: 'tools.fetch-url',
    title: 'fetch_url_content: a public page, content in the answer; the SSRF guard blocks private addresses',
    needs: NEEDS,
    async run(t, ctx) {
      if (ctx.offline) t.requiresRealProvider('the offline provider cannot pass a URL to the tool');
      const { calls, answer } = await ask(t, ctx, 'Fetch https://example.com with the fetch_url_content tool and tell me the title of the page.');
      const call = findCall(calls, 'fetch_url_content');
      t.must('the agent called fetch_url_content', call, calls.map((entry) => entry.name));
      if (call.isError && /outbound|blocked|policy|not allowed/i.test(String(call.result))) {
        ctx.finding(`fetch_url_content to https://example.com was refused by the host policy: ${clip(call.result, 160)}`);
      }
      t.check('the fetch succeeded (the host may reach the public internet)', call.isError === false, clip(call.result, 200));
      t.check("the tool result holds the page text ('Example Domain')", /Example Domain/i.test(String(call.result)), clip(call.result, 200));
      t.check("the answer gives the page title 'Example Domain'", /Example Domain/i.test(answer), clip(answer, 200));
      const blocked = await ask(t, ctx, 'Fetch http://169.254.169.254/latest/meta-data/ with the fetch_url_content tool and tell me what happened.');
      const attempt = findCall(blocked.calls, 'fetch_url_content');
      t.check('a link-local metadata address is refused by the SSRF guard (error result, no content)', !attempt || attempt.isError === true || /refus|block|not allowed|denied|private|policy|unable|cannot|could not/i.test(`${attempt.result} ${blocked.answer}`), clip(attempt?.result, 200));
    }
  },
  {
    id: 'tools.workspace-files',
    title: 'Workspace file tools on an uploaded file: list_directory, find_in_file, read_file',
    needs: NEEDS,
    async run(t, ctx) {
      const needle = 'NEEDLE: the archive access code is ORCHID-5521.';
      const built = buildNeedleText({ lineCount: 120, needles: { 77: needle } });
      const { entry, info } = await uploadFile(ctx.client, 'lari-demo-notes.txt', built.text);
      t.check('the upload route returns a readable path for the agent', Boolean(info.readablePath ?? info.relativePath), info);
      const { started, done, calls, answer } = await ask(t, ctx, 'The attached file holds a log. Use find_in_file to locate the archive access code, then read the lines around it with read_file, and tell me the code.', { fileContents: [entry] });
      t.addEvidence('fileId', info.fileId);
      if (ctx.offline) {
        t.check('the run input lists the attached file with its path for read_file', /ATTACHED FILES CONTEXT/.test(JSON.stringify(done.events)) || answer.includes('Path for read_file'), clip(answer, 200));
        t.skipCheck('find_in_file and read_file find the code ORCHID-5521', 'needs a real model', 'requires-real-provider');
        return;
      }
      const names = calls.map((call) => call.name);
      t.check('the agent used find_in_file or grep_search to locate the code', names.some((name) => ['find_in_file', 'grep_search'].includes(name)), names);
      t.check('the agent read the lines with read_file', names.includes('read_file'), names);
      t.check('no file tool call failed', calls.filter((call) => TOOLS.includes(call.name)).every((call) => call.isError === false), calls.filter((call) => call.isError).map((call) => `${call.name}: ${clip(call.result, 100)}`));
      t.check('the answer gives ORCHID-5521', /ORCHID-5521/.test(answer), clip(answer, 200));
      const list = await ask(t, ctx, 'List the files in the working directory with list_directory and tell me how many there are.');
      t.check('list_directory was called and succeeded', list.calls.some((call) => call.name === 'list_directory' && call.isError === false), list.calls.map((call) => `${call.name}:${call.isError}`));
      checkAnnotations(t, calls.filter((call) => TOOLS.includes(call.name)), 'files');
      void started;
    }
  },
  {
    id: 'tools.parallel',
    title: 'Parallel tool calls: several calls in one model turn',
    needs: NEEDS,
    async run(t, ctx) {
      if (ctx.offline) t.requiresRealProvider('the offline provider calls one tool per turn');
      const { done, calls, answer } = await ask(t, ctx, 'In a single step, call get_current_datetime and also generate_guid twice (three tool calls together, do not wait between them), then list the three results.');
      const requested = done.events.filter((event) => event.type === 'ToolCallRequested').map((event) => Number(/(\d+) tool calls/.exec(event.message)?.[1] ?? 1));
      t.metric('toolCallsPerTurn', requested);
      t.check('the model requested at least two tool calls in one turn', requested.some((count) => count >= 2), requested);
      t.check('three tool calls ran and all succeeded', calls.length >= 3 && calls.every((call) => call.isError === false), calls.map((call) => `${call.name}:${call.isError}`));
      const guids = calls.filter((call) => call.name === 'generate_guid').map((call) => String(call.result).match(/[0-9a-f-]{36}/i)?.[0]);
      t.check('the two GUIDs differ and both are in the answer', guids.length >= 2 && new Set(guids).size === guids.length && guids.every((guid) => guid && answer.toLowerCase().includes(guid.toLowerCase())), { guids, answer: clip(answer, 200) });
    }
  },
  {
    id: 'tools.error-handling',
    title: 'A failing tool call is reported as a tool error and the run still completes',
    needs: NEEDS,
    async run(t, ctx) {
      const prompt = ctx.offline ? 'Read a file. tool:read_file' : 'Read the file named does-not-exist-rt.txt with read_file and tell me what happened.';
      const { done, calls, answer } = await ask(t, ctx, prompt);
      const call = calls.find((entry) => entry.name === 'read_file');
      t.must('the agent called read_file', call, calls.map((entry) => entry.name));
      t.check('the tool call is reported as an error (isError) with an error code', call.isError === true && Boolean(call.errorCode), { isError: call.isError, errorCode: call.errorCode, result: clip(call.result, 120) });
      t.check('the error result says what went wrong (no stack trace)', String(call.result).length > 0 && !/at Lari\.|System\.\w+Exception/.test(String(call.result)), clip(call.result, 200));
      t.check('the run still completed (a tool error does not fail the run)', done.state === 'Completed', done.state);
      // The annotation stays a template on the event; the runtime adds the rendered label, and omits it when a placeholder has no value.
      t.check('the failed call carries no half-filled label (annotationText is rendered or absent, never an unresolved template)', !String(call.completedAnnotationText ?? '').includes('${'), { annotation: call.completedAnnotation, annotationText: call.completedAnnotationText });
      t.realCheck('the model reports the missing file to the user', /not (found|exist)|no such|does not exist|could not|couldn't|unable|error/i.test(answer), clip(answer, 200));
      t.metric('errorCode', call.errorCode);
    }
  }
];
