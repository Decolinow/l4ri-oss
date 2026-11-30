// Deterministic document builders for the `rag-docs` suite: a store/deflate ZIP writer, a minimal DOCX writer (Open XML) and a minimal PDF
// writer (standard Helvetica fonts, WinAnsi text, optional image-only pages, optional RC4 40-bit encryption). Node built-ins only, no
// timestamps, no random values: the same call gives the same bytes, so a fixture can be regenerated and compared by hash.
// Pure functions, no network. Unit-tested in scripts/tests/real-tests-doc-fixtures.test.mjs.
import { createHash } from 'node:crypto';
import { deflateRawSync, inflateRawSync } from 'node:zlib';

// ---- ZIP ------------------------------------------------------------------------------------------------------

const CRC_TABLE = (() => {
  const table = new Uint32Array(256);
  for (let n = 0; n < 256; n++) {
    let c = n;
    for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    table[n] = c >>> 0;
  }
  return table;
})();

export function crc32(buffer) {
  let c = 0xffffffff;
  for (const byte of buffer) c = CRC_TABLE[(c ^ byte) & 0xff] ^ (c >>> 8);
  return (c ^ 0xffffffff) >>> 0;
}

/** A ZIP archive from [{ name, data: Buffer|string, deflate?: boolean }]; fixed DOS time (1980-01-01) so the bytes are reproducible. */
export function zip(entries) {
  const locals = [];
  const central = [];
  let offset = 0;
  for (const entry of entries) {
    const name = Buffer.from(entry.name, 'utf8');
    const data = Buffer.isBuffer(entry.data) ? entry.data : Buffer.from(entry.data, 'utf8');
    const packed = entry.deflate ? deflateRawSync(data, { level: 9 }) : data;
    const method = entry.deflate ? 8 : 0;
    const crc = crc32(data);
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0);
    local.writeUInt16LE(20, 4);
    local.writeUInt16LE(0x0800, 6); // UTF-8 names
    local.writeUInt16LE(method, 8);
    local.writeUInt16LE(0, 10); // time
    local.writeUInt16LE(0x21, 12); // date 1980-01-01
    local.writeUInt32LE(crc, 14);
    local.writeUInt32LE(packed.length, 18);
    local.writeUInt32LE(data.length, 22);
    local.writeUInt16LE(name.length, 26);
    local.writeUInt16LE(0, 28);
    locals.push(local, name, packed);
    const header = Buffer.alloc(46);
    header.writeUInt32LE(0x02014b50, 0);
    header.writeUInt16LE(20, 4);
    header.writeUInt16LE(20, 6);
    header.writeUInt16LE(0x0800, 8);
    header.writeUInt16LE(method, 10);
    header.writeUInt16LE(0, 12);
    header.writeUInt16LE(0x21, 14);
    header.writeUInt32LE(crc, 16);
    header.writeUInt32LE(packed.length, 20);
    header.writeUInt32LE(data.length, 24);
    header.writeUInt16LE(name.length, 28);
    header.writeUInt32LE(offset, 42);
    central.push(header, name);
    offset += 30 + name.length + packed.length;
  }
  const centralBytes = Buffer.concat(central);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(entries.length, 8);
  end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(centralBytes.length, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...locals, centralBytes, end]);
}

/** The entry names of a ZIP written by `zip` (reads the central directory). */
export function zipNames(buffer) {
  const names = [];
  const end = buffer.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
  if (end < 0) return names;
  const count = buffer.readUInt16LE(end + 10);
  let position = buffer.readUInt32LE(end + 16);
  for (let i = 0; i < count; i++) {
    const nameLength = buffer.readUInt16LE(position + 28);
    const extra = buffer.readUInt16LE(position + 30);
    const comment = buffer.readUInt16LE(position + 32);
    names.push(buffer.toString('utf8', position + 46, position + 46 + nameLength));
    position += 46 + nameLength + extra + comment;
  }
  return names;
}

// ---- DOCX -----------------------------------------------------------------------------------------------------

export const escapeXml = (text) => String(text).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

const W = 'xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"';

/** One run: text with optional bold, italic, underline. */
export const run = (text, { bold = false, italic = false, underline = false } = {}) => {
  const props = `${bold ? '<w:b/>' : ''}${italic ? '<w:i/>' : ''}${underline ? '<w:u w:val="single"/>' : ''}`;
  return `<w:r>${props ? `<w:rPr>${props}</w:rPr>` : ''}<w:t xml:space="preserve">${escapeXml(text)}</w:t></w:r>`;
};

