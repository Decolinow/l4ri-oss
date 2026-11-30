// The document fixtures of the `rag-docs` suite: DOCX and PDF files of different formats, each with planted, unique, checkable facts and the
// manifest of what it exercises and what a correct parse and chunking gives. Pure data and generators (no network): `buildCorpus()` returns the
// fixtures with their bytes; the same call always gives the same bytes. Described for people in docs/operations/rag-parsing-fixtures.md and
// unit-tested in scripts/tests/real-tests-doc-fixtures.test.mjs.
//
// A fixture is { id, fileName, format, contentType, bytes, description, exercises, facts, expect, refusal }:
//   description  the short string registered on the uploaded document (the document description field);
//   facts        [{ id, text, question, answer, section, page }] planted sentences; `answer` is the unique token that proves a chunk holds the fact,
//                `section` the expected section path of its chunk (null when the format has none), `page` the expected PDF page (or null);
//                `retrievable: false` marks a fact the product is documented not to extract (none at present: the footnote fact was one until notes were read);
//   expect       { snippets (ordered substrings of the extracted text), absent, headings, table, chunks: { min, max, atomic } , notes };
//   refusal      { status, code } for a file the product must refuse (no `bytes` are indexed), or null.
import { commented, docx, footnoteRef, filler, seeded, heading, link, oleEncryptedStub, para, pdf, run, scanPixels, table, wrapText, zip, zipBombDocx } from './doc-fixtures.mjs';

const DOCX = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document';
const PDF = 'application/pdf';

const fact = (id, text, question, answer, section = null, page = null, extra = {}) => ({ id, text, question, answer, section, page, ...extra });

// ---- DOCX -----------------------------------------------------------------------------------------------------

function docxPlain() {
  const facts = [
    fact('PLAIN-1', 'The label batch code printed on every jar of the spring harvest is BEE-3170-QZ.', 'What is the label batch code printed on the jars of the spring harvest?', 'BEE-3170-QZ'),
    fact('PLAIN-2', 'The extraction room closes for cleaning on the third Thursday of each month, and the cleaning crew leader is Ingrid Valtonen.', 'Who is the cleaning crew leader of the extraction room?', 'Ingrid Valtonen')
  ];
  const paragraphs = Array.from({ length: 10 }, (_, i) => {
    const sentences = filler(100 + i, 6);
    if (i === 2) sentences.splice(3, 0, facts[0].text);
    if (i === 7) sentences.splice(2, 0, facts[1].text);
    return sentences.join(' ');
  });
  return {
    id: 'docx-plain', fileName: 'rag-docs-plain.docx', format: 'docx', contentType: DOCX,
    bytes: docx({ body: paragraphs.map((text) => para(text)).join('') }),
    description: 'Word file of ten plain paragraphs without headings (beekeeping cooperative notes); two planted facts.',
    exercises: ['plain paragraphs: consecutive paragraphs read as one block', 'no sectionPath', 'budget splitting at word boundaries of a long block', 'chunking policy comparison (preview and re-ingest)'],
    facts, paragraphs,
    expect: { snippets: [facts[0].text, facts[1].text], absent: [], headings: [], table: null, chunks: { min: 3, max: 8, atomic: null } }
  };
}

function docxHeadings() {
  const f = [
    fact('HEAD-1', 'Arriving vessels call the pilot station on channel 74 and quote the arrival code PX-8841 before entering the outer fairway.', 'Which arrival code must a vessel quote when it calls the pilot station on channel 74?', 'PX-8841', 'Harbour Pilot Handbook > Arrival procedures > Radio contact'),
    fact('HEAD-2', 'Vessels longer than 180 metres wait at berth K-19, the only anchorage with a depth of 17.5 metres.', 'Which berth is the only anchorage deep enough for vessels longer than 180 metres?', 'K-19', 'Harbour Pilot Handbook > Arrival procedures > Anchorage rules'),
    fact('HEAD-3', 'The tug Marta Lind is assigned to every departure after sunset.', 'Which tug is assigned to every departure after sunset?', 'Marta Lind', 'Harbour Pilot Handbook > Departure procedures > Tug assignment'),
    fact('HEAD-4', 'In an emergency call the harbour master duty line on 555-0142 and ask for the officer on call.', 'Which number is the harbour master duty line for an emergency?', '555-0142', 'Harbour Pilot Handbook > Emergency contacts')
  ];
  const body = [
    heading(1, 'Harbour Pilot Handbook'), para(filler(201, 2).join(' ')),
    heading(2, 'Arrival procedures'), para(filler(202, 2).join(' ')),
    heading(3, 'Radio contact'), para(`${filler(203, 1)[0]} ${f[0].text}`),
    heading(3, 'Anchorage rules'), para(`${f[1].text} ${filler(204, 1)[0]}`),
    heading(2, 'Departure procedures'), para(filler(205, 2).join(' ')),
    heading(3, 'Tug assignment'), para(`${filler(206, 1)[0]} ${f[2].text}`),
    heading(2, 'Emergency contacts'), para(`${f[3].text} ${filler(207, 1)[0]}`)
  ].join('');
  return {
    id: 'docx-headings', fileName: 'rag-docs-headings.docx', format: 'docx', contentType: DOCX,
    bytes: docx({ body }),
    description: 'Word handbook with a Heading 1 to Heading 3 hierarchy (harbour pilot procedures); four planted facts, one per leaf section.',
    exercises: ['Heading 1-3 styles become # lines', 'sectionPath is the heading stack (A > B > C)', 'a new heading starts a new chunk'],
    facts: f,
    expect: {
      snippets: ['# Harbour Pilot Handbook', '## Arrival procedures', '### Radio contact', f[0].text, '### Anchorage rules', f[1].text, '## Departure procedures', '### Tug assignment', f[2].text, '## Emergency contacts', f[3].text],
      absent: [], headings: [[1, 'Harbour Pilot Handbook'], [2, 'Arrival procedures'], [3, 'Radio contact'], [3, 'Anchorage rules'], [2, 'Departure procedures'], [3, 'Tug assignment'], [2, 'Emergency contacts']],
      table: null, chunks: { min: 5, max: 12, atomic: null }
    }
  };
}

