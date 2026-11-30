← [Operations](index.md) · [Documentation home](../README.md)

# Document parsing and chunking fixtures

The `rag-docs` suite of the [real-world validation](real-world-validation.md) tests how the host parses and chunks Word and PDF files, with files built for the purpose. The generators are `scripts/real-tests/lib/doc-fixtures.mjs` (a ZIP, DOCX and PDF writer) and `scripts/real-tests/lib/doc-corpus.mjs` (the fixtures, their planted facts and their expectations). They use only Node built-ins, call no service, and the same call gives the same bytes (no timestamp, no random value; checked by `scripts/tests/real-tests-doc-fixtures.test.mjs`). Nothing binary is committed: the suite builds the files in memory when it runs and uploads them through the real routes.

Every fixture has a **description**, a short string sent with the upload (the `Description` field of `POST /api/admin/rag/collections/{id}/documents/upload`). The suite asserts that the document list returns it unchanged. Every fixture also plants **facts**: a sentence with a unique, made-up token (`PX-8841`, `BM-2041`, ...) and a question whose answer is that token, in exactly one file, with the section path and the PDF page the chunk of that fact must carry. A question can therefore be checked by document, by section, by page and by the token inside the retrieved chunk.

Run it:

```bash
node scripts/real-tests/run.mjs --suite rag-docs                            # real embeddings (the harness default: Google Gemini)
node scripts/real-tests/run.mjs --suite rag-docs --embedding-module local-echo   # offline hashed-word embeddings
node scripts/real-tests/run.mjs --scenario rag-docs.parse-fidelity          # no embedding needed
```

The structure, chunking and refusal scenarios need an embedding provider only to index the files, and give the same results with any provider. The retrieval gates (hit@k, the page and section of the hit, the format comparison scores) and the answers need **semantic embeddings**: with `local-echo` they are recorded as `requires-real-provider` and only the lexical checks run (the exact planted sentence finds its chunk). The collections are `lari-demo-tmp-rag-docs` and `lari-demo-tmp-rag-docs-cmp` and are deleted at the end of the run. Cost: about 50,000 embedding tokens for the two long files and the rest, entity extraction by the host's chat model if it is on, and three small answer runs.

## Word fixtures