/** A paragraph from a text or from ready-made run/link XML. `style` is a style id (Heading1, ListParagraph...), `num` { id, level } a list item. */
export const para = (content, { style = null, num = null } = {}) => {
  const body = typeof content === 'string' && !content.startsWith('<w:') ? run(content) : content;
  const props = `${style ? `<w:pStyle w:val="${style}"/>` : ''}${num ? `<w:numPr><w:ilvl w:val="${num.level ?? 0}"/><w:numId w:val="${num.id}"/></w:numPr>` : ''}`;
  return `<w:p>${props ? `<w:pPr>${props}</w:pPr>` : ''}${body}</w:p>`;
};

export const heading = (level, text) => para(text, { style: `Heading${level}` });

/** An external hyperlink; `rId` is the relationship id the document declares in its `links` list. */
export const link = (rId, text) => `<w:hyperlink r:id="${rId}" w:history="1"><w:r><w:rPr><w:rStyle w:val="Hyperlink"/></w:rPr><w:t xml:space="preserve">${escapeXml(text)}</w:t></w:r></w:hyperlink>`;

/** A footnote reference run (the footnote text lives in footnotes.xml). */
export const footnoteRef = (id) => `<w:r><w:rPr><w:rStyle w:val="FootnoteReference"/></w:rPr><w:footnoteReference w:id="${id}"/></w:r>`;

/** A comment anchored on `text` (the comment itself lives in comments.xml, see the `comments` option of docx()). */
export const commented = (id, text) => `<w:commentRangeStart w:id="${id}"/>${run(text)}<w:commentRangeEnd w:id="${id}"/><w:r><w:commentReference w:id="${id}"/></w:r>`;

/** A table; each row is a list of cells, a cell is a string or { text, span, vMerge }. */
export const table = (rows) => {
  const cell = (value) => {
    const c = typeof value === 'string' ? { text: value } : value;
    const props = `${c.span ? `<w:gridSpan w:val="${c.span}"/>` : ''}${c.vMerge === 'start' ? '<w:vMerge w:val="restart"/>' : c.vMerge === 'cont' ? '<w:vMerge/>' : ''}`;
    return `<w:tc>${props ? `<w:tcPr>${props}</w:tcPr>` : ''}<w:p>${c.text === '' ? '' : run(c.text)}</w:p></w:tc>`;
  };
  return `<w:tbl><w:tblPr><w:tblW w:w="0" w:type="auto"/><w:tblBorders><w:top w:val="single" w:sz="4"/><w:bottom w:val="single" w:sz="4"/><w:insideH w:val="single" w:sz="4"/><w:insideV w:val="single" w:sz="4"/></w:tblBorders></w:tblPr>${rows.map((row) => `<w:tr>${row.map(cell).join('')}</w:tr>`).join('')}</w:tbl>`;
};

const STYLES = `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:styles ${W}>
<w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii="Calibri" w:hAnsi="Calibri"/><w:sz w:val="22"/></w:rPr></w:rPrDefault></w:docDefaults>
<w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/></w:style>
<w:style w:type="paragraph" w:styleId="Heading1"><w:name w:val="heading 1"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:outlineLvl w:val="0"/></w:pPr><w:rPr><w:b/><w:sz w:val="36"/></w:rPr></w:style>
<w:style w:type="paragraph" w:styleId="Heading2"><w:name w:val="heading 2"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:outlineLvl w:val="1"/></w:pPr><w:rPr><w:b/><w:sz w:val="30"/></w:rPr></w:style>
<w:style w:type="paragraph" w:styleId="Heading3"><w:name w:val="heading 3"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:outlineLvl w:val="2"/></w:pPr><w:rPr><w:b/><w:sz w:val="26"/></w:rPr></w:style>
<w:style w:type="paragraph" w:styleId="ListParagraph"><w:name w:val="List Paragraph"/><w:basedOn w:val="Normal"/></w:style>
<w:style w:type="character" w:styleId="Hyperlink"><w:name w:val="Hyperlink"/><w:rPr><w:color w:val="0563C1"/><w:u w:val="single"/></w:rPr></w:style>
<w:style w:type="character" w:styleId="FootnoteReference"><w:name w:val="footnote reference"/><w:rPr><w:vertAlign w:val="superscript"/></w:rPr></w:style>
</w:styles>`;