function docxLists() {
  const f = [
    fact('LIST-1', 'Keep the fume hood sash below the 45 cm mark (checklist code LS-6620).', 'Which checklist code covers the fume hood sash height?', 'LS-6620', 'Laboratory Safety Checklist'),
    fact('LIST-2', 'Log the purge in the red binder, entry code RB-3098.', 'Which entry code is used when the purge is logged in the red binder?', 'RB-3098', 'Laboratory Safety Checklist')
  ];
  const bullets = [['Wear splash goggles at all times', 0], ['Goggles must carry the mark ANSI-Z87', 1], [f[0].text, 0], ['Store solvents in the grey cabinet', 0], ['Label every bottle with the date', 1], ['Never leave a heating plate unattended', 1]];
  const steps = [['Close the main valve', 0], ['Purge the line for ninety seconds', 0], ['Check the pressure gauge reads zero', 1], [f[1].text, 0]];
  const body = [
    heading(1, 'Laboratory Safety Checklist'), para('Read this checklist before every session in the laboratory.'),
    ...bullets.map(([text, level]) => para(text, { style: 'ListParagraph', num: { id: 1, level } })),
    para('The purge procedure below must be followed in order.'),
    ...steps.map(([text, level]) => para(text, { style: 'ListParagraph', num: { id: 2, level } })),
    para('Questions about this checklist go to the safety officer.')
  ].join('');
  return {
    id: 'docx-lists', fileName: 'rag-docs-lists.docx', format: 'docx', contentType: DOCX,
    bytes: docx({ body }),
    description: 'Word checklist with a nested bulleted list and a numbered list (laboratory safety); two planted facts, one in each list.',
    exercises: ['a bulleted list is read as "- " lines and a numbered list as "1." lines', 'nesting levels are indented (two spaces per level) and a nested numbered list restarts at 1', 'a list stays one atomic chunk'],
    facts: f,
    expect: {
      snippets: ['# Laboratory Safety Checklist', '- Wear splash goggles at all times', '  - Goggles must carry the mark ANSI-Z87', `- ${f[0].text}`, 'The purge procedure below must be followed in order.', '1. Close the main valve', '2. Purge the line for ninety seconds', '  1. Check the pressure gauge reads zero', `3. ${f[1].text}`, 'Questions about this checklist go to the safety officer.'],
      absent: ['- Close the main valve', '- Purge the line'], headings: [[1, 'Laboratory Safety Checklist']],
      table: null, chunks: { min: 1, max: 8, atomic: 'list' }, listItems: bullets.length + steps.length
    }
  };
}

function docxTable() {
  const rows = [
    ['Recife', '1,204.10', '2,985.30', '5,129.00', '9,318.40'],
    ['Manaus', '988.00', '1,120.45', '1,376.20', '3,484.65'],
    ['Curitiba', '2,310.60', '3,442.75', '2,870.15', '8,623.50'],
    ['Belém | Norte', '540.25', '615.90', '702.30', '1,858.45'],
    ['Porto Alegre', '1,775.00', '1,902.40', '2,064.80', '5,742.20']
  ];
  const f = [
    fact('TABLE-1', 'Recife | 1,204.10 | 2,985.30 | 5,129.00 | 9,318.40', 'What was the total revenue of the Recife region in the 2025 sales table?', '9,318.40', 'Regional Sales Report 2025'),
    fact('TABLE-2', 'Curitiba | 2,310.60 | 3,442.75 | 2,870.15 | 8,623.50', 'What was the second quarter revenue of the Curitiba region in the 2025 sales table?', '3,442.75', 'Regional Sales Report 2025')
  ];
  const body = [
    heading(1, 'Regional Sales Report 2025'), para('Revenue per region and quarter, in euros, as closed by the finance office.'),
    table([
      [{ text: 'Region', vMerge: 'start' }, { text: 'Revenue by quarter (EUR)', span: 3 }, { text: 'Total', vMerge: 'start' }],
      [{ text: '', vMerge: 'cont' }, 'Q1', 'Q2', 'Q3', { text: '', vMerge: 'cont' }],
      ...rows
    ]),
    para('Figures are final and rounded to cents.')
  ].join('');
  return {
    id: 'docx-table', fileName: 'rag-docs-table.docx', format: 'docx', contentType: DOCX,
    bytes: docx({ body }),
    description: 'Word report with a table whose header looks merged (a spanned cell, vertically merged cells) and numeric cells with separators (regional sales); two planted rows.',
    exercises: ['table rows and numeric cells are kept', 'a spanned cell is padded and a vertically merged cell repeats its value, so every row has the same columns', 'a cell with a pipe is escaped', 'the table is one atomic chunk with its section path'],
    facts: f,
    expect: {
      snippets: ['# Regional Sales Report 2025', 'Revenue by quarter (EUR)', '| Recife | 1,204.10 | 2,985.30 | 5,129.00 | 9,318.40 |', '| Curitiba | 2,310.60 | 3,442.75 | 2,870.15 | 8,623.50 |', 'Figures are final and rounded to cents.'],
      absent: [], headings: [[1, 'Regional Sales Report 2025']],
      // The first row is the table header; the second Word row is the first data row, with the vertically merged cells repeated.
      table: { rows: [['Region', 'Q1', 'Q2', 'Q3', 'Total'], ...rows.map((row) => row.map((cell) => cell.replace('|', '\\|')))], headerCells: ['Region', 'Revenue by quarter (EUR)', '', '', 'Total'] }, chunks: { min: 1, max: 6, atomic: 'table' }
    }
  };
}


function docxTableLong() {
  const random = seeded(777);
  const money = () => (1000 + Math.floor(random() * 90000)).toLocaleString('en-US') + '.' + String(Math.floor(random() * 100)).padStart(2, '0');
  const rows = Array.from({ length: 120 }, (_, i) => [`ZN-${String(i + 1).padStart(3, '0')}`, money(), money(), money(), money()]);
  rows[46] = ['ZN-047', '12,001.10', '13,002.20', '14,003.30', '73,918.55'];
  rows[102] = ['ZN-103', '21,111.11', '22,222.22', '23,333.33', '86,431.07'];
  const f = [
    fact('TLONG-1', 'ZN-047 | 12,001.10 | 13,002.20 | 14,003.30 | 73,918.55', 'What was the total of zone ZN-047 in the zone revenue ledger?', '73,918.55', 'Zone Revenue Ledger'),
    fact('TLONG-2', 'ZN-103 | 21,111.11 | 22,222.22 | 23,333.33 | 86,431.07', 'What was the total of zone ZN-103 in the zone revenue ledger?', '86,431.07', 'Zone Revenue Ledger')
  ];
  const body = [heading(1, 'Zone Revenue Ledger'), para('One row per sales zone: three quarters and the total, in euros.'), table([['Zone', 'Q1', 'Q2', 'Q3', 'Total'], ...rows])].join('');
  return {
    id: 'docx-table-long', fileName: 'rag-docs-table-long.docx', format: 'docx', contentType: DOCX,
    bytes: docx({ body }),
    description: 'Word ledger with one table of 120 rows (zone revenue); two planted rows. A table larger than one chunk.',
    exercises: ['a table longer than the chunk budget: rows should stay whole when it is split', 'row order is kept across chunks'],
    facts: f,
    expect: { snippets: ['# Zone Revenue Ledger', '| ZN-047 | 12,001.10 | 13,002.20 | 14,003.30 | 73,918.55 |'], absent: [], headings: [[1, 'Zone Revenue Ledger']], table: { rows, headerCells: ['Zone', 'Q1', 'Q2', 'Q3', 'Total'] }, chunks: { min: 3, max: 8, atomic: 'table' } }
  };
}

