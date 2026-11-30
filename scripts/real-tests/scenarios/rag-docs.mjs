// Document parsing and chunking quality: DOCX and PDF fixtures of different formats (lib/doc-corpus.mjs, described in
// docs/operations/rag-parsing-fixtures.md), each with planted, unique facts, uploaded through the real routes into transient collections
// (`lari-demo-tmp-rag-docs`, `lari-demo-tmp-rag-docs-cmp`, removed at the end of the run). The structure, chunking and refusal scenarios need
// an embedding module only to index (a few thousand embedding tokens plus the long files, about 50,000); the retrieval gates (hit@k by
// document, section and page, citations) need SEMANTIC embeddings: with the offline `local-echo` provider (hashed words) they are recorded as
// requires-real-provider and only the lexical checks run. The fixtures are generated at run time (nothing binary is committed).
//   docs/documents/index.md (formats, parser limits, source locations), docs/rag/index.md (chunking strategies), docs/api/index.md (upload, preview,
//   parse, chunk routes and the document_malformed answer).
import { buildCorpus } from '../lib/doc-corpus.mjs';
import { docx, para } from '../lib/doc-fixtures.mjs';
import { buildFormatCorpus } from '../lib/format-corpus.mjs';
import { createCollection, listDocuments, pickEmbeddingProvider, probeEmbedding, searchCollection, uploadDocument, waitIndexed } from '../lib/rag.mjs';
import { outputText, startRun, usageOf, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'rag-docs';

const TITLE = (fx) => `rag-docs ${fx.id}`;
const messageOf = (response) => response.json?.message ?? response.json?.detail ?? response.text ?? '';
const squash = (text) => String(text ?? '').replace(/\s+/g, ' ').trim();
const has = (text, needle) => squash(text).includes(squash(needle));
const rate = (hits, total) => (total ? hits / total : 0);
const pct = (value) => `${(value * 100).toFixed(0)}%`;
/** An answer must not carry a stack trace, a type name, a file path or a library message. */
const LEAK = /\bat [A-Z][\w.]+\(|\.cs:line|System\.|Microsoft\.|DocumentFormat|UglyToad|PdfPig|ExcelDataReader|Exception|Stack ?trace|[A-Z]:\\|\/(?:app|usr|var|home)\//;
const leaks = (text) => LEAK.test(String(text ?? ''));

/** Form with a file and extra fields (preview, parse). */
function fileForm(fx, fields = {}, contentType = fx.contentType) {
  const form = new FormData();
  form.append('file', new Blob([fx.bytes], { type: contentType }), fx.fileName);
  for (const [key, value] of Object.entries(fields)) form.append(key, String(value));
  return form;
}

async function readChunks(ctx, doc) {
  const chunks = new Array(doc.chunkCount);
  let next = 0;
  const worker = async () => {
    while (next < doc.chunkCount) {
      const index = next++;
      const response = await ctx.client.get(`/api/admin/rag/documents/${doc.id}/chunks/${index}?neighborLimit=1`);
      chunks[index] = response.status === 200 ? { index, text: response.json.text ?? '', sectionPath: response.json.sectionPath ?? null, pageStart: response.json.pageStart ?? null, pageEnd: response.json.pageEnd ?? null, charStart: response.json.charStart ?? null, charEnd: response.json.charEnd ?? null } : { index, error: `HTTP ${response.status}`, text: '' };
    }
  };
  await Promise.all(Array.from({ length: 6 }, worker));
  return chunks;
}

/** One provider and one measured size for the whole run; the failure is remembered too, so each scenario reports it without probing again. */
async function embedder(t, ctx) {
  if (ctx.ragDocsEmbedder === undefined) {
    const provider = pickEmbeddingProvider(ctx);
    if (!provider) ctx.ragDocsEmbedder = { error: 'no embedding-capable provider is configured' };
    else {
      const probe = await probeEmbedding(ctx, provider.name);
      ctx.ragDocsEmbedder = probe.error ? { error: `the embedding provider '${provider.name}' cannot embed: ${clip(probe.error, 200)}` } : { provider, dimensions: probe.dimensions, semantic: provider.name !== 'local-echo' };
    }
  }
  if (ctx.ragDocsEmbedder.error) t.requiresRealProvider(ctx.ragDocsEmbedder.error);
  return ctx.ragDocsEmbedder;
}

/** The main collection: every indexable fixture uploaded once with its description (memoized for the run). */
async function mainState(t, ctx) {
  if (ctx.ragDocsMain) return ctx.ragDocsMain;
  const { provider, dimensions, semantic } = await embedder(t, ctx);
  const corpus = buildCorpus();
  const collection = await createCollection(ctx, { name: ctx.tmp('rag-docs'), dimensions, module: provider.name });
  t.addEvidence('collectionId', collection.id);
  const rows = new Map();
  for (const fx of corpus.main.filter((entry) => !entry.refusal)) {
    const started = Date.now();
    const upload = await uploadDocument(ctx, collection.id, { fileName: fx.fileName, title: TITLE(fx), content: fx.bytes, contentType: fx.contentType, fields: { Description: fx.description } });
    rows.set(fx.id, { fx, upload, ms: Date.now() - started });
  }
  const state = await waitIndexed(ctx, collection.id, { timeoutMs: 600_000 });
  for (const row of rows.values()) {
    row.doc = state.docs.find((doc) => doc.title === TITLE(row.fx)) ?? null;
    row.chunks = row.doc?.status === 'Ready' ? await readChunks(ctx, row.doc) : [];
  }
  ctx.ragDocsMain = { provider, dimensions, semantic, corpus, collection, rows, docs: state.docs };
  return ctx.ragDocsMain;
}

const factChunk = (row, item) => row.chunks.find((chunk) => has(chunk.text, item.answer)) ?? null;

export const scenarios = [
  {
    id: 'rag-docs.parse-fidelity',
    title: 'Parse fidelity per format through POST /api/fileupload/parse: ordered snippets, headings, special characters, Word footnotes, headers and footers read (comments off by default), list numbers, merged table cells, page count',
    needs: [],
    async run(t, ctx) {
      const corpus = buildCorpus();
      const ids = ['docx-headings', 'docx-lists', 'docx-table', 'docx-links-styles', 'docx-header-footer-notes', 'docx-unicode', 'pdf-single-column', 'pdf-two-column', 'pdf-table', 'pdf-multipage-headers', 'pdf-unicode'];
      const texts = {};
      for (const id of ids) {
        const fx = corpus.main.find((entry) => entry.id === id);
        const response = await ctx.client.request('POST', '/api/fileupload/parse', { form: fileForm(fx), timeoutMs: 120_000 });
        t.must(`${id}: the parse route answers HTTP 200`, response.status === 200, `HTTP ${response.status} ${clip(messageOf(response), 200)}`);
        const body = response.json;
        const text = body.content ?? '';
        texts[id] = text;
        t.check(`${id}: file name, size and a non-empty extracted text come back (the text is not omitted)`, body.fileName === fx.fileName && body.sizeBytes === fx.bytes.length && body.contentOmitted === false && text.length > 0 && body.lineCount > 0, { sizeBytes: body.sizeBytes, expected: fx.bytes.length, contentOmitted: body.contentOmitted });
        if (fx.expect.pages) t.check(`${id}: the page count of the PDF is reported (${fx.expect.pages})`, Number(body.metadata?.pages ?? body.metadata?.Pages) === fx.expect.pages, body.metadata);
        // Every snippet is checked on its own; then the order. A missing snippet names itself in the report.
        let last = -1;
        let ordered = true;
        for (const snippet of fx.expect.snippets) {
          const at = text.replace(/\r\n/g, '\n').indexOf(snippet);
          t.check(`${id}: the extracted text holds '${clip(snippet, 70)}'`, at >= 0, clip(text, 200));
          if (at >= 0 && at < last) ordered = false;
          if (at >= 0) last = at;
        }
        t.check(`${id}: the snippets appear in document order`, ordered, 'out of order');
        for (const absent of fx.expect.absent) t.check(`${id}: '${clip(absent, 40)}' is not in the extracted text (documented: not read, or not a character of the text)`, !text.includes(absent), 'present');
        for (const [level, title] of fx.expect.headings) t.check(`${id}: the heading '${title}' is a level ${level} line`, new RegExp(`^${'#'.repeat(level)} ${title.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\s*$`, 'm').test(text), 'heading line missing');
      }
      // Reading order of two columns: the parser reads each page line by line across the columns (documented heuristic), so the columns interleave.
      const two = corpus.main.find((entry) => entry.id === 'pdf-two-column');
      const flat = squash(texts['pdf-two-column']);
      const leftBlock = squash(two.leftLines.slice(0, 2).join(' '));
      t.check('pdf-two-column: documented heuristic: the first two lines of the left column are NOT contiguous in the text (the columns interleave line by line)', !flat.includes(leftBlock), 'the columns were read one after the other');
      t.check('pdf-two-column: both planted tokens survive whole', two.facts.every((item) => flat.includes(item.answer)), two.facts.map((item) => item.answer));
      ctx.finding('Two-column PDF pages are read line by line across the columns, so the sentences of the two columns interleave (the documented heuristic of docs/documents/index.md, not a defect): a question about a fact in a column still finds it by its tokens, but a model reading the chunk sees mixed text.');
      // Repeated running header and footer: kept as text (no stripping is documented).
      const multi = corpus.main.find((entry) => entry.id === 'pdf-multipage-headers');
      const repeats = squash(texts['pdf-multipage-headers']).split(multi.expect.repeated[0]).length - 1;
      t.metric('repeatedHeaderOccurrences', { expected: multi.pagesCount, found: repeats });
      t.check('pdf-multipage-headers: the running header is kept on every page (RemoveRepeatedHeadersAndFooters is off by default)', repeats === multi.pagesCount, `${repeats} of ${multi.pagesCount}`);
      t.check('pdf-multipage-headers: the running header is not turned into a heading', !/^#+ Fleet Quarterly Review/m.test(texts['pdf-multipage-headers']), 'heading');
      // PDF table: a block of aligned single-word columns is read as a table, below the paragraph that precedes it.
      const table = texts['pdf-table'];
      t.check('pdf-table: the paragraph before the table comes before it and the closing note after it (reading order of page 1)', table.indexOf('Intro:') >= 0 && table.indexOf('Intro:') < table.indexOf('R-47') && table.indexOf('R-47') < table.indexOf('Closing note:'), clip(table, 300));
    }
  },
  {
    id: 'rag-docs.ingest-structure',
    title: 'Ingest every fixture through the upload route with its description: Ready, stored metadata, chunk counts in range, sections of the DOCX headings, page fields of the PDFs, character ranges',
    needs: [],
    async run(t, ctx) {
      const main = await mainState(t, ctx);
      t.metric('embeddingProvider', { name: main.provider.name, dimensions: main.dimensions, semantic: main.semantic });
      const summary = {};
      for (const { fx, upload, doc, chunks, ms } of main.rows.values()) {
        t.check(`${fx.id}: the upload is accepted (HTTP 200, 201 or 202)`, [200, 201, 202].includes(upload.status), `HTTP ${upload.status} ${clip(upload.error, 200)}`);
        if (!doc) { t.check(`${fx.id}: the document is in the collection`, false, 'missing'); continue; }
        t.check(`${fx.id}: the document is Ready`, doc.status === 'Ready', `${doc.status} ${doc.error ?? ''}`);
        if (doc.status !== 'Ready') continue;
        // The description feature: the short string sent with the upload is stored and returned by the list.
        t.check(`${fx.id}: the description sent with the upload is stored and returned`, doc.description === fx.description, doc.description);
        t.check(`${fx.id}: file name, content type and size are stored`, doc.fileName === fx.fileName && doc.contentType === fx.contentType && Number(doc.fileSizeBytes) === fx.bytes.length, { fileName: doc.fileName, contentType: doc.contentType, size: doc.fileSizeBytes });
        const range = fx.expect.chunks;
        summary[fx.id] = { chunks: doc.chunkCount, bytes: fx.bytes.length };
        t.check(`${fx.id}: the chunk count ${doc.chunkCount} is within ${range.min} to ${range.max}`, doc.chunkCount >= range.min && doc.chunkCount <= range.max, doc.chunkCount);
        t.check(`${fx.id}: every chunk can be read with the chunk route and none is empty`, chunks.length === doc.chunkCount && chunks.every((chunk) => !chunk.error && chunk.text.trim().length > 0), chunks.filter((chunk) => chunk.error || !chunk.text.trim()).map((chunk) => `${chunk.index}:${chunk.error ?? 'empty'}`));
        t.check(`${fx.id}: every chunk has a character range (charEnd after charStart) and the starts never go backwards`, chunks.every((chunk, i) => chunk.charStart != null && chunk.charEnd > chunk.charStart && (i === 0 || chunk.charStart >= chunks[i - 1].charStart)), chunks.slice(0, 4).map((chunk) => [chunk.charStart, chunk.charEnd]));
        if (fx.format === 'pdf') {
          t.check(`${fx.id}: every chunk of the PDF has pageStart and pageEnd within 1 to ${fx.expect.pages} (pageEnd not before pageStart)`, chunks.every((chunk) => Number.isInteger(chunk.pageStart) && Number.isInteger(chunk.pageEnd) && chunk.pageStart >= 1 && chunk.pageEnd <= fx.expect.pages && chunk.pageEnd >= chunk.pageStart), chunks.filter((chunk) => !Number.isInteger(chunk.pageStart)).map((chunk) => chunk.index));
          t.check(`${fx.id}: the pages never go backwards from chunk to chunk`, chunks.every((chunk, i) => i === 0 || chunk.pageStart >= chunks[i - 1].pageStart), chunks.map((chunk) => chunk.pageStart));
        } else {
          t.check(`${fx.id}: a format without pages has no pageStart or pageEnd (documented: Word has no reliable page boundaries)`, chunks.every((chunk) => chunk.pageStart == null && chunk.pageEnd == null), chunks.filter((chunk) => chunk.pageStart != null).map((chunk) => chunk.index));
        }
        for (const item of fx.facts.filter((entry) => entry.retrievable !== false)) {
          const chunk = factChunk({ chunks }, item);
          if (!t.check(`${item.id}: the planted token '${item.answer}' is whole in a chunk of ${fx.id}`, Boolean(chunk), 'in no chunk')) continue;
          if (item.section) t.check(`${item.id}: its chunk carries the section path '${item.section}'`, chunk.sectionPath === item.section, chunk.sectionPath);
          if (item.page && fx.format === 'pdf') t.check(`${item.id}: its chunk is on page ${item.page} (pageStart ${chunk.pageStart}, pageEnd ${chunk.pageEnd})`, chunk.pageStart <= item.page && item.page <= chunk.pageEnd, { pageStart: chunk.pageStart, pageEnd: chunk.pageEnd });
        }
        if (fx.expect.headings.length > 0 && fx.format === 'docx') {
          const paths = new Set(chunks.map((chunk) => chunk.sectionPath).filter(Boolean));
          const wanted = fx.expect.headings.map(([, title]) => title);
          t.check(`${fx.id}: every heading appears in some section path`, wanted.every((title) => [...paths].some((path) => path.split(' > ').includes(title))), wanted.filter((title) => ![...paths].some((path) => path.split(' > ').includes(title))));
        }
      }
      for (const id of ['docx-plain', 'docx-tiny']) {
        const row = main.rows.get(id);
        if (row?.doc?.status === 'Ready') t.check(`${id}: has no section path (no headings)`, row.chunks.every((chunk) => !chunk.sectionPath), row.chunks.map((chunk) => chunk.sectionPath));
      }
      t.check('docx-tiny: a one-sentence document is exactly one chunk', main.rows.get('docx-tiny')?.doc?.chunkCount === 1, main.rows.get('docx-tiny')?.doc?.chunkCount);
      t.check('the collection lists the fixtures and nothing else', main.docs.length === main.rows.size - [...main.rows.values()].filter((row) => !row.doc).length, main.docs.map((doc) => doc.title));
      t.metric('chunksPerDocument', summary);
      // The footnote, header and footer of the Word file are read (docs/documents/index.md): each sits in a chunk of its own section, away from the body; the review comment is off by default.
      const notes = main.rows.get('docx-header-footer-notes');
      if (notes?.doc?.status === 'Ready') {
        const holding = (token) => notes.chunks.find((chunk) => chunk.text.includes(token));
        t.check('docx-header-footer-notes: the footnote text is in a chunk of the section Footnotes', holding('FOOTNOTE-MARK-DELTA-5150')?.sectionPath === 'Footnotes', holding('FOOTNOTE-MARK-DELTA-5150')?.sectionPath);
        t.check('docx-header-footer-notes: the header and the footer are in a chunk of the section Headers and footers', holding('HEADER-MARK-ALPHA-90210')?.sectionPath === 'Headers and footers' && holding('FOOTER-MARK-OMEGA-31337')?.sectionPath === 'Headers and footers', { header: holding('HEADER-MARK-ALPHA-90210')?.sectionPath, footer: holding('FOOTER-MARK-OMEGA-31337')?.sectionPath });
        t.check('docx-header-footer-notes: the body fact keeps the section path of its heading, not the notes', holding('OA-5528')?.sectionPath === 'Orchard Archive Retention Rules', holding('OA-5528')?.sectionPath);
        t.check('docx-header-footer-notes: the review comment is in no chunk (comments are off by default)', notes.chunks.every((chunk) => !/COMMENT-MARK-SIGMA-4410/.test(chunk.text)), notes.chunks.map((chunk) => clip(chunk.text, 60)));
      }
      ctx.finding('Word footnotes, endnotes, headers and footers are read under their own sections (docs/documents/index.md), so a fact that exists only in a footnote is retrievable; review comments, hidden text, tracked deletions and hidden worksheets stay out unless the host turns the parse options on.');
    }
  },
  {
    id: 'rag-docs.chunking-quality',
    title: 'Chunking quality of the stored chunks: size within the budget, overlap as configured, no cut inside a word, planted facts whole, counts proportional to length, lists and tables kept together',
    needs: [],
    async run(t, ctx) {
      const main = await mainState(t, ctx);
      const BUDGET = 500; // the upload default: 500 estimated tokens (4 characters each), overlap 50
      const tokens = (text) => Math.ceil(text.length / 4);
      let overlapped = 0;
      let pairs = 0;
      for (const { fx, doc, chunks } of main.rows.values()) {
        if (doc?.status !== 'Ready') continue;
        const over = chunks.filter((chunk) => tokens(chunk.text) > BUDGET);
        t.check(`${fx.id}: no chunk is over the ${BUDGET}-token budget (4 characters per token, overlap included)`, over.length === 0, over.map((chunk) => `#${chunk.index}: ${tokens(chunk.text)}`));
        // Overlap (50 tokens): when the previous chunk leaves room, the next one starts with its last words.
        for (let i = 1; i < chunks.length; i++) {
          const first = squash(chunks[i].text).split(' ').slice(0, 3).join(' ');
          const tail = squash(chunks[i - 1].text).split(' ').slice(-60).join(' ');
          pairs++;
          if (first && tail.includes(first) && !/^#/.test(first)) overlapped++;
        }
      }
      t.metric('overlap', { chunkPairs: pairs, startingWithThePreviousTail: overlapped });
      t.check('overlap as configured (50 tokens): chunks that have room start with the tail of the previous chunk (a full chunk has none, documented)', overlapped >= 3, `${overlapped} of ${pairs}`);
      // No cut inside a word: the first and last word of every chunk of a long file belong to the vocabulary of its source text.
      for (const id of ['docx-long', 'pdf-long', 'docx-plain']) {
        const row = main.rows.get(id);
        if (row?.doc?.status !== 'Ready') continue;
        const source = row.fx.sourceText ?? row.fx.paragraphs.join('\n');
        const vocabulary = new Set(source.split(/\s+/).map((word) => word.replace(/^[^\p{L}\p{N}]+|[^\p{L}\p{N}]+$/gu, '')).filter(Boolean));
        const edge = (word) => word.replace(/^[^\p{L}\p{N}]+|[^\p{L}\p{N}]+$/gu, '');
        const bad = [];
        for (const chunk of row.chunks) {
          const words = squash(chunk.text).split(' ').map(edge).filter(Boolean);
          for (const word of [words[0], words[words.length - 1]]) if (word && !vocabulary.has(word)) bad.push(`#${chunk.index}: '${word}'`);
        }
        t.check(`${id}: no chunk starts or ends inside a word (${row.chunks.length} chunks)`, bad.length === 0, bad.slice(0, 8));
        const chars = source.length;
        t.check(`${id}: the chunk count follows the length (${chars} characters, ${row.doc.chunkCount} chunks, between 500 and 2,200 characters per chunk on average)`, chars / row.doc.chunkCount >= 500 && chars / row.doc.chunkCount <= 2200, chars / row.doc.chunkCount);
      }
      const long = main.rows.get('docx-long');
      const longPdf = main.rows.get('pdf-long');
      if (long?.doc && longPdf?.doc) t.check('two files of about the same text length (a Word and a PDF of 30+ pages) give chunk counts within 40 percent of each other', Math.abs(long.doc.chunkCount - longPdf.doc.chunkCount) / Math.max(long.doc.chunkCount, longPdf.doc.chunkCount) <= 0.4, { docx: long.doc.chunkCount, pdf: longPdf.doc.chunkCount });
      // Planted facts are whole sentences inside one chunk (a budget split at a word boundary can still fall inside a sentence: a metric, not a gate).
      let sentences = 0;
      let whole = 0;
      for (const { fx, doc, chunks } of main.rows.values()) {
        if (doc?.status !== 'Ready') continue;
        if (fx.id === 'pdf-two-column') continue; // the columns interleave by design, no sentence is whole
        for (const item of fx.facts.filter((entry) => entry.retrievable !== false && entry.text.includes(' ') && !entry.text.includes('|'))) {
          sentences++;
          if (chunks.some((chunk) => has(chunk.text, item.text))) whole++;
          else t.note(`the sentence of ${item.id} is cut between two chunks of ${fx.id}`);
        }
      }
      t.metric('plantedSentencesWhole', { whole, total: sentences });
      t.check('at least 90 percent of the planted sentences are whole inside one chunk', rate(whole, sentences) >= 0.9, `${whole} of ${sentences}`);
      // Lists and tables.
      const lists = main.rows.get('docx-lists');
      if (lists?.doc?.status === 'Ready') t.check('docx-lists: the items of both lists are in one chunk, in order, bullets as "- " lines and the steps numbered, the nested items indented', has(lists.chunks.map((chunk) => chunk.text).join('\n'), '- Wear splash goggles at all times - Goggles must carry the mark ANSI-Z87') && has(lists.chunks.map((chunk) => chunk.text).join('\n'), '1. Close the main valve 2. Purge the line for ninety seconds 1. Check the pressure gauge reads zero 3. ') && lists.chunks.some((chunk) => ['Close the main valve', 'Purge the line for ninety seconds', 'Log the purge in the red binder'].every((item) => chunk.text.includes(item))), lists.chunks.map((chunk) => clip(chunk.text, 80)));
      for (const id of ['docx-table', 'docx-table-long']) {
        const row = main.rows.get(id);
        if (row?.doc?.status !== 'Ready') continue;
        const split = row.fx.expect.table.rows.filter((cells) => { const line = `| ${cells.join(' | ')} |`; return !row.chunks.some((chunk) => chunk.text.includes(line)); });
        t.check(`${id}: every table row stays whole inside one chunk (${row.fx.expect.table.rows.length} rows, ${row.doc.chunkCount} chunks)`, split.length === 0, `${split.length} rows are cut or missing, first: ${split[0]?.join(' | ')}`);
        if (split.length > 0 && id === 'docx-table-long') ctx.finding(`The upload route chunks the extracted text, not the structured blocks, so a table longer than the chunk budget is split at a word boundary in the middle of a row (${split.length} of ${row.fx.expect.table.rows.length} rows of docx-table-long are cut). The atomic tables of docs/rag/index.md apply only to structure-aware block input.`);
      }
      // PDF multipage: the running header must not wreck the sections: every page heading starts a chunk.
      const multi = main.rows.get('pdf-multipage-headers');
      if (multi?.doc?.status === 'Ready') t.check('pdf-multipage-headers: every section heading starts a chunk with its own section path', multi.fx.expect.headings.every(([, title]) => multi.chunks.some((chunk) => chunk.sectionPath === title)), multi.fx.expect.headings.map(([, title]) => title).filter((title) => !multi.chunks.some((chunk) => chunk.sectionPath === title)));
    }
  },
  {
    id: 'rag-docs.chunking-policy',
    title: 'A different chunking policy changes the result as documented (preview and re-ingest), and re-ingesting the same file is idempotent',
    needs: [],
    async run(t, ctx) {
      const main = await mainState(t, ctx);
      const row = main.rows.get('docx-plain');
      t.must('docx-plain is indexed', row?.doc?.status === 'Ready', row?.doc?.status);
      const fx = row.fx;
      const base = `/api/admin/rag/collections/${main.collection.id}/documents`;
      // Preview (no indexing): default 500 tokens against 150 tokens with 20 overlap. A preview shows at most 20 chunks.
      const wide = await ctx.client.request('POST', `${base}/preview`, { form: fileForm(fx) });
      const narrow = await ctx.client.request('POST', `${base}/preview`, { form: fileForm(fx, { maxTokensPerChunk: 150, overlapTokens: 20 }) });
      t.must('both previews answer HTTP 200', wide.status === 200 && narrow.status === 200, `HTTP ${wide.status}/${narrow.status} ${clip(messageOf(narrow), 120)}`);
      t.check('preview: 150 tokens give more chunks than the default 500 (documented: the budget changes the count inside one block)', narrow.json.chunkCount > wide.json.chunkCount, { wide: wide.json.chunkCount, narrow: narrow.json.chunkCount });
      t.check('preview: every chunk of the 150-token policy is within 150 tokens', narrow.json.chunks.every((chunk) => chunk.tokenCount <= 150), narrow.json.chunks.map((chunk) => chunk.tokenCount));
      t.check('preview: the default chunking of the preview route has no overlap (500 tokens, 0), the policy has 20', wide.json.chunks.every((chunk, i) => i === 0 || !squash(chunk.content).startsWith(squash(wide.json.chunks[i - 1].content).split(' ').slice(-3).join(' '))), 'overlap in the default preview');
      t.check('preview: nothing was indexed (the document count is unchanged)', (await listDocuments(ctx, main.collection.id)).length === main.docs.length, 'changed');
      // Re-ingest with the narrow policy in place (replace=true), twice, then put the default back.
      const before = row.doc;
      const upload = (fields) => uploadDocument(ctx, main.collection.id, { fileName: fx.fileName, title: TITLE(fx), content: fx.bytes, contentType: fx.contentType, replace: true, fields: { Description: fx.description, ...fields } });
      const first = await upload({ maxTokensPerChunk: 150, overlapTokens: 20 });
      t.must('re-ingest with replace=true answers 200 and replaced true on the same document id', [200, 201].includes(first.status) && first.doc?.id === before.id && first.doc.replaced === true, `HTTP ${first.status} ${clip(first.error ?? JSON.stringify(first.doc), 200)}`);
      let state = await waitIndexed(ctx, main.collection.id, { timeoutMs: 300_000 });
      const narrowDoc = state.docs.find((doc) => doc.id === before.id);
      t.check('the 150-token policy makes more chunks of the same file than the default', narrowDoc.status === 'Ready' && narrowDoc.chunkCount > before.chunkCount, { default: before.chunkCount, narrow: narrowDoc.chunkCount });
      const narrowChunks = await (async () => { const out = []; for (let i = 0; i < narrowDoc.chunkCount; i++) out.push((await ctx.client.get(`/api/admin/rag/documents/${narrowDoc.id}/chunks/${i}`)).json?.text ?? ''); return out; })();
      t.check('every stored chunk of the narrow policy is within 150 tokens (overlap included)', narrowChunks.every((text) => Math.ceil(text.length / 4) <= 150), narrowChunks.map((text) => Math.ceil(text.length / 4)));
      t.check('the narrow policy has overlap: some chunk starts with the tail of the previous one', narrowChunks.some((text, i) => i > 0 && squash(narrowChunks[i - 1]).split(' ').slice(-40).join(' ').includes(squash(text).split(' ').slice(0, 3).join(' '))), 'no overlap found');
      // Idempotent: the same file with the same policy again gives the same document, the same count and the same chunk texts.
      const second = await upload({ maxTokensPerChunk: 150, overlapTokens: 20 });
      state = await waitIndexed(ctx, main.collection.id, { timeoutMs: 300_000 });
      const again = state.docs.find((doc) => doc.id === before.id);
      const againChunks = [];
      for (let i = 0; i < again.chunkCount; i++) againChunks.push((await ctx.client.get(`/api/admin/rag/documents/${again.id}/chunks/${i}`)).json?.text ?? '');
      t.check('re-ingesting the same file with the same policy is idempotent: one document, the same chunk count and byte-identical chunk texts', [200, 201].includes(second.status) && state.docs.length === main.docs.length && again.chunkCount === narrowDoc.chunkCount && JSON.stringify(againChunks) === JSON.stringify(narrowChunks), { status: second.status, docs: state.docs.length, chunks: [narrowDoc.chunkCount, again.chunkCount] });
      const hits = await searchCollection(ctx, main.collection.id, narrowChunks[0].slice(0, 200), 10);
      const ids = hits.results.map((result) => `${result.metadata?.documentId}:${result.metadata?.chunkIndex}`);
      t.check('after the re-ingest no chunk is listed twice in a search (no leftover of the first ingest)', new Set(ids).size === ids.length, ids);
      // A plain upload of the same content without replace is a duplicate.
      const dup = await uploadDocument(ctx, main.collection.id, { fileName: fx.fileName, title: `${TITLE(fx)} copy`, content: fx.bytes, contentType: fx.contentType });
      t.check('the same content without replace is HTTP 409 rag_document_duplicate', dup.status === 409 && dup.response.json?.code === 'rag_document_duplicate' && dup.response.json.existingDocumentId === before.id, `HTTP ${dup.status} ${clip(dup.error, 160)}`);
      // Put the default back: the same bytes as the first ingest.
      await upload({ maxTokensPerChunk: 500, overlapTokens: 50 });
      state = await waitIndexed(ctx, main.collection.id, { timeoutMs: 300_000 });
      const restored = state.docs.find((doc) => doc.id === before.id);
      const restoredChunks = await readChunks(ctx, restored);
      t.check('the default chunking put back (explicit 500 and 50) gives the first ingest again (same count, same texts)', restored.chunkCount === before.chunkCount && JSON.stringify(restoredChunks.map((chunk) => chunk.text)) === JSON.stringify(row.chunks.map((chunk) => chunk.text)), { before: before.chunkCount, restored: restored.chunkCount });
      row.doc = restored;
      row.chunks = restoredChunks;
    }
  },
  {
    id: 'rag-docs.refusals',
    title: 'Refusal and error cases with the documented status and a message without internal detail: corrupt, encrypted, ZIP bomb, wrong bytes, empty, image-only, unsupported type, no file, content type, too large',
    needs: [],
    async run(t, ctx) {
      const main = await mainState(t, ctx);
      const collectionId = main.collection.id;
      const base = `/api/admin/rag/collections/${collectionId}/documents`;
      const corpus = main.corpus;
      const before = (await listDocuments(ctx, collectionId)).length;
      for (const fx of corpus.main.filter((entry) => entry.refusal)) {
        const upload = await uploadDocument(ctx, collectionId, { fileName: fx.fileName, title: TITLE(fx), content: fx.bytes, contentType: fx.contentType });
        const message = upload.error ?? upload.doc?.error ?? '';
        if (fx.refusal.code) {
          t.check(`${fx.id}: the upload is HTTP 400 with code ${fx.refusal.code} and a message`, upload.status === 400 && upload.response.json?.code === fx.refusal.code && message.length > 0, `HTTP ${upload.status} ${clip(upload.response.text, 200)}`);
        } else {
          // Empty or image-only: refused with 400 and a message that says there is no text, or a Failed document with that error (never an indexed empty document).
          const refused = upload.status === 400 || upload.doc?.status === 'Failed';
          t.check(`${fx.id}: an empty or image-only file is refused (HTTP 400, or a Failed document) and never indexed with zero chunks`, refused && !(upload.doc?.status === 'Ready'), `HTTP ${upload.status} ${clip(upload.response.text, 200)}`);
          t.check(`${fx.id}: the message says that there is no text to index`, /no (indexable |extractable |readable )?(content|text)|empty|nothing to index|no text/i.test(message), clip(message, 200));
          t.note(`${fx.id}: upload answered HTTP ${upload.status}: ${clip(message, 160)}`);
        }
        t.check(`${fx.id}: the message carries no stack trace, type name, library name or file path`, !leaks(message) && !leaks(upload.response.text), clip(upload.response.text, 240));
      }
      const after = await waitIndexed(ctx, collectionId, { timeoutMs: 120_000 });
      const stray = after.docs.filter((doc) => doc.status !== 'Ready');
      for (const doc of stray) await ctx.client.del(`/api/admin/rag/documents/${doc.id}`);
      t.check('the refused files left no document behind (a Failed row of an empty file counts as a leftover)', after.docs.length === before, after.docs.map((doc) => `${doc.title}:${doc.status}`));
      if (stray.length > 0) ctx.finding(`An empty or image-only file leaves a Failed document row in the collection instead of being refused before it is stored (${stray.map((doc) => doc.title).join(', ')}).`);

      // The same refusals through the other routes: preview and parse answer the same stable error.
      const byId = (id) => corpus.main.find((entry) => entry.id === id);
      for (const id of ['docx-truncated', 'pdf-encrypted']) {
        const preview = await ctx.client.request('POST', `${base}/preview`, { form: fileForm(byId(id)) });
        t.check(`${id}: the preview route is HTTP 400 with code document_malformed too`, preview.status === 400 && preview.json?.code === 'document_malformed' && !leaks(preview.text), `HTTP ${preview.status} ${clip(preview.text, 200)}`);
      }
      for (const id of ['docx-not-a-zip', 'pdf-garbage']) {
        const parse = await ctx.client.request('POST', '/api/fileupload/parse', { form: fileForm(byId(id)) });
        t.check(`${id}: POST /api/fileupload/parse is HTTP 400 with code document_malformed too`, parse.status === 400 && parse.json?.code === 'document_malformed' && !leaks(parse.text), `HTTP ${parse.status} ${clip(parse.text, 200)}`);
      }
      // A batch import with one malformed file imports none of the files.
      const batch = new FormData();
      for (const id of ['docx-tiny', 'docx-truncated']) { const fx = id === 'docx-tiny' ? main.rows.get(id).fx : byId(id); batch.append('files', new Blob([fx.bytes], { type: fx.contentType }), id === 'docx-tiny' ? 'rag-docs-batch-tiny.docx' : fx.fileName); }
      const imported = await ctx.client.request('POST', `/api/admin/rag/collections/${collectionId}/import`, { form: batch });
      t.check('batch import: one malformed file is HTTP 400 document_malformed naming the file, and the good file is not imported', imported.status === 400 && imported.json?.code === 'document_malformed' && /rag-docs-truncated\.docx/.test(messageOf(imported)) && (await listDocuments(ctx, collectionId)).length === before, `HTTP ${imported.status} ${clip(imported.text, 200)}`);

      // Type handling: the extension selects the parser, the declared content type is not checked.
      const probe = { id: 'probe', fileName: 'rag-docs-type-probe.docx', bytes: docx({ body: para('Content type probe: the probe token is CT-4410-ZX.') }), contentType: 'application/x-not-a-real-type' };
      const typed = await uploadDocument(ctx, collectionId, { fileName: probe.fileName, title: 'rag-docs type probe', content: probe.bytes, contentType: probe.contentType });
      t.check('a Word file declared with an unknown content type is accepted (documented: the content type is not used to validate)', [200, 201, 202].includes(typed.status), `HTTP ${typed.status} ${clip(typed.error, 160)}`);
      await waitIndexed(ctx, collectionId, { timeoutMs: 120_000 });
      const typedDoc = (await listDocuments(ctx, collectionId)).find((doc) => doc.title === 'rag-docs type probe');
      t.check('and the stored content type is the declared one', typedDoc?.contentType === probe.contentType && typedDoc.status === 'Ready', typedDoc?.contentType);
      if (typedDoc) await ctx.client.del(`/api/admin/rag/documents/${typedDoc.id}`);
      const unsupported = await uploadDocument(ctx, collectionId, { fileName: 'rag-docs-legacy.doc', title: 'rag-docs legacy', content: probe.bytes, contentType: 'application/msword' });
      t.check('a .doc file (no parser) is refused with HTTP 400 and a message without internal detail', unsupported.status === 400 && (unsupported.error ?? '').length > 0 && !leaks(unsupported.response.text), `HTTP ${unsupported.status} ${clip(unsupported.response.text, 200)}`);
      const none = await ctx.client.request('POST', `${base}/upload`, { form: (() => { const f = new FormData(); f.append('Title', 'rag-docs no file'); return f; })() });
      t.check('an upload without a file is HTTP 400 "Select a file."', none.status === 400 && /select a file/i.test(messageOf(none)), `HTTP ${none.status} ${clip(none.text, 120)}`);
      // Too large: the upload limit is 25 MiB per request.
      const big = new FormData();
      big.append('File', new Blob([Buffer.alloc(26 * 1024 * 1024, 0x61)], { type: 'text/plain' }), 'rag-docs-too-large.txt');
      big.append('Title', 'rag-docs too large');
      let bigStatus;
      let bigText = '';
      try { const response = await ctx.client.request('POST', `${base}/upload`, { form: big, timeoutMs: 120_000 }); bigStatus = response.status; bigText = response.text; } catch (error) { bigStatus = `connection closed (${error.message})`; }
      t.check('a 26 MiB upload is refused (HTTP 413, or 400; a closed connection also counts) and nothing is stored', [413, 400].includes(bigStatus) || String(bigStatus).startsWith('connection closed'), `${bigStatus} ${clip(bigText, 120)}`);
      t.check('the too-large answer carries no internal detail', !leaks(bigText), clip(bigText, 160));
      t.check('nothing was left behind by the refusals', (await listDocuments(ctx, collectionId)).length === before, 'documents changed');
    }
  },
  {
    id: 'rag-docs.retrieval',
    title: 'Retrieval: a question per planted fact finds its document, section and page (hit@k, citations fields); the footnote, header and footer text of the Word file is searchable, its review comment is not',
    needs: [],
    async run(t, ctx) {
      const main = await mainState(t, ctx);
      const { semantic } = main;
      const rows = [];
      for (const { fx, doc } of main.rows.values()) {
        if (doc?.status !== 'Ready') continue;
        for (const item of fx.facts.filter((entry) => entry.retrievable !== false)) {
          const natural = await searchCollection(ctx, main.collection.id, item.question, 5);
          const exact = await searchCollection(ctx, main.collection.id, item.text, 5);
          const find = (results) => results.findIndex((result) => has(result.content, item.answer));
          const docRank = natural.results.findIndex((result) => result.metadata?.title === TITLE(fx));
          const chunkRank = find(natural.results);
          const hit = chunkRank >= 0 ? natural.results[chunkRank] : null;
          rows.push({ fx, item, docRank, chunkRank, exactRank: find(exact.results), exactStatus: exact.status, hit, status: natural.status, sectionOk: hit ? (item.section ? hit.metadata?.sectionPath === item.section : null) : false, pageOk: hit && item.page && fx.format === 'pdf' ? Number(hit.metadata?.pageStart) <= item.page && item.page <= Number(hit.metadata?.pageEnd) : null });
        }
      }
      t.check('every search answered HTTP 200', rows.every((row) => row.status === 200 && row.exactStatus === 200), rows.filter((row) => row.status !== 200).map((row) => row.item.id));
      // Lexical checks (the exact planted sentence as the query) hold with any embedding provider.
      const exactable = rows.filter((row) => !row.item.text.includes('|') && row.fx.id !== 'pdf-two-column');
      t.check(`the exact planted sentence finds its own chunk in the first five results (${exactable.length} facts)`, rate(exactable.filter((row) => row.exactRank >= 0).length, exactable.length) >= 0.9, exactable.filter((row) => row.exactRank < 0).map((row) => row.item.id));
      const sample = rows.find((row) => row.hit);
      t.check('a result carries the document title, document id, chunk index and content', Boolean(sample) && ['title', 'documentId', 'chunkIndex'].every((key) => sample.hit.metadata?.[key] !== undefined) && typeof sample.hit.content === 'string', sample?.hit?.metadata);
      const pdfHit = rows.find((row) => row.fx.format === 'pdf' && row.hit);
      const docxHit = rows.find((row) => row.fx.format === 'docx' && row.hit);
      t.check('a PDF result carries pageStart and pageEnd (the page of the citation)', Boolean(pdfHit) && Number.isInteger(Number(pdfHit.hit.metadata?.pageStart)) && Number.isInteger(Number(pdfHit.hit.metadata?.pageEnd)), pdfHit?.hit?.metadata);
      t.check('a Word result carries no page', Boolean(docxHit) && docxHit.hit.metadata?.pageStart == null, docxHit?.hit?.metadata);
      for (const marker of ['HEADER-MARK-ALPHA-90210', 'FOOTER-MARK-OMEGA-31337', 'FOOTNOTE-MARK-DELTA-5150']) {
        const response = await searchCollection(ctx, main.collection.id, marker, 5);
        t.check(`'${marker}' is found in a chunk (the Word file's header, footer and footnote are indexed under their own sections)`, response.results.some((result) => result.content.includes(marker)), response.results.map((result) => clip(result.content, 50)));
      }
      const comment = await searchCollection(ctx, main.collection.id, 'COMMENT-MARK-SIGMA-4410 check with legal', 5);
      t.check("'COMMENT-MARK-SIGMA-4410' is in no chunk (review comments are off by default)", comment.results.every((result) => !result.content.includes('COMMENT-MARK-SIGMA-4410')), 'found');
      const total = rows.length;
      const metrics = { facts: total, docHitAt1: rate(rows.filter((row) => row.docRank === 0).length, total), docHitAt5: rate(rows.filter((row) => row.docRank >= 0).length, total), chunkHitAt5: rate(rows.filter((row) => row.chunkRank >= 0).length, total), sectionOk: rate(rows.filter((row) => row.sectionOk === true).length, rows.filter((row) => row.sectionOk !== null).length), pageOk: rate(rows.filter((row) => row.pageOk === true).length, rows.filter((row) => row.pageOk !== null).length), embedding: main.provider.name };
      t.metric('retrieval', metrics);
      t.metric('perFormat', Object.fromEntries(['docx', 'pdf'].map((format) => { const list = rows.filter((row) => row.fx.format === format); return [format, { facts: list.length, docHitAt5: rate(list.filter((row) => row.docRank >= 0).length, list.length), chunkHitAt5: rate(list.filter((row) => row.chunkRank >= 0).length, list.length) }]; })));
      t.metric('missed', rows.filter((row) => row.chunkRank < 0).map((row) => ({ fact: row.item.id, doc: row.docRank, question: row.item.question })));
      const gate = (name, value, floor) => (semantic ? t.check(`${name} >= ${floor} (measured ${pct(value)})`, value >= floor, pct(value)) : t.skipCheck(`${name} >= ${floor} (measured ${pct(value)})`, `needs semantic embeddings: the embedding provider is ${main.provider.name} (hashed words); rerun without --embedding-module local-echo`, 'requires-real-provider'));
      gate('hit@5 by document', metrics.docHitAt5, 0.9);
      gate('the chunk with the planted token is in the first five', metrics.chunkHitAt5, 0.85);
      gate('hit@1 by document', metrics.docHitAt1, 0.7);
      gate('the section path of the hit chunk is the expected one', metrics.sectionOk, 0.85);
      gate('the page range of the hit chunk of a PDF contains the expected page', metrics.pageOk, 0.85);
      for (const format of ['docx', 'pdf']) gate(`${format}: chunk hit@5`, rate(rows.filter((row) => row.fx.format === format && row.chunkRank >= 0).length, rows.filter((row) => row.fx.format === format).length), 0.8);
    }
  },
  {
    id: 'rag-docs.format-comparison',
    title: 'The same content as Word, PDF and Markdown: the same sections, the same chunk text and the same retrieval for every fact (second transient collection)',
    needs: [],
    async run(t, ctx) {
      const { provider, dimensions, semantic } = await embedder(t, ctx);
      const corpus = buildCorpus();
      const collection = await createCollection(ctx, { name: ctx.tmp('rag-docs-cmp'), dimensions, module: provider.name, scenario: true });
      t.addEvidence('collectionId', collection.id);
      for (const fx of corpus.cmp) await uploadDocument(ctx, collection.id, { fileName: fx.fileName, title: TITLE(fx), content: fx.bytes, contentType: fx.contentType, fields: { Description: fx.description } });
      const state = await waitIndexed(ctx, collection.id, { timeoutMs: 300_000, expected: 3 });
      const rows = {};
      for (const fx of corpus.cmp) {
        const doc = state.docs.find((entry) => entry.title === TITLE(fx));
        t.must(`${fx.id}: indexed (Ready)`, doc?.status === 'Ready', `${doc?.status} ${doc?.error ?? ''}`);
        rows[fx.format] = { fx, doc, chunks: await readChunks(ctx, doc) };
      }
      t.check('the three formats give the same chunk count', new Set(Object.values(rows).map((row) => row.doc.chunkCount)).size === 1, Object.fromEntries(Object.entries(rows).map(([format, row]) => [format, row.doc.chunkCount])));
      for (const item of corpus.cmp[0].facts) {
        const chunks = Object.fromEntries(Object.entries(rows).map(([format, row]) => [format, factChunk(row, item)]));
        t.check(`${item.id}: the token '${item.answer}' is whole in a chunk of every format`, Object.values(chunks).every(Boolean), Object.fromEntries(Object.entries(chunks).map(([format, chunk]) => [format, Boolean(chunk)])));
        if (!Object.values(chunks).every(Boolean)) continue;
        t.check(`${item.id}: the same section path in every format ('${item.section}')`, Object.values(chunks).every((chunk) => chunk.sectionPath === item.section), Object.fromEntries(Object.entries(chunks).map(([format, chunk]) => [format, chunk.sectionPath])));
        t.check(`${item.id}: Word and Markdown give the same chunk text (byte for byte after whitespace)`, squash(chunks.docx.text) === squash(chunks.md.text), { docx: clip(chunks.docx.text, 160), md: clip(chunks.md.text, 160) });
        t.check(`${item.id}: the PDF chunk has the same text, apart from the page footer`, squash(chunks.pdf.text).replace(/ Page 1$/, '') === squash(chunks.md.text), { pdf: clip(chunks.pdf.text, 160), md: clip(chunks.md.text, 160) });
        t.check(`${item.id}: only the PDF has a page (page 1)`, chunks.pdf.pageStart === 1 && chunks.docx.pageStart == null && chunks.md.pageStart == null, { pdf: chunks.pdf.pageStart, docx: chunks.docx.pageStart, md: chunks.md.pageStart });
      }
      // Retrieval: every format's chunk is found for every question; the scores are close.
      const spreads = [];
      let missing = 0;
      for (const item of corpus.cmp[0].facts) {
        const found = await searchCollection(ctx, collection.id, item.question, 9);
        const scores = {};
        for (const format of ['docx', 'pdf', 'md']) {
          const hit = found.results.find((result) => result.metadata?.title === TITLE(rows[format].fx) && has(result.content, item.answer));
          if (!hit) missing++;
          else scores[format] = hit.score;
        }
        const values = Object.values(scores);
        if (values.length === 3) spreads.push(Math.max(...values) - Math.min(...values));
      }
      t.metric('comparison', { embedding: provider.name, missing, scoreSpreads: spreads.map((value) => Number(value.toFixed(4))) });
      if (semantic) {
        t.check('every fact is retrieved from every format in the first nine results (3 facts x 3 formats)', missing === 0, `${missing} missing`);
        t.check('the scores of the same fact in the three formats differ by at most 0.1', spreads.length === 3 && spreads.every((value) => value <= 0.1), spreads);
      } else t.skipCheck('the same fact is retrieved equally well from every format (hit and score spread)', `needs semantic embeddings: the embedding provider is ${provider.name} (hashed words); the metrics are recorded`, 'requires-real-provider');
    }
  },
  {
    id: 'rag-docs.answers',
    title: 'A few answers over the document collection: the model finds a planted fact and cites the right document and, for a PDF, the page (needs semantic embeddings and a chat model; 3 small runs)',
    needs: [],
    async run(t, ctx) {
      const main = await mainState(t, ctx);
      if (!main.semantic) t.requiresRealProvider(`the embedding provider is ${main.provider.name} (hashed words): an answer needs semantic retrieval; rerun without --embedding-module local-echo`);
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      if (ctx.offline) t.requiresRealProvider('the offline provider cannot read retrieved passages and answer questions');
      const agent = await ctx.createAgent('rag-docs-answer', { body: { knowledgeBases: [main.collection.vectorStoreName], systemPrompt: 'You answer only from the knowledge base. Always search it first. Give the answer in one sentence, then name the source document title exactly as listed and, when the passage has a page, the page number as "page N".' } });
      const picks = [['docx-headings', 'HEAD-3'], ['pdf-multipage-headers', 'MULTI-2'], ['pdf-single-column', 'PCOL-3']];
      for (const [id, factId] of picks) {
        const row = main.rows.get(id);
        const item = row.fx.facts.find((entry) => entry.id === factId);
        const started = await startRun(ctx.client, { agent: { name: agent.name }, input: `${item.question} Cite the source.` });
        const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 240_000 });
        t.addRun(started, usageOf(done.events));
        const answer = outputText(done.events, started.runId);
        t.check(`${id}: the run completes`, done.state === 'Completed', done.terminal?.message);
        t.check(`${id}: the answer holds the planted fact '${item.answer}'`, has(answer, item.answer), clip(answer, 240));
        t.check(`${id}: the answer cites the document '${TITLE(row.fx)}'`, answer.toLowerCase().includes(TITLE(row.fx).toLowerCase()) || answer.toLowerCase().includes(row.fx.id), clip(answer, 240));
        if (row.fx.format === 'pdf') t.check(`${id}: the answer names page ${item.page}`, new RegExp(`\\bpages?\\s*(?:\\d+\\s*(?:-|–|to|and)\\s*)?${item.page}\\b`, 'i').test(answer), clip(answer, 240));
      }
      t.addEvidence('agentId', agent.id);
    }
  },
  {
    id: 'rag-docs.other-formats',
    title: 'The other formats of the upload routes: a workbook (headings, header row, an empty worksheet keeps its number as the page, a hidden worksheet is skipped and a merged cell repeats its value), CSV, JSON, HTML and text with a byte-order mark keep their source text, a corrupt workbook and the formats that are not built in are refused',
    needs: [],
    async run(t, ctx) {
      const corpus = buildFormatCorpus();
      const main = await mainState(t, ctx);
      const collectionId = main.collection.id;
      const added = [];
      ctx.defer('delete the other-format documents of the document collection', async () => {
        for (const doc of await listDocuments(ctx, collectionId)) if (String(doc.title).startsWith('rag-docs fmt-')) await ctx.client.del(`/api/admin/rag/documents/${doc.id}`);
      }, { scenario: true });
      const parse = (fx) => ctx.client.request('POST', '/api/fileupload/parse', { form: fileForm(fx), timeoutMs: 120_000 });

      // 1. Parse fidelity of every format through the parse route.
      const texts = {};
      for (const key of ['workbook', 'hiddenWorkbook', 'csv', 'json', 'html', 'text']) {
        const fx = corpus[key];
        const response = await parse(fx);
        t.must(`${fx.id}: the parse route answers HTTP 200`, response.status === 200, `HTTP ${response.status} ${clip(messageOf(response), 200)}`);
        const text = String(response.json?.content ?? '').replace(/\r\n/g, '\n');
        texts[key] = text;
        t.check(`${fx.id}: file name and size come back and the text is not empty`, response.json.fileName === fx.fileName && response.json.sizeBytes === fx.bytes.length && text.length > 0, { sizeBytes: response.json.sizeBytes, expected: fx.bytes.length });
        let last = -1;
        let ordered = true;
        for (const snippet of fx.snippets) {
          const at = text.indexOf(snippet.replace(/\r\n/g, '\n'));
          t.check(`${fx.id}: the extracted text holds '${clip(snippet, 60)}'`, at >= 0, clip(text, 240));
          if (at >= 0 && at < last) ordered = false;
          if (at >= 0) last = at;
        }
        t.check(`${fx.id}: the snippets appear in the order of the source`, ordered, 'out of order');
        for (const absent of fx.absent) t.check(`${fx.id}: '${clip(absent, 20)}' is not in the extracted text`, !text.includes(absent), 'present');
      }

      // The workbook: one heading and one table per non-empty worksheet, the first row is the header.
      const book = texts.workbook;
      t.check('xlsx: each non-empty worksheet is a heading with its name (Inventory, Suppliers) and the empty one (Archive) gives nothing', /^#+\s*Inventory\s*$/m.test(book) && /^#+\s*Suppliers\s*$/m.test(book) && !/Archive/.test(book), clip(book, 400));
      t.check('xlsx: the first row is the table header and the data rows follow it in order (Item, Code, Quantity, then the kettle, the salt cellar, the blanket)', /Item[^\n]*Code[^\n]*Quantity/.test(book) && /Copper kettle[^\n]*KTL-7720-XB[^\n]*14/.test(book) && book.indexOf('Item') < book.indexOf('Copper kettle') && book.indexOf('Copper kettle') < book.indexOf('Salt cellar') && book.indexOf('Salt cellar') < book.indexOf('Wool blanket'), clip(book, 400));
      t.check('xlsx: the worksheets keep their order and the second table has its own header (Supplier, Contact)', book.indexOf('Inventory') < book.indexOf('Suppliers') && /Supplier[^\n]*Contact/.test(book) && /Harbour Tinsmiths[^\n]*SUP-3391-RQ/.test(book), clip(book, 400));
      const hidden = texts.hiddenWorkbook;
      t.check('xlsx-hidden: the hidden worksheet gives nothing (its name and its value are absent) and the visible one is read as a table', !/Scratch|HID-6612-ZX/.test(hidden) && /^#+\s*Roster\s*$/m.test(hidden), clip(hidden, 300));
      t.check('xlsx-hidden: the merged Team cell repeats its value on the second row, so each row keeps its label', /Harbour[^\n]*Rui Costa[^\n]*ROS-2202-QM/.test(hidden), clip(hidden, 300));
      t.check('html: the page stays markup (documented): tags, the style and the script are in the text', /<h1>/.test(texts.html) && /<style>/.test(texts.html) && /<script>/.test(texts.html), clip(texts.html, 240));
      t.check('json: the document stays as written, with its escaped line break (no re-formatting)', texts.json.trim() === corpus.json.text, clip(texts.json, 200));
      t.check('csv: the quoted comma and the doubled quotes are kept (no table conversion)', texts.csv.includes('"Ridge, North","Smith, Ana"') && texts.csv.includes('"Okafor ""Ben"""'), clip(texts.csv, 200));
      t.check('text with a byte-order mark: it is detected, not part of the text, and the non-ASCII characters are intact', !texts.text.startsWith('﻿') && texts.text.startsWith('Zürich'), clip(texts.text, 120));

      // 2. Ingest: stored with its format, chunked, the pages of the workbook are the worksheet numbers.
      const before = (await listDocuments(ctx, collectionId)).length;
      const titleOf = (fx) => `rag-docs fmt-${fx.id}`;
      for (const key of ['workbook', 'hiddenWorkbook', 'csv', 'json', 'html', 'text']) {
        const fx = corpus[key];
        const upload = await uploadDocument(ctx, collectionId, { fileName: fx.fileName, title: titleOf(fx), content: fx.bytes, contentType: fx.contentType, replace: true, fields: { Description: fx.description } });
        t.check(`${fx.id}: the upload is accepted`, [200, 201, 202].includes(upload.status), `HTTP ${upload.status} ${clip(upload.error, 200)}`);
      }
      const state = await waitIndexed(ctx, collectionId, { timeoutMs: 300_000 });
      const docOf = (fx) => state.docs.find((doc) => doc.title === titleOf(fx) && doc.status !== 'Deleting') ?? null;
      for (const key of ['workbook', 'hiddenWorkbook', 'csv', 'json', 'html', 'text']) {
        const doc = docOf(corpus[key]);
        if (doc) added.push(doc.id);
        t.check(`${corpus[key].id}: the document is Ready with its file name, content type and size`, doc?.status === 'Ready' && doc.fileName === corpus[key].fileName && doc.contentType === corpus[key].contentType && Number(doc.fileSizeBytes) === corpus[key].bytes.length && doc.chunkCount >= 1, doc ? { status: doc.status, error: doc.error, contentType: doc.contentType, size: doc.fileSizeBytes } : 'missing');
      }
      const book2 = docOf(corpus.workbook);
      if (book2?.status === 'Ready') {
        const chunks = await readChunks(ctx, book2);
        const holding = (token) => chunks.find((chunk) => chunk.text.includes(token));
        const kettle = holding('KTL-7720-XB');
        const supplier = holding('SUP-3391-RQ');
        t.check('xlsx: a heading starts a new chunk, so the two worksheets are in different chunks', Boolean(kettle) && Boolean(supplier) && kettle.index !== supplier.index, { kettle: kettle?.index, supplier: supplier?.index });
        t.check('xlsx: the page of the first worksheet is 1', kettle?.pageStart === 1 && kettle?.pageEnd === 1, { pageStart: kettle?.pageStart, pageEnd: kettle?.pageEnd });
        t.check('xlsx: the page of the third worksheet is 3 (the empty second worksheet keeps its number, documented)', supplier?.pageStart === 3 && supplier?.pageEnd === 3, { pageStart: supplier?.pageStart, pageEnd: supplier?.pageEnd });
        t.check('xlsx: the section path of each chunk is its worksheet name', kettle?.sectionPath === 'Inventory' && supplier?.sectionPath === 'Suppliers', { kettle: kettle?.sectionPath, supplier: supplier?.sectionPath });
        const found = await searchCollection(ctx, collectionId, 'Harbour Tinsmiths SUP-3391-RQ', 5);
        t.check('xlsx: a search for the planted row finds its chunk with the worksheet as the page', found.results.some((result) => /SUP-3391-RQ/.test(result.content) && Number(result.metadata?.pageStart) === 3), found.results.map((result) => [result.metadata?.title, result.metadata?.pageStart]));
      }
      const hiddenDoc = docOf(corpus.hiddenWorkbook);
      if (hiddenDoc?.status === 'Ready') {
        const chunks = await readChunks(ctx, hiddenDoc);
        const roster = chunks.find((chunk) => chunk.text.includes('ROS-2201-PL'));
        t.check('xlsx-hidden: the page of the Roster worksheet is 2 (the hidden worksheet keeps its number) and no chunk holds the hidden value', roster?.pageStart === 2 && roster?.pageEnd === 2 && chunks.every((chunk) => !chunk.text.includes('HID-6612-ZX')), { pageStart: roster?.pageStart, pageEnd: roster?.pageEnd });
      }
      for (const [key, token] of [['html', 'HTM-8843-LK'], ['text', 'TXT-2290-VB'], ['csv', 'CSV-4417-HT'], ['json', 'JSN-5512-TP']]) {
        const doc = docOf(corpus[key]);
        if (doc?.status !== 'Ready') continue;
        const chunks = await readChunks(ctx, doc);
        t.check(`${corpus[key].id}: the planted token ${token} is whole in a chunk and a format without pages has no page`, chunks.some((chunk) => chunk.text.includes(token)) && chunks.every((chunk) => chunk.pageStart == null), chunks.map((chunk) => clip(chunk.text, 60)));
        if (key === 'text') t.check('text with a byte-order mark: no chunk starts with the mark', chunks.every((chunk) => !chunk.text.startsWith('﻿')), chunks.map((chunk) => chunk.text.charCodeAt(0)));
      }

      // 3. Refusals: a corrupt workbook is a malformed document, a format that is not built in is a plain 400.
      for (const key of ['brokenWorkbook', 'notAWorkbook']) {
        const fx = corpus[key];
        const parsed = await parse(fx);
        t.check(`${fx.id}: the parse route is HTTP 400 with code document_malformed and no internal detail`, parsed.status === 400 && parsed.json?.code === 'document_malformed' && !leaks(parsed.text), `HTTP ${parsed.status} ${clip(parsed.text, 200)}`);
        const upload = await uploadDocument(ctx, collectionId, { fileName: fx.fileName, title: titleOf(fx), content: fx.bytes, contentType: fx.contentType });
        t.check(`${fx.id}: the upload is HTTP 400 with code document_malformed too`, upload.status === 400 && upload.response.json?.code === 'document_malformed' && !leaks(upload.response.text), `HTTP ${upload.status} ${clip(upload.response.text, 200)}`);
      }
      for (const fx of corpus.unsupported) {
        const upload = await uploadDocument(ctx, collectionId, { fileName: fx.fileName, title: titleOf(fx), content: fx.bytes, contentType: fx.contentType });
        t.check(`${fx.id}: a format that is not built in is refused with HTTP 400 and a message without internal detail`, upload.status === 400 && (upload.error ?? '').length > 0 && !leaks(upload.response.text), `HTTP ${upload.status} ${clip(upload.response.text, 200)}`);
      }
      const after = await listDocuments(ctx, collectionId);
      t.check('the refused files left no document behind', after.length === before + added.length, after.map((doc) => `${doc.title}:${doc.status}`));
    }
  }
];