// Two lists: id 1 is bulleted, id 2 numbered, three levels each (the product reads the number format and the level: `1.` and an indent).
const NUMBERING = (() => {
  const levels = (format, text) => [0, 1, 2].map((level) => `<w:lvl w:ilvl="${level}"><w:start w:val="1"/><w:numFmt w:val="${format}"/><w:lvlText w:val="${format === 'bullet' ? '•' : `%${level + 1}.`}"/><w:lvlJc w:val="left"/><w:pPr><w:ind w:left="${720 * (level + 1)}" w:hanging="360"/></w:pPr></w:lvl>`).join('');
  return `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:numbering ${W}><w:abstractNum w:abstractNumId="0"><w:multiLevelType w:val="hybridMultilevel"/>${levels('bullet')}</w:abstractNum><w:abstractNum w:abstractNumId="1"><w:multiLevelType w:val="hybridMultilevel"/>${levels('decimal')}</w:abstractNum><w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num><w:num w:numId="2"><w:abstractNumId w:val="1"/></w:num></w:numbering>`;
})();

/**
 * A minimal but valid .docx. `body` is the XML of the body children (para, heading, table...). Optional: `header` and `footer` text,
 * `footnotes` [{ id, text }], `comments` [{ id, author, text }] (anchored in the body with commented()), `links` [{ id, url }] (relationship
 * ids used by link()).
 */
export function docx({ body, header = null, footer = null, footnotes = [], comments = [], links = [] }) {
  const parts = [];
  const rels = [
    '<Relationship Id="rIdStyles" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>',
    '<Relationship Id="rIdNumbering" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering" Target="numbering.xml"/>'
  ];
  const overrides = [
    '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>',
    '<Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/>',
    '<Override PartName="/word/numbering.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml"/>'
  ];
  let sectPr = '';
  if (header !== null) {
    parts.push({ name: 'word/header1.xml', data: `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:hdr ${W}>${para(header)}</w:hdr>` });
    rels.push('<Relationship Id="rIdHeader" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/header" Target="header1.xml"/>');
    overrides.push('<Override PartName="/word/header1.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml"/>');
    sectPr += '<w:headerReference w:type="default" r:id="rIdHeader"/>';
  }
  if (footer !== null) {
    parts.push({ name: 'word/footer1.xml', data: `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:ftr ${W}>${para(footer)}</w:ftr>` });
    rels.push('<Relationship Id="rIdFooter" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/footer" Target="footer1.xml"/>');
    overrides.push('<Override PartName="/word/footer1.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.footer+xml"/>');
    sectPr += '<w:footerReference w:type="default" r:id="rIdFooter"/>';
  }
  if (footnotes.length > 0) {
    const notes = footnotes.map((note) => `<w:footnote w:id="${note.id}"><w:p><w:pPr><w:pStyle w:val="FootnoteText"/></w:pPr><w:r><w:rPr><w:rStyle w:val="FootnoteReference"/></w:rPr><w:footnoteRef/></w:r>${run(` ${note.text}`)}</w:p></w:footnote>`).join('');
    parts.push({ name: 'word/footnotes.xml', data: `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:footnotes ${W}><w:footnote w:type="separator" w:id="-1"><w:p><w:r><w:separator/></w:r></w:p></w:footnote><w:footnote w:type="continuationSeparator" w:id="0"><w:p><w:r><w:continuationSeparator/></w:r></w:p></w:footnote>${notes}</w:footnotes>` });
    rels.push('<Relationship Id="rIdFootnotes" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/footnotes" Target="footnotes.xml"/>');
    overrides.push('<Override PartName="/word/footnotes.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.footnotes+xml"/>');
  }
  if (comments.length > 0) {
    const list = comments.map((item) => `<w:comment w:id="${item.id}" w:author="${escapeXml(item.author)}" w:date="2026-05-02T10:00:00Z">${para(item.text)}</w:comment>`).join('');
    parts.push({ name: 'word/comments.xml', data: `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:comments ${W}>${list}</w:comments>` });
    rels.push('<Relationship Id="rIdComments" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/comments" Target="comments.xml"/>');
    overrides.push('<Override PartName="/word/comments.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.comments+xml"/>');
  }
  for (const item of links) rels.push(`<Relationship Id="${item.id}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink" Target="${escapeXml(item.url)}" TargetMode="External"/>`);
  const document = `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document ${W}><w:body>${body}<w:sectPr>${sectPr}<w:pgSz w:w="11906" w:h="16838"/><w:pgMar w:top="1440" w:right="1440" w:bottom="1440" w:left="1440" w:header="708" w:footer="708" w:gutter="0"/></w:sectPr></w:body></w:document>`;
  return zip([
    { name: '[Content_Types].xml', data: `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/>${overrides.join('')}</Types>`, deflate: true },
    { name: '_rels/.rels', data: '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>', deflate: true },
    { name: 'word/document.xml', data: document, deflate: true },
    { name: 'word/_rels/document.xml.rels', data: `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">${rels.join('')}</Relationships>`, deflate: true },
    { name: 'word/styles.xml', data: STYLES, deflate: true },
    { name: 'word/numbering.xml', data: NUMBERING, deflate: true },
    ...parts.map((part) => ({ ...part, deflate: true }))
  ]);
}

