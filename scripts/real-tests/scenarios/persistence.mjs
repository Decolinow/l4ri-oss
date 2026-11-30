// Persistence in two phases around a host update. --phase prepare writes marker data (an agent, a secret, a harmless
// module parameter, a chat session with a run, and a small RAG collection when an embedder exists) and keeps it;
// the owner then updates the stack (scripts/local-stack.sh update); --phase verify checks every marker survived and
// removes it. The marker file (ids and names only, never a secret value) is written under scripts/real-tests/.state.
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { createCollection, listDocuments, pickEmbeddingProvider, searchCollection, uploadDocument, waitIndexed } from '../lib/rag.mjs';
import { outputText, startRun, usageOf, waitForRun } from '../lib/runs.mjs';

export const suite = 'persistence';

const PARAM = { module: 'openrouter', name: 'SiteName' };

function markerPath(ctx) {
  const id = createHash('sha256').update(`${ctx.client.url}|${ctx.client.tenant}`).digest('hex').slice(0, 12);
  mkdirSync(ctx.stateDir, { recursive: true });
  return join(ctx.stateDir, `persistence-${id}.json`);
}

export const scenarios = [
  {
    id: 'persistence.prepare',
    title: 'Phase 1: write the marker data and keep it',
    async run(t, ctx) {
      if (ctx.args.phase !== 'prepare') t.skip('run with --phase prepare (before the host update)');
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      const info = (await ctx.client.get('/api/admin/modules/persistence', { expect: 200 })).json;
      t.metric('backendBeforeUpdate', info.backend);
      if (info.backend === 'memory' && !ctx.offline) t.check('the host keeps its state in a durable store (not memory)', false, 'the backend is memory: nothing would survive an update');
      const marker = { version: 1, stamp: ctx.stamp, prefix: ctx.prefix, url: ctx.client.url, tenant: ctx.client.tenant, backend: info.backend, createdAt: new Date().toISOString() };

      const agent = await ctx.createAgent('persist-agent', { name: ctx.persist('agent'), body: { systemPrompt: `You are the persistence marker agent ${ctx.stamp}. Reply briefly.` } });
      marker.agent = { id: agent.id, name: agent.name, systemPrompt: agent.systemPrompt };
      t.addEvidence('agentId', agent.id);

      marker.secretKey = ctx.persist('secret');
      await ctx.client.post('/api/admin/secrets', { key: marker.secretKey, value: `harness-value-${ctx.stamp}` }, { expect: 204 });
      t.check('the secret was stored', (await ctx.client.get('/api/admin/secrets', { expect: 200 })).json.includes(marker.secretKey), 'secret not listed');

      const before = await ctx.setModuleParameter(PARAM.module, PARAM.name, `rt-${ctx.stamp}`, { restore: false });
      marker.param = { ...PARAM, value: `rt-${ctx.stamp}`, previous: before?.value ?? '' };
      const stored = (await ctx.client.get(`/api/admin/modules/${PARAM.module}/parameters`, { expect: 200 })).json;
      const row = (stored.parameters ?? stored).find((entry) => entry.name === PARAM.name);
      t.check(`the module parameter ${PARAM.module}.${PARAM.name} was stored`, row?.value === marker.param.value, row?.value);

      const started = await startRun(ctx.client, { agent: { name: agent.name }, input: `persistence marker ${ctx.stamp}` });
      const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
      t.addRun(started, usageOf(done.events));
      t.must('the marker run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      marker.session = { sessionId: started.sessionId, runId: started.runId, answer: outputText(done.events, started.runId).slice(0, 200), eventCount: done.events.length };

      const provider = pickEmbeddingProvider(ctx);
      if (provider) {
        const probeDims = ctx.offline ? 1536 : null;
        // The size of a real embedding is measured by the rag suite; here a collection of the module default size is tried.
        const dimensions = probeDims ?? (provider.name === 'google-gemini' ? 3072 : 1536);
        try {
          const collection = await createCollection(ctx, { name: ctx.persist('docs'), dimensions, module: provider.name });
          const doc = await uploadDocument(ctx, collection.id, { fileName: 'persist.md', title: ctx.persist('persist.md'), content: `# Persistence marker\n\nThe persistence marker phrase is basalt-heron-${ctx.stamp}.\n` });
          const state = await waitIndexed(ctx, collection.id, { timeoutMs: 120_000 });
          t.check('the marker RAG document is Ready', state.ready.length === 1, doc.error ?? state.failed.map((d) => d.error));
          marker.rag = { collectionId: collection.id, name: collection.name, documentId: doc.doc?.id, phrase: `basalt-heron-${ctx.stamp}`, chunks: state.chunks };
        } catch (error) {
          t.skipCheck('RAG marker collection', `could not be created: ${error.message.slice(0, 160)}`);
        }
      } else t.skipCheck('RAG marker collection', 'no embedding-capable provider is configured');

      mkdirSync(ctx.stateDir, { recursive: true });
      writeFileSync(markerPath(ctx), JSON.stringify(marker, null, 2));
      writeFileSync(join(ctx.reportDir, 'persistence-marker.json'), JSON.stringify(marker, null, 2));
      t.note(`Marker file: ${markerPath(ctx)}. Now update the host (scripts/local-stack.sh update), then run: node scripts/real-tests/run.mjs --suite persistence --phase verify`);
      ctx.keep = true;
    }
  },
  {
    id: 'persistence.verify',
    title: 'Phase 2: after the update, every marker is still there (then cleaned up)',
    async run(t, ctx) {
      if (ctx.args.phase !== 'verify') t.skip('run with --phase verify (after the host update)');
      const path = markerPath(ctx);
      if (!existsSync(path)) t.must('the marker file of the prepare phase exists', false, `${path} is missing: run --phase prepare against this host first`);
      const marker = JSON.parse(readFileSync(path, 'utf8'));
      const { client } = ctx;
      const info = (await client.get('/api/admin/modules/persistence', { expect: 200 })).json;
      t.check('the persistence backend is the same as before the update', info.backend === marker.backend, `${marker.backend} -> ${info.backend}`);

      const agents = (await client.get('/api/admin/agents', { expect: 200 })).json;
      const agent = agents.find((entry) => entry.id === marker.agent.id);
      t.check('the marker agent survived with its system prompt', agent?.name === marker.agent.name && agent.systemPrompt === marker.agent.systemPrompt, agent ? 'changed' : 'missing');
      const secrets = (await client.get('/api/admin/secrets', { expect: 200 })).json;
      t.check('the marker secret key survived', secrets.includes(marker.secretKey), 'secret missing');
      const params = (await client.get(`/api/admin/modules/${marker.param.module}/parameters`, { expect: 200 })).json;
      const row = (params.parameters ?? params).find((entry) => entry.name === marker.param.name);
      t.check('the module parameter value survived', row?.value === marker.param.value, row?.value);
      const history = await client.get(`/api/lari/sessions/${marker.session.sessionId}/history`);
      t.check('the chat session history survived (user message and answer)', history.status === 200 && history.json.length >= 2 && JSON.stringify(history.json).includes(marker.stamp), `HTTP ${history.status}`);
      const events = await client.get(`/api/lari/runs/${marker.session.runId}/events`);
      t.check('the run and its events survived', events.status === 200 && events.json.length >= marker.session.eventCount - 1 && events.json.some((event) => event.type === 'RunCompleted'), `HTTP ${events.status}, ${events.json?.length} events`);
      if (marker.rag) {
        const docs = await listDocuments(ctx, marker.rag.collectionId).catch(() => []);
        t.check('the RAG collection and its document survived (catalog)', docs.some((doc) => doc.id === marker.rag.documentId && doc.status === 'Ready'), docs.map((doc) => doc.status));
        const search = await searchCollection(ctx, marker.rag.collectionId, `persistence marker phrase ${marker.rag.phrase}`, 3);
        t.check('the marker chunk is still found by search (vectors survived in the vector store)', search.results.some((result) => result.content.includes(marker.rag.phrase)), search.error ?? search.results.length);
      } else t.skipCheck('RAG survival', 'the prepare phase created no RAG collection');
      t.addEvidence('agentId', marker.agent.id);
      t.addEvidence('sessionId', marker.session.sessionId);

      // Clean up what the prepare phase kept, unless --keep.
      if (!ctx.keep) {
        ctx.defer('remove the marker agent', () => client.del(`/api/admin/agents/${marker.agent.id}`));
        ctx.defer('remove the marker secret', () => client.del(`/api/admin/secrets/${encodeURIComponent(marker.secretKey)}`));
        ctx.defer('restore the module parameter', () => client.put(`/api/admin/modules/${marker.param.module}/parameters/${marker.param.name}`, { value: marker.param.previous ?? '' }));
        ctx.defer('remove the marker session', () => client.del(`/api/lari/sessions/${marker.session.sessionId}`));
        if (marker.rag) ctx.defer('remove the marker collection', () => client.del(`/api/admin/rag/collections/${marker.rag.collectionId}`));
        ctx.defer('remove the marker file', async () => { const { rmSync } = await import('node:fs'); rmSync(path, { force: true }); });
      } else t.note('--keep: the marker data and the marker file were left in place.');
    }
  }
];
