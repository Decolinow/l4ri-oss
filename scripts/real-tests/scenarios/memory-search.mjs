// Memory search beyond the policy screens: the settings that decide how a memory is found (the strategy, the tier weights, the rerank model,
// the minimum score, the previous-message query of the automatic recall), the embedding of the vector tier (the change guard, the re-embedding
// run with its cancel path, the backfill), the erasure with its durable audit, and the visibility of the vector queue. The strategy rows and
// the retrieval-quality report (precision@k, recall@k, MRR per strategy and language) belong to quality.memory-matrix (suite quality).
//
// Most scenarios need a real model: a memory can only be written by save_memory and searched by search_memory, which need a chat session, so
// a real provider saves the labelled corpus once per run (lib/memory-lab.mjs: one transient user per language, `lari-demo-tmp-ms-*`) and
// the scenarios share it. The two scenarios that need no model (minscore-roundtrip, outbox-visibility) only read and write settings.
//
// The scenarios that change the tenant memory ranking policy put the stored policy back when they end (also with --keep). The re-embedding
// scenarios change the embedding of the tenant while they run and restore it with a second run. Use a test host.
//
// Configuration (environment), all optional; a scenario that needs a value it does not find is skipped with the reason:
//   LARI_MEMORY_RERANK_MODEL             the name of a registered chat client to rerank with (memory-search.rerank, minscore-roundtrip)
//   LARI_MEMORY_REINDEX_EMBEDDING        a JSON object { "module": "...", "model": "...", "dimensions": 768 }: the embedding the re-embedding moves to
//                                        (it must differ from the one in use and be enabled for the tenant)
//   LARI_MEMORY_REINDEX_TIMEOUT_SECONDS  how long a re-embedding run may take (default 600)
//   LARI_MEMORY_REINDEX_QUALITY_TOLERANCE  how much MRR and recall@5 may fall after a re-embedding (default 0.1)
//   LARI_MEMORY_RERANK_TOLERANCE         how much MRR may fall with the rerank on (default 0.15)
import { CORPORA, FOLLOWUPS, TIER_WEIGHT_CASES, foldAccents, isActiveReindexRun, jobsOfMemories, notWorse, numberFrom, parseEmbeddingSpec, rankingBodyFromPolicy, rankingDifferences, sameEmbedding, unmarkedWrites, RANKING_BASE } from '../lib/memory-search-cases.mjs';
import { embeddingStatus, getLab, getTenantRanking, needModel, openLane, putTenantRanking, runAsLane, runQueries, useTenantRanking, waitForReindex, writeLane } from '../lib/memory-lab.mjs';
import { aggregate } from '../lib/metrics.mjs';
import { outputText } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'memory-search';

const messageOf = (response) => response.json?.message ?? response.text ?? '';
const EPS = 1e-9;
const fixed = (value) => (Number.isFinite(value) ? value.toFixed(3) : String(value));
const aggregateOf = (perQuery) => aggregate(perQuery.map((entry) => ({ hit1: entry.hit1, hit3: entry.hit3, hit5: entry.hit5, rr: entry.rr, ndcg5: entry.ndcg5, recall5: entry.recall5 })));
const reindexTimeoutMs = () => numberFrom(process.env.LARI_MEMORY_REINDEX_TIMEOUT_SECONDS, 600, 10) * 1000;

/** The English and the Portuguese lanes of the shared lab, written once per run. */
async function labLane(t, ctx, language) {
  const lane = await openLane(t, ctx, { id: `lab-${language}`, userName: language === 'en' ? 'lari-demo-tmp-ms-en' : 'lari-demo-tmp-ms-pt', corpus: CORPORA[language] });
  if (!lane.written) {
    const written = await writeLane(t, ctx, lane);
    t.check(`every ${language} gold memory was saved (a model decision; missing: ${written.missing.join(', ') || 'none'})`, written.missing.length === 0, written.missing);
    lane.written = written;
  }
  return lane;
}

/** Skips the scenario unless the memories of the lane reached the vector tier. */
const needVector = (t, lane) => {
  if (!lane.vectorActive) t.skip(`the vector memory tier is not active on this host (the memories reached: ${(lane.tiersReached ?? []).join(', ') || 'no tier reported'})`);
};

/** The tenant memory governance policy (enabled, retention) in the shape its PUT needs, and the embedding section of its GET. */
const governanceOf = (policy) => ({ isEnabled: policy.isEnabled, retentionDays: policy.retentionDays ?? null });

async function tenantRankingOrSkip(t, ctx) {
  const response = await getTenantRanking(ctx);
  if (response.status !== 200) t.skip(`the memory ranking policy is not available on this host (HTTP ${response.status})`);
  return response.json;
}