/** A ZIP that has the parts of a .docx plus one highly compressible part: the ZIP guard (ratio limit 200:1) refuses it. */
export function zipBombDocx() {
  const base = docx({ body: para('A harmless looking page.') });
  const entries = zipEntriesOf(base);
  entries.push({ name: 'word/media/filler.bin', data: Buffer.alloc(2 * 1024 * 1024, 0), deflate: true });
  return zip(entries);
}

// Reads back the entries of a package written by `zip` (stored or deflated), for zipBombDocx and the unit tests.
export function zipEntriesOf(buffer) {
  const entries = [];
  const end = buffer.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
  const count = buffer.readUInt16LE(end + 10);
  let position = buffer.readUInt32LE(end + 16);
  for (let i = 0; i < count; i++) {
    const method = buffer.readUInt16LE(position + 10);
    const packed = buffer.readUInt32LE(position + 20);
    const nameLength = buffer.readUInt16LE(position + 28);
    const extra = buffer.readUInt16LE(position + 30);
    const comment = buffer.readUInt16LE(position + 32);
    const local = buffer.readUInt32LE(position + 42);
    const name = buffer.toString('utf8', position + 46, position + 46 + nameLength);
    const dataStart = local + 30 + buffer.readUInt16LE(local + 26) + buffer.readUInt16LE(local + 28);
    const slice = buffer.subarray(dataStart, dataStart + packed);
    entries.push({ name, data: method === 8 ? inflateRawSync(slice) : Buffer.from(slice), deflate: method === 8 });
    position += 46 + nameLength + extra + comment;
  }
  return entries;
}

/** What an encrypted Office file looks like to a reader: an OLE compound file (not a ZIP) with the stream names of the encryption package. */
export function oleEncryptedStub() {
  const header = Buffer.alloc(512);
  Buffer.from([0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1]).copy(header, 0);
  header.writeUInt16LE(0x003e, 24); // minor version
  header.writeUInt16LE(0x0003, 26); // major version
  header.writeUInt16LE(0xfffe, 28); // byte order
  header.writeUInt16LE(9, 30); // sector shift 512
  header.writeUInt16LE(6, 32); // mini sector shift
  const names = Buffer.from('EncryptionInfo\0EncryptedPackage\0StrongEncryptionDataSpace\0', 'utf16le');
  const body = Buffer.alloc(1024, 0x5a);
  names.copy(body, 0);
  return Buffer.concat([header, body]);
}

// ---- PDF ------------------------------------------------------------------------------------------------------

const WIN_ANSI_EXTRA = new Map([[0x20ac, 0x80], [0x201a, 0x82], [0x0192, 0x83], [0x201e, 0x84], [0x2026, 0x85], [0x2020, 0x86], [0x2021, 0x87], [0x02c6, 0x88], [0x2030, 0x89], [0x0160, 0x8a], [0x2039, 0x8b], [0x0152, 0x8c], [0x017d, 0x8e], [0x2018, 0x91], [0x2019, 0x92], [0x201c, 0x93], [0x201d, 0x94], [0x2022, 0x95], [0x2013, 0x96], [0x2014, 0x97], [0x02dc, 0x98], [0x2122, 0x99], [0x0161, 0x9a], [0x203a, 0x9b], [0x0153, 0x9c], [0x017e, 0x9e], [0x0178, 0x9f]]);