| Fixture | What it is | What it validates | Expected outcome |
| --- | --- | --- | --- |
| `docx-plain` | Ten plain paragraphs, no headings (beekeeping notes), about 6.6 KB, two facts | Consecutive paragraphs are read as one block; no section path; a long block is split at word boundaries; the file used for the chunking policy comparison | 4 chunks at the default budget, none over 500 tokens, no `sectionPath`; 150 tokens with overlap 20 give more chunks, each within 150 tokens |
| `docx-headings` | Heading 1, 2 and 3 hierarchy (harbour pilot handbook), four facts, one per leaf section | Heading styles become `#` lines; the section path is the heading stack; a heading starts a chunk | the chunk of each fact has the path `Harbour Pilot Handbook > Arrival procedures > Radio contact` and so on |
| `docx-lists` | A nested bulleted list and a numbered list (laboratory safety), two facts | A bulleted list is read as `- ` lines and a numbered list as `1.`, `2.`; a nested item is indented two spaces per level | every item present in order; the numbered items carry their numbers; the nesting is indented; the lists sit in one chunk |
| `docx-table` | A table with a spanned header cell and vertically merged cells, numeric cells with separators, a cell with a pipe (regional sales), two facts | Cells and numbers survive; the pipe is escaped; the rows of a small table stay in one chunk | every row line `\| Recife \| 1,204.10 \| ... \|` is whole in one chunk |
| `docx-table-long` | One table of 120 rows (zone revenue), two facts | A table longer than the chunk budget | rows stay whole across chunks (see [Parsing and chunking behaviour](real-world-validation.md#parsing-and-chunking-behaviour)) |
| `docx-links-styles` | Two hyperlinks and bold, italic and underlined runs (observatory), two facts | A link is read as `[text](url)`; emphasis adds no markers and no gaps | `[observatory booking portal](https://bookings.example.org/obs-7741)` in the text, no `**` |
| `docx-header-footer-notes` | A page header, a page footer, a footnote and a review comment (archive retention rules); one fact in the body, one only in the footnote | The body, the footnote (marker `[^1]` and a `Footnotes` section) and the header and footer (under `Headers and footers`) are read | the footnote fact and the header and footer marks are in the text and each sits in a chunk of its own section (`Footnotes`, `Headers and footers`); the body fact keeps its own section path; the review comment is in no chunk (comments are off by default) |
| `docx-unicode` | Portuguese (Brazil) accents, symbols and an emoji, in headings and body (`docx-unicode`, two facts) | Accents and symbols survive byte for byte; the emoji is not split; an accented heading keeps its characters in the section path | no `U+FFFD`, no `Ã§`; the facts are found by accented tokens |
| `docx-long` | 34 chapters, about 88,000 characters (30+ pages), three facts in chapters 3, 12 and 29 | Chunk count follows the length; every chapter heading starts a chunk; splits fall on word boundaries | about 100 chunks, none over 500 tokens, no chunk starts or ends inside a word |
| `docx-tiny` | One sentence, one fact | Near-empty: exactly one chunk | 1 chunk |
| `docx-empty` | A body with one empty paragraph | An empty document is refused, never indexed as zero chunks | HTTP 400 with a message that says there is no text, no document left behind |

## PDF fixtures

| Fixture | What it is | What it validates | Expected outcome |
| --- | --- | --- | --- |
| `pdf-single-column` | Three pages, one column, a title and two heading sizes (lighthouse manual), one fact per page | Text read top to bottom; heading levels inferred from the font size; `pageStart` and `pageEnd` on every chunk | `# Lighthouse Maintenance Manual`, `## Lamp replacement`...; each fact chunk on its page and in its section |
| `pdf-two-column` | One page in two columns under a title (glacier bulletin), one fact in each column | Reading order of columns: the parser reads line by line across the columns (documented heuristic), so they interleave | the columns are not contiguous in the text; both planted tokens are whole |
| `pdf-table` | Page 1: a paragraph, a timetable with single-word cells, a closing note; page 2: a fleet list with multi-word cells (four facts) | A block of aligned single-word columns is read as a table and stays where it is on the page; multi-word cells are not detected (documented heuristic) | `\| R-47 \| 09:05 \| 10:35 \| 80 \| 22.75 \|` between the intro and the closing note (see [Parsing and chunking behaviour](real-world-validation.md#parsing-and-chunking-behaviour)) |
| `pdf-multipage-headers` | Twelve pages with a running header and a numbered footer on every page, one heading per page (fleet quarterly review), facts on pages 3, 7 and 11 | Page numbers; repeated headers and footers are kept as text (no stripping is documented); a header is not a heading | the header appears 12 times; each heading starts a chunk; the fact chunks cover their pages |
| `pdf-unicode` | One page with Portuguese accents and WinAnsi symbols (euro, trademark, copyright, curly quotes, dash) | Accents and symbols in the text layer | no `U+FFFD`, the accented heading is the section path |
| `pdf-long` | 34 pages, one chapter per page with a footer, facts on pages 9, 22 and 33 | Chunk count and page fields over a long file | about 100 chunks, none over 500 tokens, pages never go backwards |
| `pdf-scanned` | One page that holds only an image (a scan), no text layer | Documented: a scan without a text layer yields no text; OCR needs the optional `tesseract` module | refused (HTTP 400) with a message that says there is no text, or a Failed document; never indexed with zero chunks |

## Refusals

Each of these is uploaded through the upload route; the first five are also sent to the preview and parse routes. The documented answer is HTTP 400 with `{ "code": "document_malformed", "message": ... }`, a message without a stack trace, type name, library name or path, and no document left behind.

| Fixture | What it is |
| --- | --- |
| `docx-truncated` | A Word file cut at 55 percent (no central directory) |
| `docx-not-a-zip` | A text file named `.docx` |
| `docx-encrypted` | A password-protected Word file as a reader sees it: an OLE compound file with the `EncryptionInfo` and `EncryptedPackage` streams. A stub with the right signature, not a real encrypted document |
| `docx-zip-bomb` | A package with a 2 MiB part that deflates to a few kilobytes (ratio above 200:1; the ZIP guard refuses it) |
| `docx-actually-pdf`, `pdf-actually-docx` | The bytes of the other format under the extension: the declared type is not trusted |
| `pdf-garbage` | A PDF header followed by noise |
| `pdf-not-a-pdf` | A text file named `.pdf` |
| `pdf-encrypted` | A PDF with a user password (standard security handler, RC4 40-bit; the password is `lari-fixture-pw` and is never sent) |

Also checked in `rag-docs.refusals`: a Word file declared with an unknown content type is accepted (the content type is not used to validate), a `.doc` file is refused with `400`, an upload without a file is `400` "Select a file.", a 26 MiB upload is refused (`413`), and a batch with one malformed file imports nothing.

## The same content in three formats

`cmp-docx`, `cmp-pdf` and `cmp-md` hold one visitor-centre handbook (a title, three sections, three facts) in Word, PDF and Markdown, in their own collection. They must give the same chunk count, the same section paths and, for Word and Markdown, the same chunk text; the PDF differs only by its page footer and carries page 1. With semantic embeddings every fact must be retrieved from every format and the scores of the three copies of a fact stay within 0.1.

## Scenarios

| Scenario | What it checks |
| --- | --- |
| `rag-docs.parse-fidelity` | `POST /api/fileupload/parse` on eleven fixtures: ordered snippets of the extracted text, heading lines, special characters, the footnote, header and footer sections, the comment that stays out, list numbers, the merged table cells, the page count, the two-column order, the repeated header, the table position. Rate limited (10 per minute), so it takes about a minute |
| `rag-docs.ingest-structure` | Every fixture uploaded with its description: Ready, description, file name, content type and size stored, chunk count in range, chunk route readable, character ranges, `pageStart`/`pageEnd` of every PDF chunk and none for Word, the section path and page of each fact chunk |
| `rag-docs.chunking-quality` | Size within 500 tokens, overlap, no cut inside a word, planted sentences whole, counts proportional to length, lists and table rows together |
| `rag-docs.chunking-policy` | Preview and re-ingest with 150 tokens and overlap 20 against the default, re-ingest idempotent (same id, same texts, no duplicate chunk), the same content is `409`, the default put back |
| `rag-docs.refusals` | The refusals above, with their status, code and message |
| `rag-docs.retrieval` | A question per planted fact: hit@1 and hit@5 by document, the chunk with the token, the section and page of the hit, the metadata of a citation; the footnote, header and footer text is searchable and the review comment is not |
| `rag-docs.format-comparison` | The trio in a second collection |
| `rag-docs.other-formats` | The formats outside Word and PDF, generated by `scripts/real-tests/lib/format-corpus.mjs`: a workbook of three worksheets (the middle one empty), a second workbook with a hidden first worksheet and a merged cell (`xlsx-hidden`), CSV, JSON, HTML and text with a byte-order mark. Parse route: the sheet headings and table header row, the empty sheet absent, the hidden sheet absent and the merged cell repeated on its second row, the source text of CSV, JSON and HTML kept as written, the byte-order mark not part of the text. Ingest: the page of a workbook chunk is its worksheet number (the empty worksheet keeps its number, so the third sheet is page 3; the hidden worksheet keeps its number too, so the roster of `xlsx-hidden` is page 2), the section path is the worksheet name, a format without pages has none. Refusals: a truncated workbook and a non-ZIP `.xlsx` are `400` `document_malformed`, `.xlsm` and `.pptx` are plain `400`. It uses the main document collection, so run alone it indexes the whole main corpus first (the 50,000 embedding tokens above); the documents it adds are deleted again |
| `rag-docs.answers` | Three answer runs (a Word section, a PDF page, a PDF section): the fact, the document title and the page are in the answer |

## Parsing and chunking behaviour

See [Real-world validation](real-world-validation.md#parsing-and-chunking-behaviour).
