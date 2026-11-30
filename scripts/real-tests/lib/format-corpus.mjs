// Document fixtures of the other formats of the upload routes (docs/documents/index.md, "Formats and extraction paths"): a workbook, and the
// formats the default extractor reads as plain text (CSV, JSON, HTML, text with a byte-order mark). Used by rag-docs.other-formats. Pure data
// and generators (no network); the same call gives the same bytes. Unit-tested in scripts/tests/real-tests-doc-fixtures.test.mjs.
//
// What the documentation promises and the scenario asserts:
//   .xlsx  one heading and one table per non-empty worksheet, the first row is the table header, an empty worksheet gives nothing but keeps its
//          number, the page of a chunk is the 1-based worksheet index;
//          a hidden worksheet is not read, keeps its number, and a vertically merged cell repeats its value (xlsx-hidden);
//   .csv .json .html .txt  the source text is kept as it is (HTML stays markup), a UTF-8 byte-order mark is detected and not part of the text;
//   .xlsm .pptx  not built in: HTTP 400 with a message and no internal detail; a corrupt workbook is HTTP 400 with the code document_malformed.
import { xlsx } from './doc-fixtures.mjs';

const XLSX = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet';
const BOM = Buffer.from([0xef, 0xbb, 0xbf]);

/** The workbook: worksheet 1 has a header row and three data rows, worksheet 2 is empty, worksheet 3 has a header row and two data rows. */
export const WORKBOOK_SHEETS = [
  { name: 'Inventory', rows: [['Item', 'Code', 'Quantity'], ['Copper kettle', 'KTL-7720-XB', 14], ['Salt cellar', 'SLT-1184-MC', 220], ['Wool blanket', 'WBL-9035-QD', 36]] },
  { name: 'Archive', rows: [] },
  { name: 'Suppliers', rows: [['Supplier', 'Contact'], ['Harbour Tinsmiths', 'SUP-3391-RQ'], ['Northern Looms', 'SUP-5527-LN']] }
];

/** A workbook whose first worksheet is hidden (scratch values nobody sees) and whose visible worksheet has a merged team cell. */
export const HIDDEN_WORKBOOK_SHEETS = [
  { name: 'Scratch', state: 'hidden', rows: [['Key', 'Value'], ['calc', 'HID-6612-ZX']] },
  { name: 'Roster', rows: [['Team', 'Member', 'Code'], ['Harbour', 'Ana Lima', 'ROS-2201-PL'], [null, 'Rui Costa', 'ROS-2202-QM']], merges: ['A2:A3'] }
];