/** The WinAnsi (cp1252) bytes of a text; throws on a character the standard fonts cannot show. */
export function winAnsi(text) {
  const bytes = [];
  for (const char of text) {
    const code = char.codePointAt(0);
    if (code < 0x80 || (code >= 0xa0 && code <= 0xff)) bytes.push(code);
    else if (WIN_ANSI_EXTRA.has(code)) bytes.push(WIN_ANSI_EXTRA.get(code));
    else throw new Error(`The character U+${code.toString(16)} (${char}) has no WinAnsi code: the PDF fixtures use the standard fonts.`);
  }
  return Buffer.from(bytes);
}

// Helvetica advance widths (1000 units per em) for ASCII 32..126; other characters use 556 (bold 5% wider). Used to wrap lines.
const HELV = [278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556, 1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778, 667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556, 333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556, 556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584];
export const textWidth = (text, size, bold = false) => [...text].reduce((sum, char) => { const code = char.codePointAt(0); return sum + (code >= 32 && code <= 126 ? HELV[code - 32] : 556); }, 0) * size / 1000 * (bold ? 1.05 : 1);

/** Wraps a text to a width in points (greedy, by words). */
export function wrapText(text, width, size, bold = false) {
  const lines = [];
  let line = '';
  for (const word of text.split(/\s+/).filter(Boolean)) {
    const candidate = line ? `${line} ${word}` : word;
    if (line && textWidth(candidate, size, bold) > width) { lines.push(line); line = word; } else line = candidate;
  }
  if (line) lines.push(line);
  return lines;
}

const pdfString = (bytes) => Buffer.concat([Buffer.from('('), Buffer.from([...bytes].flatMap((b) => (b === 0x28 || b === 0x29 || b === 0x5c ? [0x5c, b] : [b]))), Buffer.from(')')]);

function rc4(key, data) {
  const s = Uint8Array.from({ length: 256 }, (_, i) => i);
  let j = 0;
  for (let i = 0; i < 256; i++) { j = (j + s[i] + key[i % key.length]) & 255; [s[i], s[j]] = [s[j], s[i]]; }
  const out = Buffer.alloc(data.length);
  let a = 0;
  let b = 0;
  for (let n = 0; n < data.length; n++) { a = (a + 1) & 255; b = (b + s[a]) & 255; [s[a], s[b]] = [s[b], s[a]]; out[n] = data[n] ^ s[(s[a] + s[b]) & 255]; }
  return out;
}

const PDF_PAD = Buffer.from('28BF4E5E4E758A4164004E56FFFA01082E2E00B6D0683E802F0CA9FE6453697A', 'hex');
const md5 = (...parts) => createHash('md5').update(Buffer.concat(parts)).digest();
const padPassword = (password) => Buffer.concat([Buffer.from(password, 'latin1'), PDF_PAD]).subarray(0, 32);

/**
 * A PDF. `pages` is a list of { items: [{ x, y, size, text, bold? }], image?: { width, height, pixels } } (points, origin bottom left,
 * page 612 x 792). An `image` page draws a raw 8-bit grey image (no text layer, like a scan). `encrypt: { userPassword, ownerPassword }`
 * writes the standard security handler, revision 2 (RC4 40-bit): a reader that has no password cannot open it.
 */