function docxLinksStyles() {
  const f = [
    fact('LINK-1', 'The telescope booking pin is 5927-LUNA.', 'What is the telescope booking pin of the observatory?', '5927-LUNA', 'Observatory Visitor Guide'),
    fact('LINK-2', 'Reserve a night through the [observatory booking portal](https://bookings.example.org/obs-7741).', 'What is the address of the observatory booking portal?', 'obs-7741', 'Observatory Visitor Guide')
  ];
  const body = [
    heading(1, 'Observatory Visitor Guide'),
    para(run('Bring warm clothes and ') + run('mind the step', { italic: true }) + run(' at the dome door. ') + run('The telescope booking pin is ') + run('5927-LUNA', { bold: true }) + run('.', {})),
    para(run('Reserve a night through the ') + link('rIdLink1', 'observatory booking portal') + run('. The rules are published in the ') + link('rIdLink2', 'visitor charter') + run(' and apply to every group.')),
    para(run('Underlined notes are ', {}) + run('only a reminder', { underline: true }) + run(', bold notes are ') + run('mandatory', { bold: true, italic: true }) + run('.'))
  ].join('');
  return {
    id: 'docx-links-styles', fileName: 'rag-docs-links-styles.docx', format: 'docx', contentType: DOCX,
    bytes: docx({ body, links: [{ id: 'rIdLink1', url: 'https://bookings.example.org/obs-7741' }, { id: 'rIdLink2', url: 'https://charter.example.org/visitors-2210' }] }),
    description: 'Word guide with two hyperlinks and bold, italic and underlined runs (observatory visitors); two planted facts, one in a bold run and one behind a link.',
    exercises: ['a hyperlink is read as [text](url)', 'bold, italic and underline leave the words intact and add no markers', 'runs of one paragraph are joined without a gap'],
    facts: f,
    expect: {
      snippets: ['# Observatory Visitor Guide', 'Bring warm clothes and mind the step at the dome door. The telescope booking pin is 5927-LUNA.', '[observatory booking portal](https://bookings.example.org/obs-7741)', '[visitor charter](https://charter.example.org/visitors-2210)', 'Underlined notes are only a reminder, bold notes are mandatory.'],
      absent: ['**', '<w:'], headings: [[1, 'Observatory Visitor Guide']], table: null, chunks: { min: 1, max: 3, atomic: null }
    }
  };
}

function docxHeaderFooterNotes() {
  const f = [
    fact('NOTE-1', 'Scanned deeds are kept for 40 years in the cold vault of the Orchard Archive, shelf code OA-5528.', 'In which shelf code are scanned deeds kept in the cold vault of the Orchard Archive?', 'OA-5528', 'Orchard Archive Retention Rules'),
    fact('NOTE-2', 'Source: internal memo 14/2019, retention code ZK-7710.', 'Which retention code does the footnote of the retention rules cite?', 'ZK-7710', 'Footnotes')
  ];
  const body = [
    heading(1, 'Orchard Archive Retention Rules'),
    para(run(`${filler(301, 1)[0]} `) + run(f[0].text) + footnoteRef(2) + run(` ${filler(302, 1)[0]} `) + commented(0, 'Reviewed by legal.')),
    para(filler(303, 2).join(' '))
  ].join('');
  return {
    id: 'docx-header-footer-notes', fileName: 'rag-docs-header-footer-notes.docx', format: 'docx', contentType: DOCX,
    bytes: docx({ body, header: 'HEADER-MARK-ALPHA-90210 Orchard Archive internal', footer: 'FOOTER-MARK-OMEGA-31337 page footer', footnotes: [{ id: 2, text: `FOOTNOTE-MARK-DELTA-5150 ${f[1].text}` }], comments: [{ id: 0, author: 'Ana Lima', text: 'COMMENT-MARK-SIGMA-4410 check with legal' }] }),
    description: 'Word file with a page header, a page footer, a footnote and a review comment (retention rules); one planted fact in the body and one only in the footnote.',
    exercises: ['the footnote is read: a [^1] marker in the body and a Footnotes section after it, so its fact is retrievable with the section path Footnotes', 'the header and the footer are read once, under a Headers and footers section', 'a review comment is not read by default (DocxParseOptions.IncludeComments is off)', 'the body chunk keeps its own section path'],
    facts: f,
    expect: {
      snippets: ['# Orchard Archive Retention Rules', `${f[0].text}[^1]`, '# Footnotes', `[^1]: FOOTNOTE-MARK-DELTA-5150 ${f[1].text}`, '# Headers and footers', '[Header] HEADER-MARK-ALPHA-90210 Orchard Archive internal', '[Footer] FOOTER-MARK-OMEGA-31337 page footer'],
      absent: ['COMMENT-MARK-SIGMA-4410', '[^c1]', '# Comments'], headings: [[1, 'Orchard Archive Retention Rules'], [1, 'Footnotes'], [1, 'Headers and footers']], table: null, chunks: { min: 3, max: 6, atomic: null }
    }
  };
}