export const scenarios = [
  {
    id: 'memory-search.minscore-roundtrip',
    title: 'The ranking policy keeps minScore and rerankModelId across a PUT and a GET, a body without them resets them, the whole policy survives a save that carries every field (no model)',
    needs: [],
    async run(t, ctx) {
      const original = await tenantRankingOrSkip(t, ctx);
      await useTenantRanking(t, ctx);
      const rerankModel = String(process.env.LARI_MEMORY_RERANK_MODEL ?? '').trim();

      // 1. What a settings screen must do: read the policy, change one field, send EVERY field back.
      const body = { ...rankingBodyFromPolicy(original), strategy: 'ReciprocalRankFusion', topKPerBackend: 30, finalTopK: 6, minScore: 0.2, rrfK: 40, rerankCandidates: 25, tierWeights: { fulltext: 0.4, vector: 0.8 }, autoInjectUsePreviousMessage: false };
      if (rerankModel) {
        body.enableCrossEncoderRerank = true;
        body.rerankModelId = rerankModel;
      }
      const put = await putTenantRanking(ctx, body);
      t.must('the policy with a minimum score (and a rerank model when one is configured) is accepted', put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 200)}`);
      const stored = (await getTenantRanking(ctx)).json;
      const lost = rankingDifferences(body, stored);
      t.check('GET returns every field the PUT sent: minScore, rerankModelId, rerank flag, the fusion values and the auto-inject flag', lost.length === 0, { lost, stored });
      t.check('minScore is exactly the 0.2 that was sent', stored.minScore === 0.2, stored.minScore);
      if (rerankModel) t.check(`rerankModelId is the configured client '${rerankModel}'`, stored.rerankModelId === rerankModel, stored.rerankModelId);
      else t.skipCheck('rerankModelId survives the round trip', 'LARI_MEMORY_RERANK_MODEL names no registered chat client, so no model can be stored');

      // 2. Saving again the policy as read (the settings screen that sends what it loaded) changes nothing.
      const again = await putTenantRanking(ctx, rankingBodyFromPolicy(stored));
      const afterAgain = (await getTenantRanking(ctx)).json;
      t.check('saving the policy exactly as read keeps every field (the screen must not wipe the fields it does not show)', again.status === 200 && rankingDifferences(rankingBodyFromPolicy(stored), afterAgain).length === 0, { status: again.status, lost: rankingDifferences(rankingBodyFromPolicy(stored), afterAgain) });

      // 3. The PUT replaces the whole policy: a body that leaves the fields out puts them back to their defaults. This is the behaviour a
      // client has to know (it is what wiped the values when a screen sent only the fields it showed).
      const bare = await putTenantRanking(ctx, { strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 5 });
      const reset = (await getTenantRanking(ctx)).json;
      t.check('a PUT that omits minScore and rerankModelId resets both (the PUT is a full replace: a client must send what it wants to keep)', bare.status === 200 && (reset.minScore ?? null) === null && (reset.rerankModelId ?? null) === null && reset.enableCrossEncoderRerank === false, { status: bare.status, minScore: reset.minScore, rerankModelId: reset.rerankModelId });

      // 4. Bounds of the two fields.
      const high = await putTenantRanking(ctx, { ...RANKING_BASE, minScore: 1.01 });
      t.check('a minimum score above 1 is refused with 400 and a message', high.status === 400 && /MinScore/i.test(messageOf(high)), `HTTP ${high.status} ${clip(messageOf(high), 160)}`);
      const unknown = await putTenantRanking(ctx, { ...RANKING_BASE, enableCrossEncoderRerank: true, rerankModelId: 'no-such-chat-client' });
      t.check('a rerank model that is not a registered chat client is refused with 400 that names the registered clients', unknown.status === 400 && /registered chat client/i.test(messageOf(unknown)), `HTTP ${unknown.status} ${clip(messageOf(unknown), 200)}`);
      const stillReset = (await getTenantRanking(ctx)).json;
      t.check('the refused bodies changed nothing', (stillReset.minScore ?? null) === null && (stillReset.rerankModelId ?? null) === null, { minScore: stillReset.minScore, rerankModelId: stillReset.rerankModelId });

      // 5. The template route keeps both too.
      const template = await ctx.client.post('/api/admin/memory/policies', { name: ctx.tmp('ms-roundtrip'), config: { activeTiers: ['FullText'], strategy: 'ScoreMerge', finalTopK: 5, minScore: 0.3, ...(rerankModel ? { enableCrossEncoderRerank: true, rerankModelId: rerankModel } : {}) } });
      t.must('a search template with a minimum score is created', template.status === 201, `HTTP ${template.status} ${clip(messageOf(template), 160)}`);
      ctx.defer('delete the round trip template', () => ctx.client.del(`/api/admin/memory/policies/${template.json.id}`), { scenario: true });
      const readTemplate = (await ctx.client.get(`/api/admin/memory/policies/${template.json.id}`)).json;
      t.check('the template keeps its minimum score (and its rerank model) when read back', readTemplate?.config?.minScore === 0.3 && (!rerankModel || readTemplate.config.rerankModelId === rerankModel), readTemplate?.config);
    }
  },
  {
    id: 'memory-search.outbox-visibility',
    title: 'The failure outbox is visible: the embedding status, the vector job list (paging and state filters) and the requeue answer, without inducing a failure (no model)',
    needs: [],
    async run(t, ctx) {
      const status = await ctx.client.get('/api/admin/memory/embedding/status');
      if (status.status === 404) t.skip('this host has no memory embedding administration (the vector job store and the re-embedding service are not registered)');
      t.must('the embedding status is readable', status.status === 200, `HTTP ${status.status} ${clip(messageOf(status), 160)}`);
      const view = status.json;
      t.check('the status says what is in use (effective embedding with its source), the host default and whether the tenant holds vectors', Boolean(view.effective) && typeof view.effective.dimensions === 'number' && Boolean(view.hostDefault) && typeof view.hasVectorData === 'boolean', Object.keys(view));
      t.check('the queue of the tenant is reported: pending, running, failed and dead jobs and the dead-letter retention', ['pending', 'running', 'failed', 'dead', 'deadRetentionDays'].every((key) => typeof (view.queue ?? {})[key] === 'number'), view.queue);
      t.check('the dead-letter retention is 7 days', view.queue?.deadRetentionDays === 7, view.queue?.deadRetentionDays);
      t.metric('queue', view.queue);

      const failed = await ctx.client.get('/api/admin/memory/embedding/jobs?state=Failed,Dead&limit=10');
      t.check('the list of failed and dead vector jobs is reachable and is a page', failed.status === 200 && Array.isArray(failed.json?.items), `HTTP ${failed.status}`);
      if (failed.status === 200 && failed.json.items.length > 0) t.check('a listed job carries its state, attempts and an error code, never the memory text', failed.json.items.every((job) => job.state && 'errorCode' in job && !('content' in job) && !('text' in job)), failed.json.items[0]);
      t.check('the failed and dead counts of the status match the list when the list is not truncated', failed.status !== 200 || failed.json.items.length >= 10 || failed.json.items.length === (view.queue.failed + view.queue.dead), { listed: failed.json?.items?.length, failed: view.queue.failed, dead: view.queue.dead });
      const badState = await ctx.client.get('/api/admin/memory/embedding/jobs?state=NoSuchState');
      t.check('an unknown job state is refused with 400 invalid_state', badState.status === 400 && badState.json?.code === 'invalid_state', `HTTP ${badState.status}`);
      const badPaging = await ctx.client.get('/api/admin/memory/embedding/jobs?limit=0');
      t.check('a page size of 0 is refused with 400 invalid_paging', badPaging.status === 400 && badPaging.json?.code === 'invalid_paging', `HTTP ${badPaging.status}`);

      // Requeue of an id that does not exist is a harmless call: it moves nothing and shows the route answers.
      const requeue = await ctx.client.post('/api/admin/memory/embedding/jobs/requeue', { jobIds: ['no-such-vector-job'] });
      t.check('requeue of an unknown job id answers 200 with queued 0 (nothing was moved)', requeue.status === 200 && requeue.json?.queued === 0, `HTTP ${requeue.status} ${clip(JSON.stringify(requeue.json), 160)}`);
      const badMode = await ctx.client.post('/api/admin/memory/embedding/reindex', { mode: 'sideways' });
      t.check('a run mode other than reindex or backfill is refused with 400 invalid_mode', badMode.status === 400 && badMode.json?.code === 'invalid_mode', `HTTP ${badMode.status}`);
      const graph = await ctx.client.get('/api/admin/memory/graph/status');
      if (graph.status === 200) t.check('the graph status says whether the graph recall is on (recallEnabled) and counts the graph jobs of the tenant', typeof graph.json.recallEnabled === 'boolean', Object.keys(graph.json));
      else t.skipCheck('graph status', `the graph status answered HTTP ${graph.status}`);
      t.note('No failure is induced: an embedding provider failure is not provoked on a live host. The path from a failed vector write to a queued job and a dead letter is covered by the runtime tests of the host; here the routes that show it are checked.');
    }
  },
  {
    id: 'memory-search.embedding-guard',
    title: 'Changing the embedding of a tenant that holds vectors is refused with 409 memory_embedding_change_requires_reindex and changes nothing; saving the stored policy unchanged is accepted (real model, a corpus written once)',
    needs: [],
    async run(t, ctx) {
      const before = await embeddingStatus(ctx);
      if (!before) t.skip('this host has no memory embedding administration');
      if (isActiveReindexRun(before.run)) t.skip(`a re-embedding run is active (${before.run.state}); the guard answers memory_embedding_reindex_in_progress while it lasts`);
      if (!before.hasVectorData) {
        // No vector yet: write the labelled corpus so the tenant holds vectors, when a model is available.
        const lane = await labLane(t, ctx, 'en');
        needVector(t, lane);
      }
      const status = await embeddingStatus(ctx);
      t.must('the tenant holds vectors (an active embedding profile is recorded)', status?.hasVectorData === true, status?.hasVectorData);
      const policy = await ctx.client.get('/api/admin/memory-policy');
      t.must('the tenant memory policy is readable', policy.status === 200, `HTTP ${policy.status}`);
      const stored = policy.json;
      const governance = governanceOf(stored);
      const active = status.active ?? status.effective;
      ctx.defer('put the tenant memory policy back as it was', () => ctx.client.put('/api/admin/memory-policy', { ...governance, embedding: { module: stored.embedding?.module ?? null, model: stored.embedding?.model ?? null, dimensions: stored.embedding?.dimensions ?? null } }), { always: true, scenario: true });

      // A different model name with the same module and length: the vectors in the store would be mixed with another model's.
      const probeModel = `${active.model ?? 'embedding'}-guard-probe`;
      const refused = await ctx.client.put('/api/admin/memory-policy', { ...governance, embedding: { module: active.module ?? null, model: probeModel, dimensions: active.dimensions } });
      t.check('a different embedding model is refused with 409', refused.status === 409, `HTTP ${refused.status} ${clip(messageOf(refused), 200)}`);
      t.check('the refusal carries the code memory_embedding_change_requires_reindex', refused.json?.code === 'memory_embedding_change_requires_reindex', refused.json?.code);
      t.check('the refusal names the embedding in use (current) and the one asked for (requested) and says how to proceed', Boolean(refused.json?.current) && Boolean(refused.json?.requested) && /reindex/i.test(String(refused.json?.message)), refused.json);
      const afterRefusal = (await ctx.client.get('/api/admin/memory-policy')).json;
      t.check('the refused change was not saved: the stored embedding policy is the one it was', (afterRefusal.embedding?.model ?? null) === (stored.embedding?.model ?? null) && (afterRefusal.embedding?.module ?? null) === (stored.embedding?.module ?? null) && (afterRefusal.embedding?.dimensions ?? null) === (stored.embedding?.dimensions ?? null), afterRefusal.embedding);
      t.check('the effective embedding still reports the profile in use', afterRefusal.embedding?.effective?.model === (active.model ?? afterRefusal.embedding?.effective?.model) && afterRefusal.embedding?.effective?.dimensions === active.dimensions, afterRefusal.embedding?.effective);

      // A different length is refused the same way.
      const dimensions = active.dimensions === 8192 ? 8191 : active.dimensions + 1;
      const refusedLength = await ctx.client.put('/api/admin/memory-policy', { ...governance, embedding: { module: active.module ?? null, model: active.model ?? null, dimensions } });
      t.check('a different vector length is refused with 409 and the same code', refusedLength.status === 409 && refusedLength.json?.code === 'memory_embedding_change_requires_reindex', `HTTP ${refusedLength.status} ${clip(JSON.stringify(refusedLength.json), 200)}`);

      // The unchanged policy is not a change.
      const same = await ctx.client.put('/api/admin/memory-policy', governance);
      t.check('saving the policy without an embedding section (keeps what is stored) is accepted', same.status === 200, `HTTP ${same.status} ${clip(messageOf(same), 160)}`);
      const agentScoped = await ctx.client.put('/api/admin/memory-policy?agentId=00000000-0000-7000-8000-00000000beef', { ...governance, embedding: { model: 'x' } });
      t.check('an agent-scoped policy cannot carry an embedding (the embedding is chosen for the whole tenant): 400 embedding_tenant_only', agentScoped.status === 400 && agentScoped.json?.code === 'embedding_tenant_only', `HTTP ${agentScoped.status} ${clip(JSON.stringify(agentScoped.json), 160)}`);
    }
  },
  {
    id: 'memory-search.reindex',
    title: 'Re-embedding run: start, poll to Completed, the tenant switches to the new embedding, search quality is not worse, a cancelled run keeps the old embedding, the original embedding is restored (real model, two embedding switches)',
    needs: [],
    async run(t, ctx) {
      const spec = parseEmbeddingSpec(process.env.LARI_MEMORY_REINDEX_EMBEDDING);
      if (spec.error) t.skip(`no alternative embedding is configured (LARI_MEMORY_REINDEX_EMBEDDING: ${spec.error}); set it to { "module": "...", "model": "...", "dimensions": N } of an embedding enabled for the tenant`);
      const lane = await labLane(t, ctx, 'en');
      needVector(t, lane);
      const start = await embeddingStatus(ctx);
      t.must('the embedding status is readable', Boolean(start), 'no status');
      if (isActiveReindexRun(start.run)) t.skip(`a re-embedding run is already active (${start.run.state})`);
      const original = { module: start.policy?.module ?? null, model: start.policy?.model ?? null, dimensions: start.policy?.dimensions ?? null };
      const originalActive = start.active ?? start.effective;
      if (sameEmbedding(spec.embedding, originalActive)) t.skip('the configured alternative embedding is the one already in use: nothing to re-embed');
      const timeoutMs = reindexTimeoutMs();
      const tolerance = numberFrom(process.env.LARI_MEMORY_REINDEX_QUALITY_TOLERANCE, 0.1);
      // The restore runs whatever happens: the tenant must end on the embedding it started with.
      ctx.defer('re-embed the tenant memories back into the embedding they started with', async () => {
        const now = await embeddingStatus(ctx);
        if (!now) return;
        if (isActiveReindexRun(now.run)) {
          await ctx.client.post('/api/admin/memory/embedding/reindex/cancel', {});
          await waitForReindex(ctx, now.run.id, { timeoutMs: 60_000 });
        }
        const current = (await embeddingStatus(ctx))?.active ?? null;
        if (current && !sameEmbedding(originalActive, current)) {
          const response = await ctx.client.post('/api/admin/memory/embedding/reindex', { mode: 'reindex', embedding: original });
          if (response.status === 202) await waitForReindex(ctx, response.json.id, { timeoutMs });
        }
      }, { always: true, scenario: true });

      const queries = CORPORA.en.queries.filter((query) => query.kind !== 'recency');
      const beforeQuality = await runQueries(t, ctx, lane, queries);
      t.must('the model made every search call before the re-embedding (a model decision)', beforeQuality !== null, 'a search_memory call is missing');
      const beforeAgg = aggregateOf(beforeQuality);
      t.metric('qualityBefore', { mrr: beforeAgg.mrr, recall5: beforeAgg.recall5, hit5: beforeAgg.hit5 });

      // ---- cancel path: start, cancel at once; the old embedding stays ----
      const first = await ctx.client.post('/api/admin/memory/embedding/reindex', { mode: 'reindex', embedding: spec.embedding });
      t.must('a re-embedding with the configured embedding is accepted (202)', first.status === 202, `HTTP ${first.status} ${clip(JSON.stringify(first.json), 240)}`);
      t.check('the started run is a reindex with an id', first.json?.mode === 'reindex' && Boolean(first.json?.id), first.json);
      const cancel = await ctx.client.post('/api/admin/memory/embedding/reindex/cancel', {});
      if (cancel.status === 200) {
        const afterCancel = await waitForReindex(ctx, first.json.id, { timeoutMs: 120_000 });
        t.check('the cancelled run ends as Cancelled', afterCancel?.run?.state === 'Cancelled', afterCancel?.run);
        t.check('after a cancel the tenant keeps the embedding it had (the target generation was dropped)', sameEmbedding(originalActive, afterCancel?.active ?? {}) && afterCancel?.active?.generation === originalActive.generation, { before: originalActive, after: afterCancel?.active });
        t.check('the queue holds no pending job of the cancelled run', (afterCancel?.queue?.pending ?? 0) === 0, afterCancel?.queue);
      } else {
        t.skipCheck('the cancel path', `the run was over before the cancel arrived (HTTP ${cancel.status} ${cancel.json?.code ?? ''}); a small corpus can finish first`);
        // The run finished: wait for the end, the full run below starts from the new state only if it was Completed.
        await waitForReindex(ctx, first.json.id, { timeoutMs });
      }

      // ---- the full run ----
      const mid = await embeddingStatus(ctx);
      let runId = null;
      if (sameEmbedding(spec.embedding, mid.active ?? mid.effective)) {
        runId = first.json.id;
        t.note('The first run completed before it could be cancelled, so it is the full run of this scenario.');
      } else {
        const started = await ctx.client.post('/api/admin/memory/embedding/reindex', { mode: 'reindex', embedding: spec.embedding });
        t.must('the second run is accepted (202)', started.status === 202, `HTTP ${started.status} ${clip(JSON.stringify(started.json), 240)}`);
        runId = started.json.id;
      }
      const duringStatus = await embeddingStatus(ctx);
      if (duringStatus?.run?.id === runId && !['Completed', 'Cancelled', 'Failed'].includes(String(duringStatus.run.state))) t.check('while the run works the tenant still reports the embedding it has (the old one) and a progress', Boolean(duringStatus.progress) || duringStatus.run.state === 'Pending', duringStatus.progress);
      const done = await waitForReindex(ctx, runId, { timeoutMs });
      t.must(`the run reaches a terminal state within ${Math.round(timeoutMs / 1000)} s`, Boolean(done?.run) && ['Completed', 'Cancelled', 'Failed'].includes(String(done.run.state)), done?.run);
      t.check('the run ends as Completed', done.run.state === 'Completed', { state: done.run.state, error: done.run.errorCode });
      t.check('the tenant now uses the new embedding (the active profile is the configured one, one generation later)', sameEmbedding(spec.embedding, done.active ?? {}) && (done.active?.generation ?? -1) > originalActive.generation, { active: done.active, was: originalActive });
      t.check('the progress is complete: percent 100, nothing pending, running, failed or dead', Number(done.progress?.percent) >= 99.999 && (done.progress?.pending ?? 0) === 0 && (done.progress?.running ?? 0) === 0 && (done.progress?.failed ?? 0) === 0 && (done.progress?.dead ?? 0) === 0, done.progress);
      t.metric('reindexRun', { state: done.run.state, enqueued: done.run.enqueued, progress: done.progress });

      const afterQuality = await runQueries(t, ctx, lane, queries);
      if (afterQuality === null) t.check('the model made every search call after the re-embedding (a model decision)', false, 'a search_memory call is missing');
      else {
        const afterAgg = aggregateOf(afterQuality);
        const verdict = notWorse(beforeAgg, afterAgg, ['mrr', 'recall5'], tolerance);
        t.metric('qualityAfter', { mrr: afterAgg.mrr, recall5: afterAgg.recall5, hit5: afterAgg.hit5 });
        t.check(`search quality after the re-embedding is not worse than before (MRR ${fixed(beforeAgg.mrr)} to ${fixed(afterAgg.mrr)}, recall@5 ${fixed(beforeAgg.recall5)} to ${fixed(afterAgg.recall5)}; tolerance ${tolerance})`, verdict.ok, verdict.worse);
        t.table('Search quality around the re-embedding', ['Moment', 'Embedding', 'MRR', 'recall@5', 'hit@5'], [['before', `${originalActive.module ?? 'host default'} / ${originalActive.model ?? 'module model'} / ${originalActive.dimensions}`, fixed(beforeAgg.mrr), fixed(beforeAgg.recall5), fixed(beforeAgg.hit5)], ['after', `${done.active?.module ?? 'host default'} / ${done.active?.model ?? 'module model'} / ${done.active?.dimensions}`, fixed(afterAgg.mrr), fixed(afterAgg.recall5), fixed(afterAgg.hit5)]]);
      }
      t.note('The original embedding is restored by a second run when the scenario ends; the quality figures above belong to the new embedding only until then.');
    }
  },
  {
    id: 'memory-search.backfill',
    title: 'Backfill run: the route answers its documented outcomes, a started run reaches Completed and leaves no failed or dead job, search still finds the corpus (real model)',
    needs: [],
    async run(t, ctx) {
      const lane = await labLane(t, ctx, 'en');
      needVector(t, lane);
      const status = await embeddingStatus(ctx);
      t.must('the embedding status is readable', Boolean(status), 'no status');
      if (isActiveReindexRun(status.run)) t.skip(`a re-embedding run is already active (${status.run.state})`);
      const withEmbedding = await ctx.client.post('/api/admin/memory/embedding/reindex', { mode: 'backfill', embedding: { model: 'x' } });
      t.check('a backfill that carries an embedding is refused with 400 embedding_not_allowed (it uses the embedding in use)', withEmbedding.status === 400 && withEmbedding.json?.code === 'embedding_not_allowed', `HTTP ${withEmbedding.status} ${clip(JSON.stringify(withEmbedding.json), 160)}`);
      const response = await ctx.client.post('/api/admin/memory/embedding/reindex', { mode: 'backfill' });
      if (response.status === 202) {
        t.check('the started run is a backfill', response.json?.mode === 'backfill', response.json);
        const done = await waitForReindex(ctx, response.json.id, { timeoutMs: reindexTimeoutMs() });
        t.check('the backfill reaches Completed', done?.run?.state === 'Completed', done?.run);
        t.check('it leaves no failed or dead vector job', (done?.queue?.failed ?? 0) === 0 && (done?.queue?.dead ?? 0) === 0, done?.queue);
      } else {
        t.check('with nothing to backfill the route answers 400 nothing_to_reindex (every memory is already in the vector tier)', response.status === 400 && response.json?.code === 'nothing_to_reindex', `HTTP ${response.status} ${clip(JSON.stringify(response.json), 200)}`);
      }
      const read = await runQueries(t, ctx, lane, CORPORA.en.queries.filter((query) => query.kind === 'paraphrase'));
      if (read === null) t.check('the model made every paraphrase search call (a model decision)', false, 'a search_memory call is missing');
      else t.check('the paraphrase queries (found by the vector tier only) still find their memory after the backfill', aggregateOf(read).hit5 > 0, read.map((entry) => [entry.id, entry.ranked]));
      t.note('A memory written before the vector tier was enabled cannot be produced on a live host without switching a storage module off and on, so this scenario checks the route, the completion and the queue; the selection of the memories that miss a vector is covered by the host tests.');
    }
  },
  {
    id: 'memory-search.erase-audit',
    title: 'Erasure: one memory then all, every tier is empty afterwards (search finds nothing, no vector job is left), the durable audit entries are marked deleted, a repeat erases nothing (real model)',
    needs: [],
    async run(t, ctx) {
      needModel(t, ctx);
      const corpus = {
        language: 'en',
        gold: CORPORA.en.gold.filter((memory) => ['allergy', 'editor', 'tea'].includes(memory.key)),
        queries: CORPORA.en.queries.filter((query) => ['allergy-lexical', 'editor-lexical'].includes(query.id))
      };
      const lane = await openLane(t, ctx, { id: 'erase', userName: 'lari-demo-tmp-ms-erase', corpus });
      const written = await writeLane(t, ctx, lane);
      t.must(`the three memories were saved (a model decision; missing: ${written.missing.join(', ') || 'none'})`, written.missing.length === 0, written.missing);
      const ids = [...lane.saved.values()].map((entry) => entry.id);
      const baseline = await runQueries(t, ctx, lane);
      t.must('the model searched before the erasure (a model decision)', baseline !== null, 'a search_memory call is missing');
      t.check('before the erasure the searches find their memory', baseline.every((entry) => entry.hit5 === 1), baseline.map((entry) => [entry.id, entry.ranked]));

      // One memory.
      const editorId = lane.saved.get('editor').id;
      const one = await lane.user.del(`/api/lari/memories/${editorId}`);
      t.check('erasing one memory answers 200 deleted 1', one.status === 200 && one.json?.deleted === 1, `HTTP ${one.status} ${clip(JSON.stringify(one.json), 120)}`);
      const repeat = await lane.user.del(`/api/lari/memories/${editorId}`);
      t.check('erasing it again answers 404 (already deleted)', repeat.status === 404, `HTTP ${repeat.status}`);
      const afterOne = await runQueries(t, ctx, lane, corpus.queries.filter((query) => query.id === 'editor-lexical'));
      if (afterOne === null) t.check('the model searched after the single erasure (a model decision)', false, 'a search_memory call is missing');
      else t.check('after the single erasure the memory is no longer returned by any tier', !afterOne[0].read.items.some((item) => item.key === 'editor'), afterOne[0].read.items.map((item) => item.key));

      // All of them.
      const all = await lane.user.del('/api/lari/memories');
      t.check('erasing every memory of the user answers 200 and counts the two that were left', all.status === 200 && all.json?.deleted >= 2, `HTTP ${all.status} ${clip(JSON.stringify(all.json), 120)}`);
      const listed = (await lane.user.get('/api/lari/memories')).json ?? [];
      t.check('the user lists no memory afterwards', Array.isArray(listed) && listed.length === 0, listed.length);
      const empty = await runQueries(t, ctx, lane);
      if (empty === null) t.check('the model searched after the erasure (a model decision)', false, 'a search_memory call is missing');
      else t.check('search returns nothing for every query after the erasure (every tier is empty)', empty.every((entry) => entry.read.items.length === 0), empty.map((entry) => [entry.id, entry.read.items.map((item) => item.key)]));

      // The durable audit: every write entry of these memories carries the erased mark.
      const audit = await ctx.client.get(`/api/admin/memory-policy/audit?limit=500&userId=${encodeURIComponent(lane.userId)}`);
      if (audit.status === 200 && Array.isArray(audit.json)) {
        const mine = audit.json.filter((entry) => ids.includes(entry.memoryId ?? entry.MemoryId));
        t.check('the audit still holds an entry for each of the erased memories (the trail is kept)', new Set(mine.map((entry) => entry.memoryId ?? entry.MemoryId)).size === ids.length, { entries: mine.length, expected: ids.length });
        const unmarked = unmarkedWrites(audit.json, ids);
        t.check('every write entry of the erased memories is marked deleted (deletedAt set, detail [deleted]) and carries no memory text', unmarked.length === 0, unmarked.slice(0, 3));
      } else t.skipCheck('the audit marks', `the memory audit answered HTTP ${audit.status}`);

      // The vector queue holds no job of these memories.
      const jobs = await ctx.client.get('/api/admin/memory/embedding/jobs?limit=100');
      if (jobs.status === 200) t.check('no vector job of an erased memory is left in the queue', jobsOfMemories(jobs.json, ids).length === 0, jobsOfMemories(jobs.json, ids).slice(0, 3));
      else t.skipCheck('the vector job queue', `the job list answered HTTP ${jobs.status}`);

      const again = await lane.user.del('/api/lari/memories');
      t.check('erasing again deletes nothing (the erasure is idempotent)', again.status === 200 && again.json?.deleted === 0, `HTTP ${again.status} ${clip(JSON.stringify(again.json), 120)}`);
      t.note('A partial failure of one tier (the memory stays listed and the erasure is retried) is not induced on a live host; the host tests cover it.');
    }
  },
  {
    id: 'memory-search.tier-weights',
    title: 'Tier weights have an effect: with the reciprocal rank fusion, a weight of 0 on the vector tier leaves the paraphrase queries with no score, a weight of 0 on the full-text tier does not (real model)',
    needs: [],
    async run(t, ctx) {
      const lane = await labLane(t, ctx, 'en');
      needVector(t, lane);
      await useTenantRanking(t, ctx);
      const queries = CORPORA.en.queries.filter((query) => query.kind === 'paraphrase');
      const results = new Map();
      for (const entry of TIER_WEIGHT_CASES) {
        const body = { ...RANKING_BASE, strategy: 'ReciprocalRankFusion', rrfK: 60, tierWeights: entry.tierWeights };
        const put = await putTenantRanking(ctx, body);
        t.must(`the policy with the tier weights ${entry.id} is accepted`, put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 200)}`);
        const stored = (await getTenantRanking(ctx)).json;
        t.check(`${entry.id}: effective.tierWeights is what was sent`, Object.entries(entry.tierWeights).every(([tier, weight]) => Math.abs(Number(stored.effective?.tierWeights?.[tier]) - weight) < EPS), stored.effective?.tierWeights);
        const read = await runQueries(t, ctx, lane, queries);
        if (read === null) {
          t.check(`${entry.id}: the model made every search call (a model decision)`, false, 'a search_memory call is missing');
          continue;
        }
        results.set(entry.id, read);
      }
      const fulltext = results.get('fulltext-only');
      const vector = results.get('vector-only');
      if (fulltext && vector) {
        const top = (read) => read.map((entry) => entry.read.items[0]?.relevance ?? 0);
        const fulltextTop = top(fulltext);
        const vectorTop = top(vector);
        t.metric('topRelevance', { fulltextOnly: fulltextTop, vectorOnly: vectorTop });
        t.check('a paraphrase shares no word with its memory, so only the vector tier can score it: its top relevance is higher with the vector weight at 1 than at 0', vectorTop.every((value, index) => value > fulltextTop[index] + EPS), { fulltextOnly: fulltextTop, vectorOnly: vectorTop });
        const mrr = (read) => aggregateOf(read).mrr;
        t.check(`the paraphrase MRR with the vector weight at 1 (${fixed(mrr(vector))}) is not below the one with the weight at 0 (${fixed(mrr(fulltext))})`, mrr(vector) >= mrr(fulltext) - EPS, { vector: mrr(vector), fulltext: mrr(fulltext) });
        t.table('Reciprocal rank fusion with one tier weighted', ['Weights', 'Query', 'Top relevance', 'Rank of the gold memory'], TIER_WEIGHT_CASES.flatMap((entry) => (results.get(entry.id) ?? []).map((read) => [entry.id, read.id, fixed(read.read.items[0]?.relevance ?? 0), read.ranked.findIndex((key) => read.gold.includes(key)) + 1])));
      }
    }
  },
  {
    id: 'memory-search.rerank',
    title: 'Rerank on and off with a registered chat client: the policy is accepted, the quality is compared, the result lists stay valid (real model; skipped without LARI_MEMORY_RERANK_MODEL)',
    needs: [],
    async run(t, ctx) {
      const original = await tenantRankingOrSkip(t, ctx);
      await useTenantRanking(t, ctx);
      // The validation does not need a model: a client that is not registered is refused, a registered one is accepted.
      const refused = await putTenantRanking(ctx, { ...RANKING_BASE, enableCrossEncoderRerank: true, rerankModelId: 'no-such-chat-client' });
      t.check('a rerank model that is not a registered chat client is refused with 400', refused.status === 400 && /registered chat client/i.test(messageOf(refused)), `HTTP ${refused.status} ${clip(messageOf(refused), 200)}`);
      const model = String(process.env.LARI_MEMORY_RERANK_MODEL ?? '').trim();
      if (!model) t.skip('no rerank model is configured: set LARI_MEMORY_RERANK_MODEL to the name of a registered chat client (a model provider module such as the one of the run) to compare the search with and without it');
      const accepted = await putTenantRanking(ctx, { ...rankingBodyFromPolicy(original), enableCrossEncoderRerank: false, rerankModelId: model });
      t.must(`the policy accepts the chat client '${model}' as the rerank model`, accepted.status === 200, `HTTP ${accepted.status} ${clip(messageOf(accepted), 200)}`);

      const lane = await labLane(t, ctx, 'en');
      const tolerance = numberFrom(process.env.LARI_MEMORY_RERANK_TOLERANCE, 0.15);
      const queries = CORPORA.en.queries.filter((query) => query.kind !== 'recency');
      const base = { ...RANKING_BASE, strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 5, rerankCandidates: 20, rerankModelId: model };
      const off = await putTenantRanking(ctx, { ...base, enableCrossEncoderRerank: false });
      t.must('the policy with the rerank off is accepted', off.status === 200, `HTTP ${off.status}`);
      const without = await runQueries(t, ctx, lane, queries);
      const on = await putTenantRanking(ctx, { ...base, enableCrossEncoderRerank: true });
      t.must('the policy with the rerank on is accepted', on.status === 200, `HTTP ${on.status} ${clip(messageOf(on), 200)}`);
      const stored = (await getTenantRanking(ctx)).json;
      t.check('the rerank flag and the model are what was sent, with the candidate window', stored.enableCrossEncoderRerank === true && stored.rerankModelId === model && stored.rerankCandidates === 20, stored);
      const withRerank = await runQueries(t, ctx, lane, queries);
      t.must('the model made every search call in both settings (a model decision)', without !== null && withRerank !== null, 'a search_memory call is missing');

      const offAgg = aggregateOf(without);
      const onAgg = aggregateOf(withRerank);
      const verdict = notWorse(offAgg, onAgg, ['mrr'], tolerance);
      t.check(`the rerank does not lower the MRR beyond the tolerance (off ${fixed(offAgg.mrr)}, on ${fixed(onAgg.mrr)}; tolerance ${tolerance})`, verdict.ok, verdict.worse);
      t.check('with the rerank on every list holds at most the final top-k of 5 memories, each memory once, and no unknown memory', withRerank.every((entry) => entry.read.items.length <= 5 && new Set(entry.read.items.map((item) => item.key)).size === entry.read.items.length && entry.read.items.every((item) => !item.key.startsWith('unknown:'))), withRerank.map((entry) => [entry.id, entry.read.items.map((item) => item.key)]));
      t.check('the reranked results keep a retrieval score (a number in 0..1, not a position)', withRerank.every((entry) => entry.read.items.every((item) => Number.isFinite(item.relevance) && item.relevance >= 0 && item.relevance <= 1 + EPS)), withRerank.map((entry) => entry.read.items.map((item) => item.relevance)));
      t.metric('rerank', { off: { mrr: offAgg.mrr, recall5: offAgg.recall5, hit5: offAgg.hit5 }, on: { mrr: onAgg.mrr, recall5: onAgg.recall5, hit5: onAgg.hit5 }, model });
      t.table('Search with and without the rerank model', ['Rerank', 'Queries', 'hit@5', 'MRR', 'recall@5'], [['off', offAgg.n, fixed(offAgg.hit5), fixed(offAgg.mrr), fixed(offAgg.recall5)], [`on (${model})`, onAgg.n, fixed(onAgg.hit5), fixed(onAgg.mrr), fixed(onAgg.recall5)]]);
      t.note('The comparison is a regression guard with a tolerance, not a promise that a model reranker always helps: a real gain depends on the model and is measured by the owner.');
    }
  },
  {
    id: 'memory-search.followups',
    title: 'Follow-up query: a short follow-up message after a message that names the topic recalls the memory when the previous message joins the query (auto-inject on, no memory tools), in English and Portuguese (real model)',
    needs: [],
    async run(t, ctx) {
      const lab = await getLab(t, ctx);
      await useTenantRanking(t, ctx);
      const reader = await ctx.createAgent('ms-reader', { provider: lab.target.provider, model: lab.target.model, body: { toolNames: [], systemPrompt: 'You answer from the recalled memory records given to you in the conversation, never from anything else. When the user sends a few words, state every fact the records hold that may matter; when there are no records, answer NO MEMORIES.' } });
      const plain = await ctx.createAgent('ms-plain', { provider: lab.target.provider, model: lab.target.model, body: { toolNames: [], systemPrompt: 'You are a precise test assistant. Answer in one short sentence.' } });
      const policy = (autoInject, usePrevious) => ({ ...RANKING_BASE, strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 3, autoInjectIntoContext: autoInject, autoInjectUsePreviousMessage: usePrevious });
      const contrast = [];
      for (const pair of FOLLOWUPS) {
        const lane = await labLane(t, ctx, pair.language);
        const mentions = (text) => foldAccents(text).includes(foldAccents(pair.fact));
        // The previous message is sent while the auto-injection is off, so no memory block sits in the session history before the follow-up.
        const prime = async () => {
          t.must('the tenant policy with the auto-injection off is accepted', (await putTenantRanking(ctx, policy(false, true))).status === 200, 'PUT refused');
          return runAsLane(t, ctx, lane, pair.previous, { agent: plain });
        };
        const followUp = async (usePrevious, sessionId) => {
          const put = await putTenantRanking(ctx, policy(true, usePrevious));
          t.must(`the policy with the auto-injection on and the previous message ${usePrevious ? 'used' : 'not used'} is accepted`, put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 160)}`);
          return runAsLane(t, ctx, lane, pair.followup, { agent: reader, sessionId });
        };
        let primed;
        try {
          primed = await prime();
        } catch (error) {
          t.skipCheck(`${pair.id}: the previous message`, `the run failed: ${clip(error?.message ?? error, 200)}`);
          continue;
        }
        if (!primed.sessionId) {
          t.skipCheck(`${pair.id}: the previous message`, 'the run returned no session id');
          continue;
        }
        let used;
        try {
          used = await followUp(true, primed.sessionId);
        } catch (error) {
          t.skipCheck(`${pair.id}: the follow-up in the same session`, `the host did not continue the session with another agent: ${clip(error?.message ?? error, 200)}`);
          continue;
        }
        const usedText = outputText(used.events, used.runId);
        // The simple full-text analysis (the default) keeps stop words, so a Portuguese query made of "de", "do", "a" and "e" matches unrelated memories: the Portuguese pair is asserted only on a host that runs Memory:FullText:Language=portuguese (LARI_FULLTEXT_LANGUAGE=portuguese tells the harness), and reported otherwise.
        const mustRecall = pair.language !== 'pt-BR' || process.env.LARI_FULLTEXT_LANGUAGE === 'portuguese';
        if (mustRecall) {
          t.check(`${pair.id} (${pair.language}): with the previous message in the query the short follow-up "${pair.followup}" recalls the memory (the answer states "${pair.fact}")`, mentions(usedText), clip(usedText, 300));
        } else {
          t.note(`${pair.id} (${pair.language}): the answer ${mentions(usedText) ? 'states' : 'does not state'} "${pair.fact}"; not asserted because the host full-text language is not declared as portuguese (LARI_FULLTEXT_LANGUAGE).`);
        }

        // The same follow-up with the previous message left out of the query: reported, not asserted. A vector tier returns its nearest
        // memory whatever the query, so a model can still state the fact; the contrast is a measurement of the host, not a guarantee.
        const primedAgain = await prime();
        const notUsed = await followUp(false, primedAgain.sessionId);
        const notUsedText = outputText(notUsed.events, notUsed.runId);
        contrast.push([pair.id, pair.language, mentions(usedText) ? 'yes' : 'no', mentions(notUsedText) ? 'yes' : 'no']);
      }
      if (contrast.length > 0) {
        t.table('Follow-up recall: the answer states the memory', ['Pair', 'Language', 'previous message used', 'previous message not used'], contrast);
        t.metric('followups', Object.fromEntries(contrast.map(([id, , withPrevious, without]) => [id, { withPrevious, without }])));
        t.note('The column "previous message not used" is a measurement, not an assertion: a host whose vector tier always returns its nearest memory may recall the fact without the previous message too.');
      }
    }
  }
];
