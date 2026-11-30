// The document fixtures of the rag-docs suite: deterministic bytes, a sound manifest, valid package structure, and the public description
// (docs/operations/rag-parsing-fixtures.md) naming every fixture. No host, no network.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { allFixtures, buildCorpus, validateDocCorpus } from '../real-tests/lib/doc-corpus.mjs';
import { crc32, filler, sha256, winAnsi, zipEntriesOf, zipNames } from '../real-tests/lib/doc-fixtures.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');

test('the same call gives the same bytes (no timestamp, no random value)', () => {
  const first = allFixtures(buildCorpus()).map((fx) => [fx.id, sha256(fx.bytes)]);
  const second = allFixtures(buildCorpus()).map((fx) => [fx.id, sha256(fx.bytes)]);
  assert.deepEqual(first, second);
});

test('the manifest is sound: unique ids, file names, facts, answers and questions, short descriptions', () => {
  assert.deepEqual(validateDocCorpus(), []);
});

test('the corpus holds both formats, the refusals and a long file of 30+ pages of text', () => {
  const corpus = buildCorpus();
  const all = allFixtures(corpus);
  assert.ok(all.some((fx) => fx.format === 'docx') && all.some((fx) => fx.format === 'pdf'));
  assert.ok(corpus.main.filter((fx) => fx.refusal).length >= 3);
  assert.ok(corpus.main.find((fx) => fx.id === 'docx-long').sourceText.length > 80_000);
  assert.equal(corpus.main.find((fx) => fx.id === 'pdf-long').pagesCount, 34);
  assert.equal(corpus.cmp.length, 3);
});

test('a docx is a ZIP package with the parts a Word reader needs, and the body text is in document.xml', () => {
  const fx = buildCorpus().main.find((entry) => entry.id === 'docx-header-footer-notes');
  assert.deepEqual(zipNames(fx.bytes).sort(), ['[Content_Types].xml', '_rels/.rels', 'word/_rels/document.xml.rels', 'word/comments.xml', 'word/document.xml', 'word/footer1.xml', 'word/footnotes.xml', 'word/header1.xml', 'word/numbering.xml', 'word/styles.xml'].sort());
  const document = zipEntriesOf(fx.bytes).find((entry) => entry.name === 'word/document.xml').data.toString('utf8');
  assert.match(document, /Orchard Archive Retention Rules/);
  assert.ok(!document.includes('HEADER-MARK'));
  assert.ok(!document.includes('COMMENT-MARK'), 'the comment text lives in comments.xml');
  assert.match(document, /<w:commentReference w:id="0"\/>/);
  const comments = zipEntriesOf(fx.bytes).find((entry) => entry.name === 'word/comments.xml').data.toString('utf8');
  assert.match(comments, /w:author="Ana Lima"[^>]*>.*COMMENT-MARK-SIGMA-4410/);
});

test('the compressed packages are really compressed and the zip bomb has a ratio above 200:1', () => {
  const bomb = buildCorpus().main.find((entry) => entry.id === 'docx-zip-bomb');
  const entry = zipEntriesOf(bomb.bytes).find((item) => item.name === 'word/media/filler.bin');
  assert.equal(entry.data.length, 2 * 1024 * 1024);
  assert.ok(bomb.bytes.length * 200 < entry.data.length * 1.2);
});

test('a pdf has a header, one page object per page, a cross-reference table and an end marker; the encrypted one declares /Encrypt', () => {
  const corpus = buildCorpus();
  const multi = corpus.main.find((entry) => entry.id === 'pdf-multipage-headers').bytes.toString('latin1');
  assert.ok(multi.startsWith('%PDF-1.4'));
  assert.equal((multi.match(/\/Type \/Page /g) ?? []).length, 12);
  assert.match(multi, /\nxref\n0 \d+\n/);
  assert.ok(multi.trimEnd().endsWith('%%EOF'));
  const encrypted = corpus.main.find((entry) => entry.id === 'pdf-encrypted').bytes.toString('latin1');
  assert.match(encrypted, /\/Encrypt \d+ 0 R/);
  assert.ok(!encrypted.includes('VAULT-5521'), 'the text must be encrypted');
  const scanned = corpus.main.find((entry) => entry.id === 'pdf-scanned').bytes.toString('latin1');
  assert.ok(!/ Tj /.test(scanned) && /\/Subtype \/Image/.test(scanned), 'an image-only page has no text operator');
});

test('helpers: crc32 of a known string, WinAnsi codes, a character outside WinAnsi is refused, filler is seeded', () => {
  assert.equal(crc32(Buffer.from('123456789')), 0xcbf43926);
  assert.deepEqual([...winAnsi('é€')], [0xe9, 0x80]);
  assert.throws(() => winAnsi('≥'));
  assert.deepEqual(filler(1, 3), filler(1, 3));
  assert.notDeepEqual(filler(1, 3), filler(2, 3));
});