function docxUnicode() {
  const f = [
    fact('UNI-D1', 'A válvula de segurança é calibrada às 6h30 com tolerância de ±0,5 °C; o código de calibração é VÁLV-ÇÃO-2048.', 'Qual é o código de calibração da válvula de segurança?', 'VÁLV-ÇÃO-2048', 'Manual de Operação da Estação Ibirapuera > Seção 1 — Operação diária'),
    fact('UNI-D2', 'Aviso 😀 sobre o acesso: o código de acesso ao cofre é AÇAÍ-7316.', 'Qual é o código de acesso ao cofre citado no aviso?', 'AÇAÍ-7316', 'Manual de Operação da Estação Ibirapuera > Seção 2 — Custos e símbolos')
  ];
  const symbols = 'O custo mensal é de R$ 12.450,90 (≈ €2.080), o selo © 2025 aparece no rodapé e a temperatura limite é ≥ 38 °C → alarme. Teste de aspas: “ação, coração, não, pão, inglês, açaí” — fim.';
  const body = [
    heading(1, 'Manual de Operação da Estação Ibirapuera'),
    heading(2, 'Seção 1 — Operação diária'), para(f[0].text),
    heading(2, 'Seção 2 — Custos e símbolos'), para(symbols), para(f[1].text)
  ].join('');
  return {
    id: 'docx-unicode', fileName: 'rag-docs-unicode.docx', format: 'docx', contentType: DOCX,
    bytes: docx({ body }),
    description: 'Manual em português do Brasil com acentos, símbolos e um emoji (estação Ibirapuera); dois fatos plantados.',
    exercises: ['pt-BR accents and symbols survive byte for byte (NFC)', 'a character outside the BMP (emoji) is not split', 'accented headings keep their characters in the section path'],
    facts: f, symbols,
    expect: {
      snippets: ['# Manual de Operação da Estação Ibirapuera', '## Seção 1 — Operação diária', f[0].text, '## Seção 2 — Custos e símbolos', symbols, f[1].text],
      absent: ['�', 'Ã§', 'Ã£'], headings: [[1, 'Manual de Operação da Estação Ibirapuera'], [2, 'Seção 1 — Operação diária'], [2, 'Seção 2 — Custos e símbolos']], table: null, chunks: { min: 2, max: 6, atomic: null }
    }
  };
}

const TOPICS = ['Harbour lights', 'Tide records', 'Cold storage', 'Ferry crews', 'Signal flags', 'Dry dock', 'Fuel handling', 'Rope work', 'Weather logs', 'Night rounds', 'Lamp rooms', 'Spare parts', 'Pier repairs', 'Cargo tags', 'Rescue boats', 'Radio checks', 'Chart updates', 'Paint schedule', 'Crane service', 'Pilot training', 'Gate control', 'Customs files', 'Visitor passes', 'Storm drills', 'Water supply', 'Waste sorting', 'Winter closure', 'Insurance files', 'Archive moves', 'Safety audits', 'Staff rosters', 'Tool store', 'Fire watch', 'Season review'];

export const LONG_CHAPTERS = TOPICS.length;
const LONG_FACTS = [
  { chapter: 3, fact: ['LONG-1', 'The reference benchmark of the tide gauge is BM-2041, set in the granite step of the old customs house.', 'Which benchmark is the reference of the tide gauge?', 'BM-2041'] },
  { chapter: 12, fact: ['LONG-2', 'The emergency generator test uses fuel reserve tank number T-88 and must finish within 14 minutes.', 'Which fuel reserve tank does the emergency generator test use?', 'T-88'] },
  { chapter: 29, fact: ['LONG-3', 'The archive migration was approved under ticket ARCH-6639 by Tomasz Wieland.', 'Under which ticket was the archive migration approved?', 'ARCH-6639'] }
];

function docxLong() {
  const chapters = TOPICS.map((topic, i) => {
    const number = i + 1;
    const paragraphs = Array.from({ length: 4 }, (_, p) => filler(1000 + number * 10 + p, 6).join(' '));
    const planted = LONG_FACTS.find((entry) => entry.chapter === number);
    if (planted) paragraphs[1] = `${filler(2000 + number, 2).join(' ')} ${planted.fact[1]} ${filler(3000 + number, 2).join(' ')}`;
    return { title: `Chapter ${number}: ${topic}`, paragraphs };
  });
  const f = LONG_FACTS.map(({ chapter, fact: [id, text, question, answer] }) => fact(id, text, question, answer, `Annual Operations Compendium > ${chapters[chapter - 1].title}`));
  const body = [heading(1, 'Annual Operations Compendium'), ...chapters.flatMap((chapter) => [heading(2, chapter.title), ...chapter.paragraphs.map((text) => para(text))])].join('');
  const sourceText = ['Annual Operations Compendium', ...chapters.flatMap((chapter) => [chapter.title, ...chapter.paragraphs])].join('\n');
  return {
    id: 'docx-long', fileName: 'rag-docs-long.docx', format: 'docx', contentType: DOCX,
    bytes: docx({ body }),
    description: `Long Word compendium of ${LONG_CHAPTERS} chapters, about ${Math.round(sourceText.length / 3000)} pages of text (annual operations); three planted facts in chapters 3, 12 and 29.`,
    exercises: ['a long document (30+ pages of text): the chunk count follows the length', 'every chapter heading starts a chunk with its section path', 'budget splits fall on word boundaries'],
    facts: f, sourceText, chapters: LONG_CHAPTERS,
    expect: { snippets: [f[0].text, f[1].text, f[2].text], absent: [], headings: [[1, 'Annual Operations Compendium'], [2, 'Chapter 1: Harbour lights'], [2, `Chapter ${LONG_CHAPTERS}: Season review`]], table: null, chunks: { min: LONG_CHAPTERS * 1.5, max: LONG_CHAPTERS * 4, atomic: null } }
  };
}

function docxTiny() {
  const f = [fact('TINY-1', 'Dock note: the berth gate code is TN-0001.', 'What is the berth gate code in the dock note?', 'TN-0001')];
  return {
    id: 'docx-tiny', fileName: 'rag-docs-tiny.docx', format: 'docx', contentType: DOCX,
    bytes: docx({ body: para(f[0].text) }),
    description: 'Word note of one sentence (dock note); one planted fact. Near-empty on purpose: one chunk.',
    exercises: ['a near-empty document is indexed as exactly one chunk'], facts: f,
    expect: { snippets: [f[0].text], absent: [], headings: [], table: null, chunks: { min: 1, max: 1, atomic: null } }
  };
}

const docxEmpty = () => ({
  id: 'docx-empty', fileName: 'rag-docs-empty.docx', format: 'docx', contentType: DOCX,
  bytes: docx({ body: para('') }),
  description: 'Word file whose body is one empty paragraph.',
  exercises: ['an empty document is refused with a clear message, never indexed as zero chunks'], facts: [],
  expect: { snippets: [], absent: [], headings: [], table: null, chunks: null }, refusal: { status: 400, kind: 'empty' }
});