export function pdf({ pages, encrypt = null }) {
  const objects = []; // index = object number - 1, value = function(key) -> Buffer parts
  const add = (build) => { objects.push(build); return objects.length; };
  const catalogId = add(() => Buffer.from('<< /Type /Catalog /Pages 2 0 R >>'));
  add(() => Buffer.from(`<< /Type /Pages /Kids [${pages.map((_, i) => `${5 + i * 3} 0 R`).join(' ')}] /Count ${pages.length} >>`));
  add(() => Buffer.from('<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>'));
  add(() => Buffer.from('<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>'));
  pages.forEach((page, index) => {
    const pageId = 5 + index * 3;
    const contentId = pageId + 1;
    const imageId = pageId + 2;
    add(() => Buffer.from(`<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R /F2 4 0 R >>${page.image ? ` /XObject << /Im1 ${imageId} 0 R >>` : ''} >> /Contents ${contentId} 0 R >>`));
    let content = '';
    if (page.image) content += 'q 400 0 0 400 106 200 cm /Im1 Do Q\n';
    const chunks = [];
    for (const item of page.items ?? []) {
      chunks.push(Buffer.from(`BT /${item.bold ? 'F2' : 'F1'} ${item.size} Tf ${item.x} ${item.y} Td `), pdfString(winAnsi(item.text)), Buffer.from(' Tj ET\n'));
    }
    const stream = Buffer.concat([Buffer.from(content), ...chunks]);
    add((key, number) => streamObject('<< ', stream, key, number));
    if (page.image) add((key, number) => streamObject(`<< /Type /XObject /Subtype /Image /Width ${page.image.width} /Height ${page.image.height} /ColorSpace /DeviceGray /BitsPerComponent 8 `, Buffer.from(page.image.pixels), key, number));
    else add(() => Buffer.from('null'));
  });
  function streamObject(prefix, data, key, number) {
    const body = key ? rc4(md5(key, Buffer.from([number & 255, (number >> 8) & 255, (number >> 16) & 255, 0, 0])).subarray(0, Math.min(key.length + 5, 16)), data) : data;
    return Buffer.concat([Buffer.from(`${prefix}/Length ${body.length} >>\nstream\n`), body, Buffer.from('\nendstream')]);
  }

  let key = null;
  let encryptId = null;
  const id = md5(Buffer.from('lari-rag-docs-fixture')); // fixed document id: reproducible
  if (encrypt) {
    const owner = padPassword(encrypt.ownerPassword ?? `${encrypt.userPassword}-owner`);
    const ownerKey = md5(owner).subarray(0, 5);
    const O = rc4(ownerKey, padPassword(encrypt.userPassword));
    const P = Buffer.alloc(4);
    P.writeInt32LE(-4, 0);
    key = md5(padPassword(encrypt.userPassword), O, P, id).subarray(0, 5);
    const U = rc4(key, PDF_PAD);
    encryptId = add(() => Buffer.from(`<< /Filter /Standard /V 1 /R 2 /O <${O.toString('hex')}> /U <${U.toString('hex')}> /P -4 >>`));
  }

  const parts = [Buffer.from('%PDF-1.4\n%\xe2\xe3\xcf\xd3\n', 'latin1')];
  const offsets = [];
  let length = parts[0].length;
  objects.forEach((build, index) => {
    const number = index + 1;
    const body = Buffer.concat([Buffer.from(`${number} 0 obj\n`), build(number === encryptId ? null : key, number), Buffer.from('\nendobj\n')]);
    offsets.push(length);
    parts.push(body);
    length += body.length;
  });
  const xref = [`xref\n0 ${objects.length + 1}\n0000000000 65535 f \n`, ...offsets.map((offset) => `${String(offset).padStart(10, '0')} 00000 n \n`)].join('');
  const trailer = `trailer\n<< /Size ${objects.length + 1} /Root ${catalogId} 0 R${encryptId ? ` /Encrypt ${encryptId} 0 R` : ''} /ID [<${id.toString('hex')}> <${id.toString('hex')}>] >>\nstartxref\n${length}\n%%EOF\n`;
  return Buffer.concat([...parts, Buffer.from(xref), Buffer.from(trailer)]);
}

/** A repeatable 8-bit grey pattern for an image-only page (a gradient with bars, like a scanned form). */
export function scanPixels(width = 96, height = 96) {
  const pixels = Buffer.alloc(width * height);
  for (let y = 0; y < height; y++) for (let x = 0; x < width; x++) pixels[y * width + x] = (y % 12 < 2 || x % 17 === 0) ? 30 : 200 - Math.floor((x + y) / 3);
  return pixels;
}

// ---- deterministic filler text -------------------------------------------------------------------------------

/** mulberry32: a tiny seeded generator, so the filler of a long document is the same on every run. */
export function seeded(seed) {
  let a = seed >>> 0;
  return () => { a = (a + 0x6d2b79f5) >>> 0; let t = a; t = Math.imul(t ^ (t >>> 15), t | 1); t ^= t + Math.imul(t ^ (t >>> 7), t | 61); return ((t ^ (t >>> 14)) >>> 0) / 4294967296; };
}

