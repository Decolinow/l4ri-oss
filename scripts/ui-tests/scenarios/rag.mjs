// RAG through the console: create a transient collection in the New collection dialog, index a Word and a PDF document from the fixtures of the
// API harness (generated at run time, each with a planted fact), watch the ingestion status turn Ready, search with a question and check that the
// right document answers, delete a document and the collection. The embedding module is the one the API harness uses for its own collections
// (measured size); a few thousand embedding tokens in all.
import { buildCorpus, allFixtures } from '../../real-tests/lib/doc-corpus.mjs';
import { pickEmbeddingProvider, probeEmbedding, searchCollection, sourcesOf } from '../../real-tests/lib/rag.mjs';
import { clip } from '../../real-tests/lib/util.mjs';
import { parseLocaleNumber } from '../lib/checks.mjs';
import { uiTmpName } from '../lib/names.mjs';
import { chooseOption, openPath, settle, visibleDialog } from '../lib/ui.mjs';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

export const suite = 'rag';

const COLLECTION = uiTmpName('rag');
const FIXTURES = ['docx-plain', 'pdf-single-column'];

const collections = async (client) => ((await client.get('/api/admin/rag/collections')).json ?? []);
const main = (page) => page.locator('main');

async function embedder(t, ctx) {
  const provider = pickEmbeddingProvider(ctx);
  if (!provider) t.requiresRealProvider('no embedding-capable provider is configured');
  if (ctx.offline) t.requiresRealProvider('the retrieval checks need semantic embeddings: the offline provider cannot rank');
  const probe = await probeEmbedding(ctx, provider.name);
  if (probe.error) t.requiresRealProvider(`the embedding provider '${provider.name}' cannot embed: ${clip(probe.error, 200)}`);
  return { provider, dimensions: probe.dimensions };
}