test('the public fixture description names every fixture and every scenario of the suite', () => {
  const doc = readFileSync(join(root, 'docs', 'operations', 'rag-parsing-fixtures.md'), 'utf8');
  for (const fx of allFixtures(buildCorpus())) assert.ok(doc.includes(`\`${fx.id}\``), `${fx.id} is not described in docs/operations/rag-parsing-fixtures.md`);
  const source = readFileSync(join(root, 'scripts', 'real-tests', 'scenarios', 'rag-docs.mjs'), 'utf8');
  for (const id of source.matchAll(/id: '(rag-docs\.[a-z-]+)'/g)) assert.ok(doc.includes(`\`${id[1]}\``), `${id[1]} is not described`);
});

// ---- the other formats (lib/format-corpus.mjs, rag-docs.other-formats) -----------------------------------------------------------------

import { WORKBOOK_SHEETS, buildFormatCorpus, validateFormatCorpus } from '../real-tests/lib/format-corpus.mjs';
import { xlsx } from '../real-tests/lib/doc-fixtures.mjs';

test('the format corpus is sound and deterministic', () => {
  assert.deepEqual(validateFormatCorpus(), []);
  const first = buildFormatCorpus();
  const second = buildFormatCorpus();
  for (const key of ['workbook', 'hiddenWorkbook', 'csv', 'json', 'html', 'text', 'brokenWorkbook', 'notAWorkbook']) assert.equal(sha256(first[key].bytes), sha256(second[key].bytes), key);
  assert.equal(first.unsupported.length, 2);
});

test('an xlsx is a ZIP package with a workbook, one part per worksheet (an empty one included), shared strings and styles', () => {
  const bytes = buildFormatCorpus().workbook.bytes;
  assert.deepEqual(zipNames(bytes).sort(), ['[Content_Types].xml', '_rels/.rels', 'xl/_rels/workbook.xml.rels', 'xl/sharedStrings.xml', 'xl/styles.xml', 'xl/workbook.xml', 'xl/worksheets/sheet1.xml', 'xl/worksheets/sheet2.xml', 'xl/worksheets/sheet3.xml'].sort());
  const part = (name) => zipEntriesOf(bytes).find((entry) => entry.name === name).data.toString('utf8');
  assert.match(part('xl/workbook.xml'), /<sheet name="Inventory" sheetId="1"[^>]*\/><sheet name="Archive" sheetId="2"[^>]*\/><sheet name="Suppliers" sheetId="3"/);
  assert.match(part('xl/worksheets/sheet2.xml'), /<sheetData\/>/, 'the empty worksheet has no rows');
  assert.match(part('xl/worksheets/sheet1.xml'), /<c r="C2"><v>14<\/v><\/c>/, 'a number is a plain value');
  const strings = part('xl/sharedStrings.xml');
  for (const text of ['Item', 'KTL-7720-XB', 'SUP-3391-RQ']) assert.ok(strings.includes(text), text);
  assert.equal(WORKBOOK_SHEETS.length, 3);
});

test('a worksheet can be hidden and a range merged, and a null cell writes nothing', () => {
  const corpus = buildFormatCorpus();
  const entries = zipEntriesOf(corpus.hiddenWorkbook.bytes);
  const part = (name) => entries.find((entry) => entry.name === name).data.toString('utf8');
  assert.match(part('xl/workbook.xml'), /<sheet name="Scratch" sheetId="1" state="hidden" r:id="rIdSheet1"\/><sheet name="Roster" sheetId="2" r:id="rIdSheet2"\/>/);
  assert.match(part('xl/worksheets/sheet2.xml'), /<mergeCells count="1"><mergeCell ref="A2:A3"\/><\/mergeCells>/);
  assert.ok(!part('xl/worksheets/sheet2.xml').includes('r="A3"'), 'the blank cell of the merged range is not written');
  assert.ok(part('xl/worksheets/sheet2.xml').includes('r="B3"'));
});

test('a string cell is escaped and repeated strings share one entry', () => {
  const bytes = xlsx({ sheets: [{ name: 'A&B', rows: [['x < y', 'x < y', 3]] }] });
  const entries = zipEntriesOf(bytes);
  assert.match(entries.find((entry) => entry.name === 'xl/workbook.xml').data.toString('utf8'), /name="A&amp;B"/);
  const strings = entries.find((entry) => entry.name === 'xl/sharedStrings.xml').data.toString('utf8');
  assert.equal((strings.match(/<si>/g) ?? []).length, 1);
  assert.ok(strings.includes('x &lt; y'));
});

test('the byte-order mark fixture starts with the mark and the broken workbook is cut short', () => {
  const corpus = buildFormatCorpus();
  assert.deepEqual([...corpus.text.bytes.subarray(0, 3)], [0xef, 0xbb, 0xbf]);
  assert.ok(corpus.brokenWorkbook.bytes.length === 400 && corpus.brokenWorkbook.bytes.length < corpus.workbook.bytes.length);
});