function refusals() {
  const plain = docxPlain();
  const single = pdfSingleColumn();
  const junk = Buffer.from(Array.from({ length: 600 }, (_, i) => (i * 73 + 41) & 255));
  return [
    { id: 'docx-truncated', fileName: 'rag-docs-truncated.docx', format: 'docx', contentType: DOCX, bytes: plain.bytes.subarray(0, Math.floor(plain.bytes.length * 0.55)), description: 'A Word file cut off at 55 percent (no central directory).', exercises: ['a truncated package is a malformed document, not a server error'], facts: [], expect: null, refusal: { status: 400, code: 'document_malformed' } },
    { id: 'docx-not-a-zip', fileName: 'rag-docs-not-a-zip.docx', format: 'docx', contentType: DOCX, bytes: Buffer.from('This is a plain text file with a .docx name, not a ZIP package.\n'), description: 'A text file with a .docx extension.', exercises: ['the extension selects the parser; the content is checked'], facts: [], expect: null, refusal: { status: 400, code: 'document_malformed' } },
    { id: 'docx-encrypted', fileName: 'rag-docs-encrypted.docx', format: 'docx', contentType: DOCX, bytes: oleEncryptedStub(), description: 'A password-protected Word file as a reader sees it: an OLE compound file (EncryptionInfo and EncryptedPackage streams), not a ZIP package. A stub, not a real encrypted document.', exercises: ['an encrypted (non-ZIP) Office file is refused'], facts: [], expect: null, refusal: { status: 400, code: 'document_malformed' } },
    { id: 'docx-zip-bomb', fileName: 'rag-docs-zip-bomb.docx', format: 'docx', contentType: DOCX, bytes: zipBombDocx(), description: 'A Word package with a 2 MiB part that deflates to a few kilobytes (ratio above 200:1).', exercises: ['the ZIP guard refuses a package above the compression ratio limit'], facts: [], expect: null, refusal: { status: 400, code: 'document_malformed' } },
    { id: 'docx-actually-pdf', fileName: 'rag-docs-actually-pdf.docx', format: 'docx', contentType: DOCX, bytes: single.bytes, description: 'PDF bytes under a .docx name.', exercises: ['the content type is not trusted: the bytes must match the parser'], facts: [], expect: null, refusal: { status: 400, code: 'document_malformed' } },
    { id: 'pdf-garbage', fileName: 'rag-docs-garbage.pdf', format: 'pdf', contentType: PDF, bytes: Buffer.concat([Buffer.from('%PDF-1.4\n'), junk]), description: 'A PDF header followed by 600 bytes of noise (no objects, no cross-reference table).', exercises: ['a corrupt PDF is a malformed document'], facts: [], expect: null, refusal: { status: 400, code: 'document_malformed' } },
    { id: 'pdf-not-a-pdf', fileName: 'rag-docs-not-a-pdf.pdf', format: 'pdf', contentType: PDF, bytes: Buffer.from('This is a plain text file with a .pdf name.\n'), description: 'A text file with a .pdf extension.', exercises: ['the extension selects the parser; the content is checked'], facts: [], expect: null, refusal: { status: 400, code: 'document_malformed' } },
    { id: 'pdf-actually-docx', fileName: 'rag-docs-actually-docx.pdf', format: 'pdf', contentType: PDF, bytes: plain.bytes, description: 'Word package bytes under a .pdf name.', exercises: ['the content type is not trusted: the bytes must match the parser'], facts: [], expect: null, refusal: { status: 400, code: 'document_malformed' } },
    { id: 'pdf-encrypted', fileName: 'rag-docs-encrypted.pdf', format: 'pdf', contentType: PDF, bytes: pdf({ pages: [{ items: [{ x: 54, y: 720, size: 11, text: 'Encrypted vault memo: the vault access code is VAULT-5521.' }] }], encrypt: { userPassword: 'lari-fixture-pw' } }), description: 'A PDF encrypted with a user password (standard security handler, RC4 40-bit); the password is lari-fixture-pw and is not given to the product.', exercises: ['a PDF that needs a password is refused, its text is never extracted'], facts: [], expect: { absent: ['VAULT-5521'] }, refusal: { status: 400, code: 'document_malformed' } }
  ];
}

// ---- PDF ------------------------------------------------------------------------------------------------------

const LEFT = 54;
/** Writes wrapped body text lines; returns the next y. */
function bodyLines(items, text, { x = LEFT, y, width = 500, size = 11, leading = 15 }) {
  for (const line of wrapText(text, width, size)) {
    items.push({ x, y, size, text: line });
    y -= leading;
  }
  return y;
}
const footer = (items, text) => items.push({ x: 280, y: 30, size: 9, text });

function pdfSingleColumn() {
  const f = [
    fact('PCOL-1', 'The main lamp of the Cape Verity lighthouse is replaced every 4,000 hours using the spare module LM-3321.', 'Which spare module is used to replace the main lamp of the Cape Verity lighthouse?', 'LM-3321', 'Lighthouse Maintenance Manual > Lamp replacement', 1),
    fact('PCOL-2', 'The Fresnel lens is cleaned with distilled water and the cloth kit CK-9047 on the first dry day of April.', 'Which cloth kit is used to clean the Fresnel lens?', 'CK-9047', 'Lighthouse Maintenance Manual > Lens cleaning', 2),
    fact('PCOL-3', 'The fog signal sounds two blasts every thirty seconds and is tested by keeper Aroha Tane.', 'Which keeper tests the fog signal?', 'Aroha Tane', 'Lighthouse Maintenance Manual > Fog signal', 3)
  ];
  const pages = [];
  let items = [{ x: LEFT, y: 730, size: 26, bold: true, text: 'Lighthouse Maintenance Manual' }];
  let y = bodyLines(items, filler(401, 3).join(' '), { y: 690 });
  items.push({ x: LEFT, y: y - 10, size: 17, bold: true, text: 'Lamp replacement' });
  bodyLines(items, `${filler(402, 1)[0]} ${f[0].text} ${filler(403, 2).join(' ')}`, { y: y - 36 });
  footer(items, 'Page 1');
  pages.push({ items });
  items = [{ x: LEFT, y: 730, size: 17, bold: true, text: 'Lens cleaning' }];
  bodyLines(items, `${filler(404, 2).join(' ')} ${f[1].text} ${filler(405, 3).join(' ')}`, { y: 700 });
  footer(items, 'Page 2');
  pages.push({ items });
  items = [{ x: LEFT, y: 730, size: 17, bold: true, text: 'Fog signal' }];
  bodyLines(items, `${filler(406, 2).join(' ')} ${f[2].text} ${filler(407, 2).join(' ')}`, { y: 700 });
  footer(items, 'Page 3');
  pages.push({ items });
  return {
    id: 'pdf-single-column', fileName: 'rag-docs-single-column.pdf', format: 'pdf', contentType: PDF,
    bytes: pdf({ pages }),
    description: 'Three-page PDF with one text column, a title and two levels of headings by font size (lighthouse maintenance); one planted fact per page.',
    exercises: ['text layer read top to bottom', 'heading levels inferred from font size ratios', 'pageStart and pageEnd on every chunk', 'a heading starts a chunk with its section path'],
    facts: f,
    expect: { snippets: ['# Lighthouse Maintenance Manual', '## Lamp replacement', f[0].text, '## Lens cleaning', f[1].text, '## Fog signal', f[2].text], absent: [], headings: [[1, 'Lighthouse Maintenance Manual'], [2, 'Lamp replacement'], [2, 'Lens cleaning'], [2, 'Fog signal']], table: null, pages: 3, chunks: { min: 4, max: 10, atomic: null } }
  };
}