export const scenarios = [
  {
    id: 'ui.rag.docx-pdf-lifecycle',
    title: 'RAG: create a collection in the dialog, index a DOCX and a PDF, see them become Ready, search and see the right document first, delete a document and the collection',
    routes: ['/admin/rag'],
    async run(t, ctx) {
      const { client } = ctx;
      const { provider, dimensions } = await embedder(t, ctx);
      for (const left of (await collections(client)).filter((entry) => entry.name === COLLECTION)) await client.del(`/api/admin/rag/collections/${left.id}`);
      const corpus = Object.fromEntries(allFixtures(buildCorpus()).map((entry) => [entry.id, entry]));
      const dir = mkdtempSync(join(tmpdir(), 'lari-ui-tmp-rag-'));
      ctx.defer('remove the temporary fixture files', () => rmSync(dir, { recursive: true, force: true }), { always: true, scenario: true });
      const files = {};
      for (const id of FIXTURES) { files[id] = join(dir, corpus[id].fileName); writeFileSync(files[id], corpus[id].bytes); }

      // The scores are printed in the number format of the tenant (0.0328 or 0,0328): read them back with the same locale.
      const locale = ((await client.get('/api/admin/presentation-settings')).json ?? {}).locale || 'en-US';
      const session = await t.open({ locale });
      const { page } = session;
      await openPath(session, '/admin/rag');
      await page.getByRole('button', { name: 'New collection' }).click();
      const dialog = visibleDialog(page);
      await dialog.waitFor({ state: 'visible' });
      await dialog.getByLabel('Name', { exact: true }).fill(COLLECTION);
      await dialog.getByLabel('Description').fill('UI validation collection. Safe to delete.');
      const moduleBox = dialog.getByRole('combobox', { name: 'Embedding module' });
      await chooseOption(page, moduleBox, provider.displayName);
      await page.locator('.ant-select-dropdown:visible').first().waitFor({ state: 'hidden', timeout: 5000 }).catch(() => {}); // the list closes after the choice; the stored module is checked after saving
      await dialog.locator('input[type="number"]').first().fill(String(dimensions));
      await dialog.getByRole('button', { name: 'Save collection' }).click();
      await dialog.waitFor({ state: 'hidden', timeout: 15_000 }).catch(() => {});
      await settle(page);
      let created = (await collections(client)).find((entry) => entry.name === COLLECTION);
      t.must('the dialog created the collection (it exists in the API)', Boolean(created), 'no collection named ' + COLLECTION);
      ctx.defer(`delete collection ${COLLECTION}`, async () => { for (const entry of (await collections(client)).filter((item) => item.name === COLLECTION)) await client.del(`/api/admin/rag/collections/${entry.id}`); }, { scenario: true });
      t.addEvidence('collectionId', created.id);
      t.check('the collection stores the chosen module and size', created.embeddingModuleName === provider.name && created.embeddingDimensions === dimensions, `${created.embeddingModuleName} ${created.embeddingDimensions}`);
      const row = page.getByRole('row', { name: new RegExp(COLLECTION) }).first();
      t.check('the collection is listed, enabled, with its dimensions', await row.isVisible() && /enabled/i.test(await row.innerText()) && (await row.innerText()).includes(String(dimensions)), (await row.innerText().catch(() => '')).slice(0, 120));
      await t.noInlineErrors('after creating the collection');

      await row.click();
      await main(page).getByText('This collection has no documents yet').waitFor({ state: 'visible', timeout: 10_000 }).catch(() => {});
      t.check('a new collection says it has no documents yet', /no documents yet/i.test(await main(page).innerText()), 'no empty state');

      // Index the two documents through the form: choose the file, see the extraction preview, index it, watch the status.
      for (const id of FIXTURES) {
        const fixture = corpus[id];
        if ((await page.locator('input[type="file"]').count()) === 0) await main(page).locator('button').filter({ hasText: /^\s*Add( knowledge)?\s*$/ }).first().click();
        await page.locator('input[type="file"]').first().setInputFiles(files[id]);
        await main(page).getByText('EXTRACTED DOCUMENT', { exact: false }).waitFor({ state: 'visible', timeout: 30_000 }).catch(() => {});
        const preview = await main(page).innerText();
        t.check(`${fixture.fileName}: the preview shows the extracted file and its chunks before indexing`, /Chunks\s+\d+/.test(preview) && preview.includes(fixture.fileName), clip(preview.slice(-300), 200));
        await page.getByRole('button', { name: 'Index document' }).click();
        // The document list shows the title (the file name without its extension), the chunk count or progress, and the status tag.
        const stem = fixture.fileName.replace(/\.[^.]+$/, '');
        const ready = await ctx.until(async () => { const whole = await main(page).innerText(); const titles = [stem, id === 'pdf-single-column' ? 'Lighthouse Ma' : stem]; const at = Math.max(...titles.map((title) => whole.indexOf(title))); const tail = at < 0 ? '' : whole.slice(at, at + 160); if (tail.includes('Failed')) return 'Failed'; return tail.includes(' chunks') && tail.includes('Ready') && !tail.includes('indexing') ? 'Ready' : null; }, { timeoutMs: 120_000, intervalMs: 1500 });
        t.check(`${fixture.fileName}: the document becomes Ready with its chunk count`, ready === 'Ready', `status ${ready ?? 'still processing'}; API ${JSON.stringify(((await client.get(`/api/admin/rag/collections/${created.id}/documents`)).json ?? []).map((doc) => [doc.fileName, doc.status, doc.chunkCount, doc.chunksDone, doc.chunksTotal, doc.error]))}; row ${(await main(page).getByRole('row').filter({ hasText: stem }).first().innerText().catch(() => 'none')).replace(/s+/g, ' ')}`);
      }
      const ingested = ((await client.get(`/api/admin/rag/collections/${created.id}/documents`)).json ?? []);
      t.check('the API agrees: both documents are Ready with chunks', ingested.length === 2 && ingested.every((doc) => doc.status === 'Ready' && doc.chunkCount > 0), JSON.stringify(ingested.map((doc) => [doc.fileName, doc.status, doc.chunkCount])));
      t.check('the header counts two indexed sources', /2 indexed sources/.test(await main(page).innerText()), 'count missing');

      // Search: the passage with the planted fact is among the first results and comes from the right document.
      const expectedTitle = { 'docx-plain': 'rag-docs-plain', 'pdf-single-column': 'Lighthouse Ma' };
      const relevances = {};
      for (const id of FIXTURES) {
        const fact = corpus[id].facts[0];
        const box = page.getByPlaceholder(/test how the tool will find/i);
        await box.fill(fact.question);
        const searchRequest = page.waitForRequest((request) => request.method() === 'POST' && /search/i.test(request.url()), { timeout: 15_000 }).catch(() => null);
        await page.getByRole('button', { name: 'Search', exact: true }).click();
        const sent = await searchRequest;
        t.note(`the screen searched with ${sent ? `${new URL(sent.url()).pathname} ${clip(sent.postData() ?? '', 160)}` : 'no recognised request'}`);
        const received = sent ? await (await sent.response())?.json().catch(() => null) : null;
        const receivedTitles = Array.isArray(received) ? sourcesOf(received) : [];
        const receivedRank = Array.isArray(received) ? received.findIndex((result) => JSON.stringify(result).includes(fact.answer)) : -1;
        const sameTitles = (list) => list.length === receivedTitles.length && list.every((card, position) => card.title === receivedTitles[position]);
        // The previous question's results stay on screen until the new response is drawn: wait for the screen to show what the response held.
        await ctx.until(async () => { const shown = await searchCards(page); return sameTitles(shown) && shown.some((card) => card.text.includes(fact.answer)); }, { timeoutMs: 15_000, intervalMs: 500 });
        const cards = await searchCards(page);
        const rank = cards.findIndex((card) => card.text.includes(fact.answer));
        t.check(`search "${clip(fact.question, 50)}" returns results`, cards.length >= 2, `${cards.length} results`);
        t.check(`the passage with ${fact.answer} is among the first three results`, rank >= 0 && rank < 3, `rank ${rank + 1} of ${cards.length}`);
        t.check(`that passage comes from ${corpus[id].fileName}`, rank >= 0 && cards[rank].title.startsWith(expectedTitle[id]), rank >= 0 ? cards[rank].title : 'no card');
        const api = await searchCollection(ctx, created.id, fact.question, 5);
        const apiRank = api.results.findIndex((result) => JSON.stringify(result).includes(fact.answer));
        const apiTitles = sourcesOf(api.results);
        t.note(`search API scores for the screen's question: ${api.results.map((result) => result.score ?? result.relevance ?? result.similarity ?? '?').join(', ')}`);
        t.defect('UI-D5', `the screen lists the results in the order the search request returned them (${fact.answer})`, receivedRank === rank || receivedRank < 0, `the response put the passage at rank ${receivedRank + 1} (${receivedTitles.join(' | ')}), the screen shows it at rank ${rank + 1} (${cards.map((card) => card.title).join(' | ')})`);
        t.check(`the search API ranks the same passage as the screen does (${fact.answer})`, apiRank === rank, `API rank ${apiRank + 1}, screen rank ${rank + 1}; API titles ${apiTitles.join(' | ')}; screen titles ${cards.map((card) => card.title).join(' | ')}`);
        // The result cards say "Rank N", "Score 0.0328" and carry a bar relative to the best result: no percentage any more.
        const scores = cards.map((card) => parseLocaleNumber(card.scoreText, locale));
        t.check('every result shows its rank in order (Rank 1, Rank 2, ...)', cards.length > 0 && cards.every((card, index) => card.rank === index + 1), cards.map((card) => card.rankText).join(', '));
        t.check('every result shows a raw score (Score 0.0328 style) and the score does not increase down the list', scores.length === cards.length && scores.every((value, index) => Number.isFinite(value) && value > 0 && (index === 0 || value <= scores[index - 1])), cards.map((card) => card.scoreText).join(', '));
        t.check('no result is shown as a percentage ("N% relevant" is gone)', cards.every((card) => !/%\s*relevant/i.test(card.text)), cards.map((card) => card.text.slice(0, 40)).join(' | '));
        const bars = cards.map((card) => card.bar);
        const bestScore = Math.max(...scores);
        t.check('the bar of each result is relative to the best result: the best one is full and the others follow their score', bars.length === cards.length && bars[0] === 100 && bars.every((value, index) => value !== null && value >= 0 && value <= 100 && Math.abs(value - Math.round((scores[index] / bestScore) * 100)) <= 1), `bars ${bars.join(', ')}; scores ${scores.join(', ')}`);
        const sentScores = Array.isArray(received) ? received.map((result) => Number(result.score)) : [];
        if (sentScores.length === cards.length && sentScores.every(Number.isFinite)) t.check('the score shown is the score the search returned (three significant digits)', cards.every((card, index) => Math.abs(scores[index] - sentScores[index]) <= Math.abs(sentScores[index]) * 0.006 + 1e-9), `shown ${scores.join(', ')}; returned ${sentScores.join(', ')}`);
        relevances[id] = { rank: rank + 1, score: rank >= 0 ? scores[rank] : null, all: scores };
      }
      t.metric('searchRanks', relevances);
      await t.noInlineErrors('after searching');

      // Delete the Word document through its panel (the row opens its metadata), then the collection.
      const docRow = main(page).locator('.rag-documents-card').getByText('rag-docs-plain', { exact: true }).first(); // the list shows the document title, not the file name
      await docRow.click();
      await main(page).locator('.rag-document-editor').getByText('rag-docs-plain', { exact: true }).first().waitFor({ state: 'visible', timeout: 10_000 }).catch(() => {});
      t.check('the row opens the metadata panel of that document', /rag-docs-plain/.test(await main(page).locator('.rag-document-editor').innerText().catch(() => '')) && /re-indexes all chunks/i.test(await main(page).innerText()), 'another document is open');
      await main(page).getByRole('button', { name: /^Delete / }).first().click();
      // One confirmation names the document, its chunks and the vectors that go with it; confirming it deletes at once (no second dialog).
      const confirmation = page.locator('.ant-modal-confirm:visible').last();
      await confirmation.waitFor({ state: 'visible', timeout: 5000 }).catch(() => {});
      const confirmText = (await confirmation.innerText().catch(() => '')).replace(/\s+/g, ' ');
      t.check('the confirmation is titled Delete document and names the document, its chunks and its vectors', /Delete document/.test(confirmText) && confirmText.includes('rag-docs-plain') && /\d+ chunks?/.test(confirmText) && /vectors/i.test(confirmText), clip(confirmText, 260));
      t.check('the confirmation says it cannot be undone', /cannot be undone/i.test(confirmText), clip(confirmText, 260));
      await confirmation.getByRole('button', { name: 'Delete document' }).click();
      await page.waitForTimeout(800);
      t.check('deleting a document asks only once (no second dialog)', (await page.locator('.ant-modal-confirm:visible, [role="dialog"]:visible').count()) === 0, 'a dialog is still open after confirming');
      await ctx.until(async () => ((await client.get(`/api/admin/rag/collections/${created.id}/documents`)).json ?? []).length === 1, { timeoutMs: 30_000, intervalMs: 1000 });
      const remaining = (await client.get(`/api/admin/rag/collections/${created.id}/documents`)).json ?? [];
      t.check('deleting the Word document leaves only the PDF in the API', remaining.length === 1 && remaining[0].fileName === corpus['pdf-single-column'].fileName, JSON.stringify(remaining.map((doc) => doc.fileName)));
      await ctx.until(async () => !(await main(page).locator('.rag-documents-card').innerText()).includes('rag-docs-plain'), { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the deleted document is gone from the list', !(await main(page).locator('.rag-documents-card').innerText()).includes('rag-docs-plain'), 'still listed');
      t.check('the PDF is still listed', (await main(page).locator('.rag-documents-card').innerText()).includes('Lighthouse Maintenance Manual'), 'the PDF vanished');

      await page.getByRole('button', { name: `More actions for ${COLLECTION}` }).click();
      await page.getByRole('menuitem', { name: /delete/i }).click();
      const collectionConfirmation = page.locator('.ant-modal-confirm:visible').last();
      await collectionConfirmation.waitFor({ state: 'visible', timeout: 5000 }).catch(() => {});
      t.check('deleting the collection asks first and names it', (await collectionConfirmation.innerText().catch(() => '')).includes(COLLECTION), 'no confirmation naming the collection');
      await collectionConfirmation.getByRole('button', { name: 'Delete' }).last().click();
      await ctx.until(async () => !(await collections(client)).some((entry) => entry.name === COLLECTION), { timeoutMs: 30_000, intervalMs: 1000 });
      t.check('deleting the collection removes it from the API', !(await collections(client)).some((entry) => entry.name === COLLECTION), 'still there');
      await ctx.until(async () => (await page.getByRole('row', { name: new RegExp(COLLECTION) }).count()) === 0, { timeoutMs: 10_000, intervalMs: 500 });
      t.check('the collection is gone from the list', (await page.getByRole('row', { name: new RegExp(COLLECTION) }).count()) === 0, 'still listed');
    }
  }
];

/** The result cards of the search box, in the order shown: { title, rank, rankText, scoreText, bar (0-100 or null), text }. */
async function searchCards(page) {
  return page.evaluate(() => [...document.querySelectorAll('main .rag-results > article')].map((card) => {
    const rankText = (card.querySelector('.rag-results__rank')?.textContent ?? '').trim();
    const scoreText = (card.querySelector('.rag-results__score-value')?.textContent ?? '').trim();
    const bar = /(\d+) out of 100/.exec(card.querySelector('svg[role="img"]')?.getAttribute('aria-label') ?? '');
    return {
      title: (card.querySelector('strong')?.textContent ?? '').trim(),
      rank: Number(/Rank\s+(\d+)/.exec(rankText)?.[1] ?? 0),
      rankText,
      scoreText,
      bar: bar ? Number(bar[1]) : null,
      text: (card.innerText ?? '').replace(/\s+/g, ' ')
    };
  }));
}
