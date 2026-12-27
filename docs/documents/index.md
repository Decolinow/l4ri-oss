← [Documentation home](../README.md)

# Documents and Tesseract OCR

`Lari.AI.Documents` registers the built-in parsers, content extractor, and chunkers. OCR is an optional adapter: `Lari.AI.Ocr.Tesseract` implements the Core `IOcrService` port and extracts text from `image/*` attachments returned by a document parser.

## Formats and extraction paths

`DocumentParsingProvider` parses and flattens structured parser output; it does not chunk. `DocumentParserFactory` recognizes:

| Extensions | Built-in parser | Output |
| --- | --- | --- |
| `.pdf` | `PdfParser` | Text blocks, headings (font size and the document outline), tables, link targets, filled form fields, document properties as metadata, and extractable image attachments. |
| `.docx` | `DocxParser` | Paragraphs, headings, ordered and nested lists, tables (merged and nested cells), hyperlinks, fields, content controls, text boxes, footnotes and endnotes, headers and footers, tracked insertions, document properties, and image-part attachments. Comments on request. |
| `.xlsx`, `.xls` | `ExcelParser` | One heading and table per non-empty visible worksheet, cells in their displayed format; for `.xlsx` also chart titles and series, named ranges, images and document properties, and cell comments on request. |
| `.pptx` | `PptxParser` | A `Slide N` heading per slide (the page is the slide number) with the text of its shapes and table cells and its speaker notes; up to 100 slide images become attachments. Hidden slides are left out. |
| `.png`, `.jpg`, `.jpeg` | `ImageParser` | No text of its own: the image is the one attachment, so text comes only from OCR. Bytes that are not PNG or JPEG are refused. |
| `.txt`, `.md`, `.markdown` | `TextParser` | Text; Markdown gets a basic heading, list, quote, code, and table block parse when this parser is called directly. |

Web file upload and RAG document upload/preview/import routes use `IDocumentContentExtractor`, not the parser factory directly. Its default implementation reads `.txt`, `.md`, `.csv`, and `.json` as text without structured parsing (a BOM decides the encoding, otherwise strict UTF-8, otherwise Windows-1252, recorded in `metadata["encoding"]`); CSV/JSON remain their original text. `.html` and `.htm` are parsed by `HtmlParser` into visible text (no scripts, styles or navigation; character references decoded; headings, lists, tables and code kept). Other extensions are delegated to `DocumentParsingProvider`. As a result, these routes accept `.pdf`, `.docx`, `.xlsx`, `.xls`, `.pptx`, `.png`, `.jpg`, `.jpeg`, `.txt`, `.md`, `.markdown`, `.csv`, `.json`, and `.html`; `.doc` and `.xlsm` are not built in. The default RAG batch-import allowlist is `.txt`, `.md`, `.csv`, `.json`, `.html`, `.pdf`, `.docx`, `.xlsx`, `.pptx`, `.png`, `.jpg`, and `.jpeg`, so it excludes `.xls` and `.markdown` despite single-file support; tenant import settings can change the list.