function pdfTwoColumn() {
  const f = [
    fact('PTWO-1', 'Stake S-14 on the lower glacier moved 2.8 metres during the survey week, recorded under code GL-5206.', 'Under which code was the movement of stake S-14 on the lower glacier recorded?', 'GL-5206', null, 1),
    fact('PTWO-2', 'The meltwater gauge on the east tongue reads 41 litres per second, logged by hydrologist Selma Okoye.', 'Which hydrologist logged the meltwater gauge of the east tongue?', 'Selma Okoye', null, 1)
  ];
  const leftText = `${filler(501, 1)[0]} ${f[0].text} ${filler(502, 3).join(' ')}`;
  const rightText = `${filler(503, 2).join(' ')} ${f[1].text} ${filler(504, 2).join(' ')}`;
  const items = [{ x: LEFT, y: 730, size: 24, bold: true, text: 'Glacier Survey Bulletin' }];
  const leftLines = wrapText(leftText, 235, 11);
  const rightLines = wrapText(rightText, 235, 11);
  leftLines.forEach((text, i) => items.push({ x: LEFT, y: 690 - i * 15, size: 11, text }));
  rightLines.forEach((text, i) => items.push({ x: 330, y: 690 - i * 15, size: 11, text }));
  footer(items, 'Page 1');
  return {
    id: 'pdf-two-column', fileName: 'rag-docs-two-column.pdf', format: 'pdf', contentType: PDF,
    bytes: pdf({ pages: [{ items }] }),
    description: 'One-page PDF laid out in two text columns under a title (glacier survey bulletin); one planted fact in each column.',
    exercises: ['reading order of a two-column page: the parser reads each page line by line across the columns (documented heuristic), so the columns interleave', 'every planted token stays whole'],
    facts: f, leftLines, rightLines,
    expect: { snippets: ['# Glacier Survey Bulletin'], absent: [], headings: [[1, 'Glacier Survey Bulletin']], table: null, pages: 1, chunks: { min: 1, max: 4, atomic: null } }
  };
}

const FERRY = [['Route', 'Departs', 'Arrives', 'Seats', 'Fare'], ['R-12', '06:15', '07:40', '120', '18.50'], ['R-47', '09:05', '10:35', '80', '22.75'], ['R-51', '11:20', '12:30', '96', '15.00'], ['R-63', '14:10', '15:55', '140', '27.30'], ['R-88', '17:45', '19:00', '60', '31.90']];
const FLEET = [['Vessel name', 'Home port', 'Capacity'], ['Sea Swallow', 'Bay Terminal North', '120'], ['Gull Runner', 'East Quay', '96'], ['Kestrel Point', 'Harbour Gate Pier', '73'], ['Tern Lady', 'South Mole', '54']];

function pdfTable() {
  const f = [
    fact('PTAB-1', 'R-47 09:05 10:35 80 22.75', 'What is the fare of ferry route R-47?', '22.75', 'Ferry Timetable', 1),
    fact('PTAB-2', 'R-88 17:45 19:00 60 31.90', 'How many seats does ferry route R-88 have?', '31.90', 'Ferry Timetable', 1),
    fact('PTAB-3', 'the ticket office code is FT-2288.', 'What is the ticket office code of the ferry service?', 'FT-2288', 'Ferry Timetable', 1),
    fact('PTAB-4', 'Kestrel Point | Harbour Gate Pier | 73', 'Which home port has the vessel Kestrel Point?', 'Harbour Gate Pier', 'Ferry Timetable > Fleet', 2)
  ];
  const xs = [54, 160, 260, 360, 460];
  const items = [{ x: LEFT, y: 730, size: 24, bold: true, text: 'Ferry Timetable' }];
  let y = bodyLines(items, 'Intro: the ferry service runs five routes every day of the week from the main pier.', { y: 695 });
  y -= 10;
  FERRY.forEach((row, r) => { row.forEach((cell, c) => items.push({ x: xs[c], y: y - r * 18, size: 11, bold: r === 0, text: cell })); });
  y -= FERRY.length * 18 + 10;
  bodyLines(items, 'Closing note: the ticket office code is FT-2288.', { y });
  footer(items, 'Page 1');
  const second = [{ x: LEFT, y: 730, size: 17, bold: true, text: 'Fleet' }];
  const xs2 = [54, 200, 400];
  FLEET.forEach((row, r) => row.forEach((cell, c) => second.push({ x: xs2[c], y: 690 - r * 18, size: 11, bold: r === 0, text: cell })));
  footer(second, 'Page 2');
  return {
    id: 'pdf-table', fileName: 'rag-docs-table.pdf', format: 'pdf', contentType: PDF,
    bytes: pdf({ pages: [{ items }, { items: second }] }),
    description: 'Two-page PDF with table-like aligned text: a timetable with single-word cells (page 1) and a fleet list with multi-word cells (page 2); four planted rows or sentences.',
    exercises: ['a block of at least three aligned lines with single-word columns is read as a table and kept in one chunk', 'a table that sits below a paragraph stays below it', 'multi-word cells are not detected as a table (documented heuristic)'],
    facts: f, ferry: FERRY, fleet: FLEET,
    expect: { snippets: ['# Ferry Timetable', 'Intro: the ferry service runs five routes every day of the week from the main pier.', '| R-47 | 09:05 | 10:35 | 80 | 22.75 |', '| R-88 | 17:45 | 19:00 | 60 | 31.90 |', 'Closing note: the ticket office code is FT-2288.'], absent: [], headings: [[1, 'Ferry Timetable'], [2, 'Fleet']], table: { rows: FERRY.slice(1), headerCells: FERRY[0] }, pages: 2, chunks: { min: 2, max: 8, atomic: 'table' } }
  };
}