/** The fixtures: { id, fileName, contentType, bytes, text (the source text of a text format), snippets (ordered), absent, description }. */
export function buildFormatCorpus() {
  const csvText = 'station,keeper,code\r\n"Ridge, North","Smith, Ana",CSV-4417-HT\r\nWest Pier,"Okafor ""Ben""",CSV-6603-GP\r\n';
  const jsonText = '{"station":"Ridge-4","code":"JSN-5512-TP","readings":[1,2,3],"note":"line one\\nline two"}';
  const htmlText = '<!doctype html><html><head><title>Tide notes</title><style>p{color:red}</style></head><body><h1>Tide notes</h1><p>The mooring code is <b>HTM-8843-LK</b>.</p><script>var hidden = "HTM-0000-ZZ";</script></body></html>';
  const txtText = 'Zürich-Straße logbook: the pier gate code is TXT-2290-VB.\nSecond line: naïve café ☕.\n';
  const workbookBytes = xlsx({ sheets: WORKBOOK_SHEETS });
  return {
    workbook: { id: 'xlsx-sheets', fileName: 'rag-docs-formats.xlsx', contentType: XLSX, bytes: workbookBytes, snippets: ['Inventory', 'Item', 'KTL-7720-XB', 'SLT-1184-MC', 'WBL-9035-QD', 'Suppliers', 'Supplier', 'SUP-3391-RQ', 'SUP-5527-LN'], absent: ['Archive'], description: 'Workbook of three worksheets: Inventory (header and three rows), Archive (empty) and Suppliers (header and two rows).' },
    csv: { id: 'csv', fileName: 'rag-docs-formats.csv', contentType: 'text/csv', bytes: Buffer.from(csvText, 'utf8'), text: csvText, snippets: ['station,keeper,code', '"Ridge, North","Smith, Ana",CSV-4417-HT', 'West Pier,"Okafor ""Ben""",CSV-6603-GP'], absent: [], description: 'CSV with a quoted comma and doubled quotes.' },
    json: { id: 'json', fileName: 'rag-docs-formats.json', contentType: 'application/json', bytes: Buffer.from(jsonText, 'utf8'), text: jsonText, snippets: [jsonText], absent: [], description: 'One JSON object with an array and an escaped line break.' },
    html: { id: 'html', fileName: 'rag-docs-formats.html', contentType: 'text/html', bytes: Buffer.from(htmlText, 'utf8'), text: htmlText, snippets: ['<h1>Tide notes</h1>', '<b>HTM-8843-LK</b>'], absent: [], description: 'A small page with a heading, bold text, a style and a script.' },
    text: { id: 'txt-bom', fileName: 'rag-docs-formats.txt', contentType: 'text/plain', bytes: Buffer.concat([BOM, Buffer.from(txtText, 'utf8')]), text: txtText, snippets: ['Zürich-Straße logbook', 'TXT-2290-VB', 'naïve café ☕'], absent: ['﻿', 'ï»¿'], description: 'Text with a UTF-8 byte-order mark and non-ASCII characters.' },
    hiddenWorkbook: { id: 'xlsx-hidden', fileName: 'rag-docs-formats-hidden.xlsx', contentType: XLSX, bytes: xlsx({ sheets: HIDDEN_WORKBOOK_SHEETS }), snippets: ['Roster', 'Team', '| Harbour | Ana Lima | ROS-2201-PL |', '| Harbour | Rui Costa | ROS-2202-QM |'], absent: ['Scratch', 'HID-6612-ZX'], description: 'Workbook with a hidden first worksheet (Scratch) and a visible Roster worksheet whose Team cell is merged over two rows.' },
    brokenWorkbook: { id: 'xlsx-truncated', fileName: 'rag-docs-formats-truncated.xlsx', contentType: XLSX, bytes: workbookBytes.subarray(0, 400), description: 'A workbook cut off after 400 bytes.' },
    notAWorkbook: { id: 'xlsx-not-a-zip', fileName: 'rag-docs-formats-not-a-zip.xlsx', contentType: XLSX, bytes: Buffer.from('Plain text with an .xlsx name, not a ZIP package.\n'), description: 'A text file with an .xlsx extension.' },
    unsupported: [
      { id: 'xlsm', fileName: 'rag-docs-formats.xlsm', contentType: 'application/vnd.ms-excel.sheet.macroEnabled.12', bytes: workbookBytes },
      { id: 'pptx', fileName: 'rag-docs-formats.pptx', contentType: 'application/vnd.openxmlformats-officedocument.presentationml.presentation', bytes: workbookBytes }
    ]
  };
}

/** Problems of the corpus (an empty list means it is sound): the planted values are in the source, the workbook has an empty sheet in the middle. */
export function validateFormatCorpus(corpus = buildFormatCorpus()) {
  const problems = [];
  const cells = WORKBOOK_SHEETS.flatMap((sheet) => sheet.rows.flat().map(String));
  for (const snippet of corpus.workbook.snippets) if (!cells.includes(snippet) && !WORKBOOK_SHEETS.some((sheet) => sheet.name === snippet)) problems.push(`the workbook does not hold '${snippet}'`);
  if (WORKBOOK_SHEETS[1].rows.length !== 0) problems.push('the second worksheet must be empty');
  if (HIDDEN_WORKBOOK_SHEETS[0].state !== 'hidden') problems.push('the first worksheet of the hidden workbook must be hidden');
  const visible = HIDDEN_WORKBOOK_SHEETS[1].rows.flat().filter((cell) => cell !== null).map(String);
  for (const token of ['Ana Lima', 'ROS-2201-PL', 'ROS-2202-QM']) if (!visible.includes(token)) problems.push(`the hidden workbook does not hold '${token}'`);
  for (const token of corpus.hiddenWorkbook.absent) if (visible.includes(token)) problems.push(`'${token}' must not be in a visible worksheet`);
  for (const key of ['csv', 'json', 'html', 'text']) for (const snippet of corpus[key].snippets) if (!corpus[key].text.includes(snippet)) problems.push(`${corpus[key].id}: '${snippet}' is not in the source text`);
  if (!corpus.text.bytes.subarray(0, 3).equals(BOM)) problems.push('the text fixture must start with a byte-order mark');
  return problems;
}