`POST /api/fileupload/parse`, RAG upload/preview, and RAG batch import all use the content extractor. The upload endpoint stores the original and a readable extracted-text copy; RAG management chunks the extracted text during indexing. Single-file parse/upload/preview requests are limited to 25 MiB. Batch RAG import has a 300 MiB request limit plus tenant defaults of 10 files per batch and 25 MiB per file. See the [API reference](../api/index.md#file-upload-apifileupload) and [host API route table](../web/host-api.md#endpoint-contract).

`DocumentParserFactory` is a fixed built-in map; `AddLariDocumentServices` does not automatically add arbitrary `IDocumentParser` registrations to the Web upload extractor. A host that needs another upload format must replace `IDocumentContentExtractor` or provide its own extraction route. Direct callers of `DefaultImportDocumentsService` that submit unextracted `RagImportItem` values use the registered parser sequence instead.

### Parser behavior and limits

The file-name extension selects the extraction path; `contentType` is passed to the extractor but is not used to validate the file contents. PDF extraction reads text already present in the PDF and extracts supported embedded images. Heading levels are inferred from font-size ratios and tables from repeated column positions, so the resulting order and structure are heuristic rather than a faithful page layout. Each page is read top to bottom and, inside a line, left to right; a page with two columns of prose is read one column at a time. PDF pages are not rendered into images.

Text rendered by the parsers, and the table and list text the Markdown-aware chunker builds from blocks, uses LF as its line break on every platform (it does not follow `Environment.NewLine`). The Markdown-aware chunker splits text into paragraphs on a blank line, that is two line breaks in a row, each LF or CRLF, so a file saved with Windows line endings chunks like the same file saved with LF; the `charStart` and `charEnd` of a chunk are offsets into the text as given, carriage returns included.

CSV, JSON, HTML, and the plain-text extensions above bypass the structured parsers and retain their source text. What each structured parser reads, and what it leaves out, is listed next; the parse options below change the choices that are not obvious.

**Word (`.docx`).** The reader walks the body in order and reads:

- Heading styles by id, by name ("Heading 2", localized names resolved through the style chain) and by outline level.
- Bulleted and numbered lists with their nesting: a numbered list renders as `1.`, `2.`, starting at the number Word starts at, and a nested item is indented two spaces per level. `ListBlock` has two additive members for this, `Levels` and `StartAt`; a list without them renders as before.
- Tables, with a merged cell (`gridSpan`) padded with empty cells, a vertically merged cell repeating its value down the span, several paragraphs of a cell joined with a space, and a nested table written inside its cell as `(nested table: a / b; c / d)`.
- Hyperlinks as `[text](url)`, the displayed result of fields, content controls (block and inline), smart tags, text boxes (a `[Text box]` block after the paragraph that anchors it; the fallback copy of a drawing is not read twice), and tabs and line breaks as word separators.
- Insertions of tracked changes (deletions are dropped), footnotes and endnotes (a marker `[^1]` or `[^e1]` in the text and a `Footnotes` or `Endnotes` section after the body), and the headers and footers of every section, each distinct text once under a `Headers and footers` section (page-number fields are dropped).
- Document properties (title, author, subject, keywords, description, last modified by, category, created, modified) as metadata, when the file has any.

The note, header, footer and comment sections are level 1 headings placed after the body, so a chunk of body text never mixes with them and the section path of the body is unchanged. Hidden text (`vanish`) and tracked deletions are not read by default. Not read: the text of a shape other than a text box, SmartArt, equations as text, revision history, and the layout of a page (there are no page numbers for Word).

**Excel (`.xlsx`, `.xls`).** Each visible, non-empty worksheet becomes a heading and a table; the first non-empty row is the header, blank rows and empty trailing columns are dropped, and a worksheet keeps its 1-based number as its page even when an earlier one is hidden or empty. Cells are rendered the way the workbook shows them, with the invariant culture so that the text does not depend on the machine: dates and times by their format, numbers by their format (fixed decimals, thousands separator, percent, currency, scientific), General with at most 15 significant digits, booleans as `TRUE` and `FALSE`, errors as `#DIV/0!`. A merged range repeats its value down the cells of its first column, so every row of a grouped table keeps its label. For `.xlsx` the reader also adds after the table of a sheet a `[Chart]` line for each chart with its title, series and axis titles, and, only with `IncludeComments`, a `Cell comments:` list (threaded comments are read through their legacy copy); it adds the workbook's defined names as a `Named ranges` table (no page), image attachments, and the document properties as metadata. Hidden and very hidden worksheets are skipped by default. A formula is read as the value Excel last calculated and saved, not as the formula; a workbook written by a program that never calculated has empty formula cells. The `.xls` binary format has no comments, charts, names or images in this reader.

**PDF (`.pdf`).** The text layer is read page by page with the heuristics described above, and the reader adds the document information (title, author, subject, keywords, creator, producer, created, modified) as metadata next to `pages`; an outline (bookmark) entry makes the line it points to a heading of the entry's depth, even in body-size type, matched by page and title and used once; a link annotation turns the covered words, in text and in a table cell, into `[text](url)`; filled form fields are read under a `Form fields` section (empty fields are skipped); and a word cut by a hyphen at the end of a line is joined with its continuation when a lowercase letter precedes the hyphen and the next line starts in lowercase, or when the hyphen is a soft hyphen. The join is a heuristic and has a known false join: a compound word that happens to break at its own hyphen (`well-` then `known`) is joined as `wellknown`. Digits and capitalized words are never joined (`ISO-` then `27001` keeps the hyphen). A page with two columns of prose is read left column first, between the lines that run across both columns; the detection is a heuristic (both sides need at least four full lines of running text, so tables keep their rows). The file is read on a thread-pool thread, and a stream that cannot seek is first copied into memory. Pages and images past the limits of `PdfParseOptions` are left out, and a paragraph in the text says so. Not read: the reading order of a page with three or more columns, and a scanned page without a text layer.

DOCX and PPTX are checked by `ZipBombGuard`; Excel input is checked when its bytes have a ZIP signature, even when the filename has another extension. The default limits are:

| ZIP archive limit | Default |
| --- | ---: |
| Entries | 5,000 |
| Inflated size of one entry | 200 MiB |
| Inflated size of the whole archive | 500 MiB |
| Inflated-to-compressed ratio for one entry | 200:1 |

The guard inflates each entry and counts produced bytes, rather than trusting only the ZIP directory's declared sizes. These are decompression limits, separate from the HTTP upload limits above. The guard requires a seekable stream; Excel buffers non-seekable input before checking it, while a direct DOCX parser call with a non-seekable stream fails with `NotSupportedException`.

An input the parsers cannot read (a ZIP-guard rejection, a non-ZIP `.docx`, a valid ZIP that is not an Office file, a corrupt workbook or PDF) is reported as one stable client error. For `.docx`, `.xlsx`, `.xls`, `.pptx` and `.pdf`, `DocumentParsingProvider` converts any parser failure other than cancellation, `NotSupportedException` and `ArgumentException` into `InvalidDataException` (the original exception stays as the inner exception, its text is not returned to the client). `POST /api/fileupload/parse`, RAG upload, RAG preview and RAG batch import answer `400` with `{ "code": "document_malformed", "message": ... }`; a batch import names the file (`The file 'x.docx' could not be read: ...`) and imports nothing. Other faults keep their mapping (preview answers `503` for an `InvalidOperationException`). An OCR failure on one image does not fail the request. See the [API reference](../api/index.md#rag-document-upload-errors).

### Parse options

The defaults are conservative: the output of a file without the features listed above is what the parsers always returned. Each option type is an immutable record with the defaults shown. Pass it to the parser, pass it to `DocumentParserFactory`, or register it in the container before `AddLariDocumentServices()`; the factory and the parsers take the registered instance when there is one.

| Option | Default | Meaning |
| --- | --- | --- |
| `DocxParseOptions.IncludeTrackedDeletions` | `false` | Read the text of tracked deletions as well as the insertions. |
| `DocxParseOptions.IncludeHiddenText` | `false` | Read runs and paragraphs marked hidden. |
| `DocxParseOptions.IncludeComments` | `false` | Add `[^c1]` markers and a `Comments` section with author, date and the commented text. Review notes are not content of the document. |
| `DocxParseOptions.IncludeHeadersAndFooters` | `true` | Add the `Headers and footers` section. Set `false` for the body only. |
| `ExcelParseOptions.IncludeHiddenSheets` | `false` | Read hidden and very hidden worksheets. |
| `ExcelParseOptions.IncludeComments` | `false` | Read the cell comments of an `.xlsx` (cell, header, value, text and author) as a list after the table of the sheet. Working notes of reviewers are not data of the sheet. |
| `PdfParseOptions.RemoveRepeatedHeadersAndFooters` | `false` | Drop the first or last two lines of a page that repeat, with digits ignored, on at least 60 percent of the pages (at least three pages). Off by default because a running header can be the only place that names the chapter. |
| `PdfParseOptions.IncludeAnnotations` | `false` | Add an `Annotations` section with the text of sticky notes and markup comments and their page. |
| `PdfParseOptions.MaxPages` | `2000` | Pages read. A value below 1 turns the limit off. |
| `PdfParseOptions.MaxImages` | `200` | Images kept as attachments. A value below 1 turns the limit off. |
| `PdfParseOptions.MaxImageBytes` | 64 MiB | Bytes of the kept images together; an image with more pixels than this number is not decoded. A value below 1 turns the limit off. |

```csharp
builder.Services.AddSingleton(new DocxParseOptions { IncludeComments = true });
builder.Services.AddSingleton(new PdfParseOptions { RemoveRepeatedHeadersAndFooters = true });
builder.Services.AddLariDocumentServices();
```

Without any option the extractors behave as follows: Word reads inserted text, tabs and line breaks separate words, ordered lists render as `1.` and nested lists are indented, a table with merged cells keeps its columns aligned, footnotes, endnotes, headers and footers are added, and hidden text is not read; Excel drops blank rows and empty trailing columns, skips hidden sheets, formats numbers and dates the way the workbook displays them and adds charts, names and images; PDF returns metadata keys, outline headings, links and form fields, and joins hyphenated line ends. A stored document keeps its extracted text until it is indexed again.

## Register the services

Register the document services and, when OCR is needed, the Tesseract adapter in the host's dependency-injection container. Set `DataPath` to the deployed Tesseract language-data directory; the default is `./tessdata`. `Language` defaults to `eng` and must match the language data installed by the application.

```csharp
using System.IO;
using Lari.AI.Documents;
using Lari.AI.Ocr.Tesseract;

builder.Services.AddLariDocumentServices();
builder.Services.AddLariTesseractOcr(options =>
{
    options.DataPath = Path.Combine(AppContext.BaseDirectory, "tessdata");
    options.Language = "eng";
});
```

The application must deploy the matching Tesseract native runtime and trained data with its host. The adapter creates one engine per service instance and serializes recognition calls because the engine is not thread-safe. It trims the recognized text before returning it. The parser pipeline only OCRs image attachments emitted by a parser; it does not render each PDF page for OCR. An image whose recognition fails is skipped with a warning and the text of the others is kept (`ocr = partial` in the metadata).

OCR needs both the adapter and tenant enablement. Without `AddLariTesseractOcr`, `DocumentParsingProvider` still parses supported formats but leaves image attachments without OCR text and performs no module lookup. With the adapter registered, the extraction routes (`POST /api/fileupload/parse`, RAG upload, RAG preview and RAG batch import, which reads each file through the same extractor) call the tenant-aware `IDocumentContentExtractor.ExtractAsync(tenantId, ...)` overload and run OCR only when the `tesseract` module is enabled for that tenant. Tenants start with every module disabled, so a tenant that has not enabled `tesseract` gets text-only extraction: the request still succeeds, no OCR text is added, the result metadata carries `ocr = skipped_module_disabled` (`/api/fileupload/parse` returns it as `metadata.ocr`) and a debug log line records the skip. Enabling the module for one tenant does not enable it for another, and a disabled tenant never reaches `IOcrService`. A caller that uses the overloads without a tenant (`IDocumentContentExtractor.ExtractAsync` without a tenant, `DocumentParsingProvider.ParseAsync(string)` and `ParseAsync(Stream, string, CancellationToken)`) never gets OCR: no tenant means no module can be checked, so the image attachments are left without text and the result metadata carries `ocr = skipped_no_tenant`. The same holds for a tenant id that is given but blank. A host without an `IModuleEnablementStore` that passes a tenant keeps OCR on whenever `IOcrService` is registered, because the modules cannot be checked. `DefaultImportDocumentsService` does not use the OCR-aware extractor and stays text-only. Tesseract setup and native files are deployment responsibilities; the framework package does not download or provision them.

When the engine reads an image poorly (empty, failed or below `DocumentOcrOptions.MinConfidence`, 0.65) and an `IOcrFallbackService` is registered, that service reads the image instead. The runtime's implementation asks the tenant's vision model, under its spend limits. Images under `MinFallbackImageBytes` (8192) are not sent, and at most `MaxFallbackImages` (10) images of one document are. These values have no configuration key: to change them, register a `DocumentOcrOptions` instance in dependency injection. A failed fallback keeps the local reading.

`AddLariDocumentServices()` registers `DocumentParserFactory` (singleton), the four parsers as `IDocumentParser`, `DocumentParsingProvider` and `IDocumentContentExtractor` (transient), `ITextChunker` (mapped to `MarkdownAwareChunker`), `SemanticSimilarityChunker`, `IChunkerFactory`, and the `documents` module descriptor (category `DocumentParsing`). `AddLariTesseractOcr()` registers `IOcrService` as a singleton and the `tesseract` descriptor (category `Ocr`). The Tesseract engine is created in the `TesseractOcrService` constructor, and `DocumentParsingProvider` asks the container for `IOcrService` each time it is created. With the adapter registered but `DataPath` or the language file missing, the engine construction therefore fails when the first `DocumentParsingProvider` (or the extractor that depends on it) is resolved, not only when an image is recognized.

The `tesseract` descriptor text states that document extraction runs OCR only for tenants that enabled the module, and extraction enforces it. `DocumentParsingProvider` receives the optional `IModuleEnablementStore` (resolved by `AddLariDocumentServices` with `GetService`) and reads the `tesseract` record per tenant.

## Vision fallback for poor OCR

When the local engine reads an image poorly (nothing, a failure, or a confidence below the minimum) the provider asks the `IOcrFallbackService` port, if one is registered. The agent runtime registers `VisionOcrFallbackService`, which sends the image to the tenant's vision model under the same spend limits and usage ledger as other image analysis, so a document image can leave the host for a model provider. It runs only where OCR runs (engine composed, `tesseract` enabled for the tenant). `IOcrService.RecognizeAsync` reports the confidence, the confidence of each line (`OcrRecognition.Lines`) and whether the image had to be turned (`QuarterTurns`). The OCR text always says it was read from an image. A warning is added only for an unsure reading: lines below `MinConfidence` (listed with their confidence, counted in `ocrLowConfidenceLines`), a turned image, a transcription by the fallback, or uncertain values. The result metadata carries `ocrFallbackImages` (images read by the fallback) and `ocr = partial` (some images could not be read).

Register a `DocumentOcrOptions` instance to change the limits:

| Option (`DocumentOcrOptions`) | Default | Meaning |
| --- | --- | --- |
| `MinConfidence` | `0.65` | A local reading below this confidence (0 to 1) is poor. |
| `MinFallbackImageBytes` | 8 KiB | Smaller images are never sent to the fallback. |
| `MaxFallbackImages` | `10` | Images of one document sent to the fallback; `0` turns it off. |

## Configuration reference

| Option (`TesseractOptions`) | Default | Meaning |
| --- | --- | --- |
| `DataPath` | `./tessdata` | Directory with the Tesseract trained data. |
| `Language` | `eng` | Language code; the data file must exist in `DataPath`. |

Neither package reads `Modules:documents:*` or `Modules:tesseract:*` parameters: both descriptors declare none, and `TesseractOptions` is bound only from the `Action<TesseractOptions>` overload of `AddLariTesseractOcr`. The ZIP limits in the table above have no configuration key: the DOCX and Excel parsers always call the guard with `ZipBombLimits.Default`.

### Source locations: pages and character offsets

Each parser records where a block came from on `Block.Location` (a `SourceSpan`: optional 1-based `Page`, `CharStart` inclusive, `CharEnd` exclusive). The range is an offset into the extracted text, the Markdown rendering that `ParseAsync` returns and that a host stores as the document content. `DocumentContent.PageSpans` lists contiguous spans over that text, one per page run, for formats that have pages:

| Format | Page | Character range |
| --- | --- | --- |
| `.pdf` (text layer) | The source page number; a blank page does not shift the numbering. | Yes |
| `.xlsx`, `.xls` | The 1-based worksheet index (an empty worksheet keeps its number). | Yes |
| `.docx`, `.md`, `.markdown` through `TextParser` | None: Word has no reliable page boundaries without rendering. | Yes |
| `.txt`, `.csv`, `.json`, and Markdown read by the default extractor | None | Yes, from the chunker (below) |
| `.html` and `.htm` parsed by `HtmlParser` | Headings, paragraphs, lists, tables, code, quotes | Yes, from the chunker (below) |

A `.pptx` block has its slide number as the page. A PDF paragraph is only continued on the same page: text that runs over a page break starts a new paragraph, so a paragraph never belongs to two pages. OCR text from embedded images is appended after the parsed text and has no page.

The chunker carries the location into the chunk metadata with the well-known keys `pageStart`, `pageEnd` (integers, equal for a chunk inside one page, absent for formats without pages), `charStart` and `charEnd` (integers, offsets into the stored document content). The existing keys `sectionPath` and `blockTypes` are unchanged. `sectionPath` is the heading stack of the chunk (`A > B` for a heading `B` under `A`) and is recorded for every route that chunks with the Markdown-aware strategy, including the upload and import routes: the extracted text of a Word document, a workbook, a PDF or a Markdown file carries its headings as `#` lines, the chunker reads them, and a new heading starts a new chunk so that a chunk belongs to one section. A document without headings has no `sectionPath` and no error. Plain text that has lines starting with `#` and a space is read the same way. The range covers the chunk's own blocks and excludes overlap text copied from the previous chunk; a part of a paragraph that was split to fit the token budget reports its exact range, and any other split block reports the range of the whole block. When RAG management indexes a document, it stores the page spans on `RagDocumentRecord.PageSpans` (the upload and import routes pass `DocumentContent.PageSpans` in `SaveRagDocumentCommand.PageSpans`) and the ingestion runner maps each chunk's range to its pages, so a restart or a retry records the same pages. Updating the content replaces the spans; updating only the metadata keeps them. Chunks and documents stored before these keys existed have none of them and keep working: no page is shown for them until the document is indexed again.

Limits:

- A scanned PDF without a text layer yields no text and therefore no pages. The OCR limit is unchanged; page rendering for OCR is not part of this feature.
- The semantic chunking strategy does not record locations (like it does not record `sectionPath`).
- An upload that goes through the chunking preview (`previewId`) indexes the cached extracted text, which carries no page spans, so its chunks get character ranges but no pages. Upload without a preview to record pages.
- Pages are the page numbers of the source file in order; printed page labels (roman numerals, section numbering) are not read.
- The keyword and entity-graph backends of `Lari.AI.Graph.Neo4j` rebuild hit metadata from fixed columns (document id, chunk index, section path and block type), so a hit found only by one of them has no page or offset (a vector hit, or the in-memory keyword backend, keeps them).

## Security and limitations

Parsed documents are untrusted input: run the host with bounded request sizes and treat extracted text as untrusted before it reaches a model. OCR runs in-process on native code and only for tenants that enabled the `tesseract` module; the engine serializes calls, so OCR-heavy workloads should be scaled by process, not by thread. The module ids are `documents` and `tesseract`. Chunking occurs downstream during RAG indexing; see [RAG chunking strategies](../rag/index.md#chunking-strategies) for the strategies, estimate, and route-specific defaults. `Lari.AI.Documents.Tests` builds small Word, Excel and PDF files in code and covers what each parser reads (Word inline content, lists, tables, notes, headers and footers, comments and properties; Excel value formats, merges, hidden sheets, comments, charts and names; PDF properties, outline, links, forms, hyphenation and the options) and the registration of the options, as well as PDF text/page metadata, source locations (`SourceLocationTests`: pages, blank pages, chunks over one and two pages, character ranges), ZIP guard limits (including ZIP content under a different filename), structured block formatting, and chunking. `Lari.AI.Ocr.Tesseract.Tests` uses a substitute recognizer to check serialization and trimming; it does not load native Tesseract or language data. The extractor's malformed-input conversion is covered by `DefaultDocumentContentExtractorErrorTests`, the `400` mapping by `RagAdminControllerDocumentErrorTests` and the `CoreApiMalformedDocumentJourneyTests` journey. Parser-to-OCR dispatch and tenant enablement (enabled, disabled, unregistered, no tenant on each overload, blank tenant, no store) are covered by `DocumentParsingProviderOcrTests` with a fake `IOcrService`, the descriptor by `TesseractModuleDescriptorTests`, the tenant hand-off of RAG preview by `RagDocumentPreviewServiceTests` and the cross-tenant difference on `/api/fileupload/parse` by `CoreApiUploadOcrTenantTests`. No dedicated tests were found for the extractor's format matrix, and a run with the native Tesseract runtime and trained data has not been performed, so this is not an end-to-end OCR verification.

The [document Q&A example](../examples/document-qa.md) shows the whole path (Word, PDF, workbook and an image read by OCR, chunking, indexing, answers with page and chunk citations that a checker verifies) offline, with the limits listed. The [LGPD scan example](../examples/lgpd-scan.md) runs parsing, OCR on images embedded in Word files, chunking and a typed-tool agent offline on synthetic documents, and states the privacy consequences of sending extracted text to a model.

Consume the packages from the source solution or a [local package feed](../local-package-feed.md) until a release feed exists.