function pdfMultipage() {
  const pagesCount = 12;
  const planted = { 3: ['MULTI-1', 'The fleet fuel card for the Delta depot is numbered FC-4417.', 'Which number does the fleet fuel card for the Delta depot have?', 'FC-4417'], 7: ['MULTI-2', 'The Epsilon depot forklift inspection is due on 18 September, form FI-2260.', 'Which form covers the forklift inspection of the Epsilon depot?', 'FI-2260'], 11: ['MULTI-3', 'The Zeta depot night shift is led by Yuki Hargreaves.', 'Who leads the night shift of the Zeta depot?', 'Yuki Hargreaves'] };
  const f = Object.entries(planted).map(([page, [id, text, question, answer]]) => fact(id, text, question, answer, `Section ${page}: ${SECTION_TOPICS[page - 1]}`, Number(page)));
  const pages = Array.from({ length: pagesCount }, (_, i) => {
    const n = i + 1;
    const items = [{ x: LEFT, y: 765, size: 9, text: 'Fleet Quarterly Review - CONFIDENTIAL' }, { x: LEFT, y: 725, size: 17, bold: true, text: `Section ${n}: ${SECTION_TOPICS[i]}` }];
    const body = planted[n] ? `${filler(600 + n, 5).join(' ')} ${planted[n][1]} ${filler(700 + n, 4).join(' ')}` : filler(600 + n, 10).join(' ');
    bodyLines(items, body, { y: 695 });
    footer(items, `Page ${n} of ${pagesCount}`);
    return { items };
  });
  return {
    id: 'pdf-multipage-headers', fileName: 'rag-docs-multipage-headers.pdf', format: 'pdf', contentType: PDF,
    bytes: pdf({ pages }),
    description: 'Twelve-page PDF with a repeated running header and a numbered footer on every page and one heading per page (fleet quarterly review); three planted facts on pages 3, 7 and 11.',
    exercises: ['page numbers: every chunk carries pageStart and pageEnd, the fact chunks the right page', 'repeated headers and footers: the parser keeps them as text (no stripping is documented), the heading and the fact are still found', 'a running header is not read as a heading'],
    facts: f, pagesCount,
    expect: { snippets: ['## Section 1: Depot overview', '## Section 3: Fuel cards', planted[3][1], '## Section 7: Forklift checks', planted[7][1], '## Section 11: Night shifts', planted[11][1]], absent: [], headings: SECTION_TOPICS.map((topic, i) => [2, `Section ${i + 1}: ${topic}`]), table: null, pages: pagesCount, repeated: ['Fleet Quarterly Review - CONFIDENTIAL'], chunks: { min: pagesCount, max: pagesCount * 3, atomic: null } }
  };
}
const SECTION_TOPICS = ['Depot overview', 'Vehicle intake', 'Fuel cards', 'Tyre service', 'Driver rosters', 'Cold chain', 'Forklift checks', 'Spare stock', 'Incident log', 'Route planning', 'Night shifts', 'Year plan'];

function pdfUnicode() {
  const f = [
    fact('UNI-P1', 'O código de calibração da válvula é VÁLV-ÇÃO-4096 e o laudo foi assinado por José Antônio Araújo.', 'Qual é o código de calibração da válvula do relatório técnico?', 'VÁLV-ÇÃO-4096', 'Relatório Técnico — Operação Ibirapuera > Conclusões', 1)
  ];
  const symbols = 'Preço: R$ 3.200,00 (cerca de €540) — “aprovado”, ½ lote, nº 5 © ™ • ação, coração, pão, inglês, açaí, ônibus.';
  const items = [{ x: LEFT, y: 730, size: 22, bold: true, text: 'Relatório Técnico — Operação Ibirapuera' }];
  let y = bodyLines(items, symbols, { y: 695 });
  items.push({ x: LEFT, y: y - 10, size: 17, bold: true, text: 'Conclusões' });
  bodyLines(items, f[0].text, { y: y - 36 });
  footer(items, 'Página 1');
  return {
    id: 'pdf-unicode', fileName: 'rag-docs-unicode.pdf', format: 'pdf', contentType: PDF,
    bytes: pdf({ pages: [{ items }] }),
    description: 'Relatório de uma página em PDF com acentos do português do Brasil e símbolos do alfabeto WinAnsi (€, ™, ©, aspas, travessão); um fato plantado.',
    exercises: ['pt-BR accents and WinAnsi symbols survive the PDF text layer', 'an accented heading keeps its characters in the section path'],
    facts: f, symbols,
    expect: { snippets: ['# Relatório Técnico — Operação Ibirapuera', symbols, '## Conclusões', f[0].text], absent: ['�', 'Ã§', 'Ã£'], headings: [[1, 'Relatório Técnico — Operação Ibirapuera'], [2, 'Conclusões']], table: null, pages: 1, chunks: { min: 2, max: 4, atomic: null } }
  };
}

const PDF_LONG_PAGES = 34;
function pdfLong() {
  const planted = { 9: ['PLONG-1', 'The ballast pump of Chapter 9 is serviced with the seal kit SK-7714.', 'Which seal kit is used to service the ballast pump?', 'SK-7714'], 22: ['PLONG-2', 'The pier inspection of Chapter 22 is certified by Ramona Fjeld.', 'Who certifies the pier inspection?', 'Ramona Fjeld'], 33: ['PLONG-3', 'The final audit of the year is booked under reference AUD-9003.', 'Under which reference is the final audit of the year booked?', 'AUD-9003'] };
  const f = Object.entries(planted).map(([page, [id, text, question, answer]]) => fact(id, text, question, answer, `Chapter ${page}: ${TOPICS[page - 1]}`, Number(page)));
  const sourceParts = [];
  const pages = Array.from({ length: PDF_LONG_PAGES }, (_, i) => {
    const n = i + 1;
    const title = `Chapter ${n}: ${TOPICS[i]}`;
    const items = [{ x: LEFT, y: 735, size: 17, bold: true, text: title }];
    const body = planted[n] ? `${filler(800 + n, 12).join(' ')} ${planted[n][1]} ${filler(900 + n, 12).join(' ')}` : filler(800 + n, 24).join(' ');
    sourceParts.push(title, body);
    bodyLines(items, body, { y: 705, leading: 15 });
    footer(items, `Page ${n}`);
    return { items };
  });
  return {
    id: 'pdf-long', fileName: 'rag-docs-pdf-long.pdf', format: 'pdf', contentType: PDF,
    bytes: pdf({ pages }),
    description: `Long PDF of ${PDF_LONG_PAGES} pages, one chapter per page with a numbered footer (annual operations); three planted facts on pages 9, 22 and 33.`,
    exercises: ['a long PDF (30+ pages): the chunk count follows the length', 'the page of a chunk stays right across the whole file', 'budget splits fall on word boundaries'],
    facts: f, sourceText: sourceParts.join('\n'), pagesCount: PDF_LONG_PAGES,
    expect: { snippets: [planted[9][1], planted[22][1], planted[33][1]], absent: [], headings: [[2, 'Chapter 1: Harbour lights'], [2, `Chapter ${PDF_LONG_PAGES}: Season review`]], table: null, pages: PDF_LONG_PAGES, chunks: { min: PDF_LONG_PAGES * 1.2, max: PDF_LONG_PAGES * 4, atomic: null } }
  };
}