const SUBJECTS = ['The maintenance crew', 'Every shift supervisor', 'The night watch', 'A visiting inspector', 'The records clerk', 'The regional office', 'Each volunteer', 'The workshop team'];
const VERBS = ['inspects', 'logs', 'reviews', 'repairs', 'archives', 'measures', 'cleans', 'audits'];
const OBJECTS = ['the east gate', 'the supply shelves', 'the cooling pipes', 'the visitor ledger', 'the spare lamps', 'the loading ramp', 'the paint store', 'the rope lockers'];
const TIMES = ['every Monday', 'after each storm', 'before the morning briefing', 'twice a month', 'at the end of the season', 'whenever the log is full'];
const TAILS = ['and files a short note in the shared folder', 'and reports any delay to the duty officer', 'without interrupting the regular schedule', 'using the standard checklist of the site', 'while the other crews continue their rounds'];

/** `count` filler sentences (no checkable fact in them), the same for the same seed. */
export function filler(seed, count) {
  const random = seeded(seed);
  const pick = (list) => list[Math.floor(random() * list.length)];
  return Array.from({ length: count }, () => `${pick(SUBJECTS)} ${pick(VERBS)} ${pick(OBJECTS)} ${pick(TIMES)} ${pick(TAILS)}.`);
}

export const sha256 = (buffer) => createHash('sha256').update(buffer).digest('hex');

// ---- XLSX -----------------------------------------------------------------------------------------------------

const colName = (index) => String.fromCharCode(65 + index);

/**
 * A minimal but valid .xlsx. `sheets` is [{ name, rows, state, merges }] where rows is a list of rows and a row a list of cells (a string, a number
 * or null for a blank cell); `state` is 'hidden' or 'veryHidden' for a worksheet Excel does not show, `merges` a list of ranges ('A2:A3');
 * a sheet with no rows is an empty worksheet. Strings go through the shared string table, like Excel writes them.
 */
export function xlsx({ sheets }) {
  const shared = [];
  const sharedIndex = new Map();
  const stringId = (text) => {
    if (!sharedIndex.has(text)) { sharedIndex.set(text, shared.length); shared.push(text); }
    return sharedIndex.get(text);
  };
  const sheetXml = (sheet) => {
    const rows = sheet.rows.map((row, r) => `<row r="${r + 1}">${row.map((value, c) => (value === null ? '' : typeof value === 'number' ? `<c r="${colName(c)}${r + 1}"><v>${value}</v></c>` : `<c r="${colName(c)}${r + 1}" t="s"><v>${stringId(String(value))}</v></c>`)).join('')}</row>`).join('');
    return `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">${rows ? `<sheetData>${rows}</sheetData>` : '<sheetData/>'}${sheet.merges?.length ? `<mergeCells count="${sheet.merges.length}">${sheet.merges.map((ref) => `<mergeCell ref="${ref}"/>`).join('')}</mergeCells>` : ''}</worksheet>`;
  };
  const sheetParts = sheets.map((sheet, index) => ({ name: `xl/worksheets/sheet${index + 1}.xml`, data: sheetXml(sheet), deflate: true }));
  const sharedXml = `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" count="${shared.length}" uniqueCount="${shared.length}">${shared.map((text) => `<si><t xml:space="preserve">${escapeXml(text)}</t></si>`).join('')}</sst>`;
  const workbook = `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>${sheets.map((sheet, index) => `<sheet name="${escapeXml(sheet.name)}" sheetId="${index + 1}"${sheet.state ? ` state="${sheet.state}"` : ''} r:id="rIdSheet${index + 1}"/>`).join('')}</sheets></workbook>`;
  const rels = `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">${sheets.map((_, index) => `<Relationship Id="rIdSheet${index + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet${index + 1}.xml"/>`).join('')}<Relationship Id="rIdShared" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings" Target="sharedStrings.xml"/><Relationship Id="rIdStyles" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>`;
  const styles = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="1"><font><sz val="11"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/></cellXfs></styleSheet>';
  return zip([
    { name: '[Content_Types].xml', data: `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>${sheets.map((_, index) => `<Override PartName="/xl/worksheets/sheet${index + 1}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>`).join('')}<Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>`, deflate: true },
    { name: '_rels/.rels', data: '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>', deflate: true },
    { name: 'xl/workbook.xml', data: workbook, deflate: true },
    { name: 'xl/_rels/workbook.xml.rels', data: rels, deflate: true },
    ...sheetParts,
    { name: 'xl/sharedStrings.xml', data: sharedXml, deflate: true },
    { name: 'xl/styles.xml', data: styles, deflate: true }
  ]);
}