function pdfScanned() {
  return {
    id: 'pdf-scanned', fileName: 'rag-docs-scanned.pdf', format: 'pdf', contentType: PDF,
    bytes: pdf({ pages: [{ items: [], image: { width: 96, height: 96, pixels: scanPixels(96, 96) } }] }),
    description: 'One-page PDF that holds only an image (a scan of a form): no text layer at all.',
    exercises: ['a scan without a text layer yields no text: documented behaviour is that no pages and no text come out, OCR is optional and needs the tesseract module'],
    facts: [], expect: { snippets: [], absent: [], headings: [], table: null, chunks: null }, refusal: { status: 400, kind: 'empty' }
  };
}

// ---- the same content in three formats ---------------------------------------------------------------------

export const CMP_SECTIONS = (() => {
  const sections = [
    { title: 'Access', fact: fact('CMP-1', 'Staff enter through the side door with the code SD-3951.', 'Which code do staff use at the side door of the visitor centre?', 'SD-3951'), seed: 1101 },
    { title: 'Tickets', fact: fact('CMP-2', 'A family ticket for two adults and two children costs 38.40 euros under tariff code TF-7120.', 'Under which tariff code does the family ticket of the visitor centre fall?', 'TF-7120'), seed: 1102 },
    { title: 'Lost property', fact: fact('CMP-3', 'Lost property is kept for 21 days at desk LP-5, managed by Beatriz Quental.', 'Who manages the lost property desk of the visitor centre?', 'Beatriz Quental'), seed: 1103 }
  ];
  return sections.map((section) => ({ ...section, intro: filler(section.seed, 2).join(' '), outro: filler(section.seed + 50, 1)[0] }));
})();

function cmpFixtures() {
  const title = 'Visitor Centre Handbook';
  const facts = CMP_SECTIONS.map((section) => ({ ...section.fact, section: `${title} > ${section.title}` }));
  const description = (kind) => `${kind} version of the visitor centre handbook: the same title, three sections and three planted facts in every format (comparison trio).`;
  const markdown = [`# ${title}`, ...CMP_SECTIONS.flatMap((section) => [`## ${section.title}`, `${section.intro} ${section.fact.text} ${section.outro}`])].join('\n\n') + '\n';
  const wordBody = [heading(1, title), ...CMP_SECTIONS.flatMap((section) => [heading(2, section.title), para(`${section.intro} ${section.fact.text} ${section.outro}`)])].join('');
  const items = [{ x: LEFT, y: 735, size: 24, bold: true, text: title }];
  let y = 700;
  for (const section of CMP_SECTIONS) {
    items.push({ x: LEFT, y, size: 17, bold: true, text: section.title });
    y = bodyLines(items, `${section.intro} ${section.fact.text} ${section.outro}`, { y: y - 26 }) - 14;
  }
  footer(items, 'Page 1');
  const shared = { facts, exercises: ['the same content in three formats: every fact is retrieved equally well from each'], expect: { snippets: [title, ...CMP_SECTIONS.map((section) => section.fact.text)], absent: [], headings: [[1, title], ...CMP_SECTIONS.map((section) => [2, section.title])], table: null, chunks: { min: 3, max: 8, atomic: null } } };
  return [
    { id: 'cmp-docx', fileName: 'rag-docs-cmp.docx', format: 'docx', contentType: DOCX, bytes: docx({ body: wordBody }), description: description('Word'), ...shared },
    { id: 'cmp-pdf', fileName: 'rag-docs-cmp.pdf', format: 'pdf', contentType: PDF, bytes: pdf({ pages: [{ items }] }), description: description('PDF'), ...shared, facts: facts.map((entry) => ({ ...entry, page: 1 })) },
    { id: 'cmp-md', fileName: 'rag-docs-cmp.md', format: 'md', contentType: 'text/markdown', bytes: Buffer.from(markdown, 'utf8'), description: description('Markdown'), ...shared }
  ];
}

/** All fixtures with their bytes, in the order the suite uploads them. The second list is the comparison trio. */
export function buildCorpus() {
  const main = [docxPlain(), docxHeadings(), docxLists(), docxTable(), docxTableLong(), docxLinksStyles(), docxHeaderFooterNotes(), docxUnicode(), docxLong(), docxTiny(), docxEmpty(), pdfSingleColumn(), pdfTwoColumn(), pdfTable(), pdfMultipage(), pdfUnicode(), pdfLong(), pdfScanned(), ...refusals()];
  return { main, cmp: cmpFixtures() };
}

/** Every fixture (main and comparison) as one list. */
export const allFixtures = (corpus = buildCorpus()) => [...corpus.main, ...corpus.cmp];

/** Problems of the corpus itself (an empty list means it is sound): unique ids, file names, facts and answers; every fact is in the file text it is planted in. */
export function validateDocCorpus(corpus = buildCorpus()) {
  const problems = [];
  const fixtures = allFixtures(corpus);
  const dup = (values, what) => { const seen = new Set(); for (const value of values) { if (seen.has(value)) problems.push(`two ${what} are '${value}'`); seen.add(value); } };
  dup(fixtures.map((entry) => entry.id), 'fixture ids');
  dup(fixtures.map((entry) => entry.fileName), 'file names');
  // The comparison trio repeats its facts on purpose (one set per format): uniqueness is checked inside the main corpus and inside the trio.
  dup(corpus.main.flatMap((entry) => entry.facts.map((item) => item.id)), 'fact ids');
  dup(corpus.main.flatMap((entry) => entry.facts.map((item) => item.answer)), 'fact answers');
  dup(corpus.main.flatMap((entry) => entry.facts.map((item) => item.question)), 'questions');
  const answersOfCmp = new Set(corpus.cmp[0].facts.map((item) => item.answer));
  for (const entry of corpus.main) for (const item of entry.facts) if (answersOfCmp.has(item.answer)) problems.push(`the answer '${item.answer}' of ${item.id} is also planted in the comparison trio`);
  for (const entry of fixtures) {
    if (!entry.description || entry.description.length > 400) problems.push(`${entry.id}: the description must exist and stay short`);
    if (!entry.refusal && entry.facts.length === 0) problems.push(`${entry.id}: an indexed fixture needs at least one fact`);
    for (const item of entry.facts) if (!item.text.includes(item.answer.replace(/ /g, ' ')) && !(entry.id === 'pdf-table' && item.text.includes(item.answer))) problems.push(`${item.id}: the answer '${item.answer}' is not in its own text`);
  }
  return problems;
}
