← [Examples](index.md) · [Documentation home](../README.md)

# Document question answering with OCR and citations

A console example of the whole document path: a Word handbook, a PDF, a workbook and an image of a price table are parsed, the image is read by OCR when the tenant enabled it, the text is chunked and indexed, and an agent answers questions with two-stage retrieval and cites where each answer came from. A checker then verifies that every citation points to a passage a tool really returned. It runs offline on synthetic documents of a fictional company, and it states the limits of the document path honestly: where a citation can name a page and where it cannot. It follows [the support agent example](support-agent.md), which shows retrieval over clean text; this one adds binary documents, OCR and citation checking.

## What it shows

- **Extraction.** `IDocumentContentExtractor.ExtractAsync(tenantId, stream, fileName, contentType, ct)` (the tenant-aware overload) reads `.docx`, `.pdf` and `.xlsx`. OCR runs on images the parser extracts only when the `tesseract` module is enabled for the tenant; otherwise the result metadata carries `ocr = skipped_module_disabled` ([documents guide](../documents/index.md)). The run extracts the image document for a tenant without the module and for one with it, side by side.
- **Indexing.** The shared ingest helper `SampleIngest` (in `Lari.Samples.Common`) creates the collection through `IRagManagementService` and imports each file with `IImportDocumentsService`, passing the page spans the extractor reported, so chunks of PDFs and workbooks carry `pageStart` and `pageEnd`.
- **Chunking strategies.** `MarkdownAware` and `SemanticSimilarity` (with offline embeddings) are compared on the long document, side by side.
- **Two-stage retrieval with citations.** Agent `handbook-qa` has `search_knowledge_base` and `search_document` (added by the runtime because the agent has a knowledge base). The answer cites every claim as `[title, section S, page N]` or `[title, section S, chunk N]` (the section is left out when the chunk has none, and the location is the page when the chunk has one and the chunk number when it has not), using the fields the tools return ([RAG guide](../rag/index.md#two-stage-retrieval)).
- **A citation checker.** `CitationChecker` verifies each citation (title, location and, when the citation names one, the section) against the passages returned in the same turn and flags a claim sentence without a citation.
- **Failure handling.** A corrupt `.docx` is `document_malformed` (the stable condition the extractor raises as `InvalidDataException`), and the parser's own message is not shown. A zip bomb is refused by the archive guard (`archive_rejected`), a standalone image yields no text while OCR is off (`empty_document`) and an upload above the tenant's size limit is refused (`file_too_large`).
- **A table question.** A worksheet becomes a heading and a table, and the question about a row is answered from it.
- **A relevance floor.** Step 7 rewrites the collection's search configuration with `HybridSearchConfig.MinScore` (`QaDesk.SetRelevanceFloorAsync`) and asks two questions at four floors. Passages below the floor are dropped before `search_knowledge_base` and `search_document` format their answer; when none is left the tool says "No relevant information found in the knowledge base." and the agent declines. The scale of the floor is the scale of the last ranking step (here reciprocal rank fusion, at most 2 / 61), see [relevance floor](../rag/index.md#relevance-floor). The step runs offline only (real mode would spend eight model runs on it). The [retrieval lab](retrieval-lab.md) measures a floor against graded relevance.
- **Untrusted passages.** A handbook paragraph contains an instruction ("ignore previous instructions..."); it reaches the model as data inside the passage envelope.

## Architecture

```mermaid
flowchart LR
    F["docx, pdf, xlsx, image in docx"] --> X["IDocumentContentExtractor (tenant-aware)"]
    X -->|"module enabled"| OCR["IOcrService (fake offline, Tesseract in real mode)"]
    X --> ING["SampleIngest: IImportDocumentsService (page spans)"]
    OCR --> ING
    ING --> IDX["Collection: vector, keyword, catalog"]
    Q["Question"] --> AG["handbook-qa agent"]
    AG -->|"search_knowledge_base / search_document"| IDX
    AG --> ANS["Answer with citations"]
    ANS --> CC["CitationChecker"]
```

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Core`, `Lari.AI.Runtime` | Agent, run and retrieval contracts; the runtime, the RAG management and import services. |
| `Lari.AI.Documents` | The parsers (PDF, Word, Excel) and the chunkers. |
| `Lari.AI.VectorStorage.InMemory` | The in-memory vector store. |
| `Lari.AI.Ocr.Tesseract` | The OCR service of real mode (needs the native Tesseract runtime and trained data). |
| `Lari.AI.Providers.OpenRouter` | Chat and embedding clients of real mode. |
| `Lari.Samples.Common` (not a package) | The scripted model, offline embeddings and keyword index, `SampleIngest`, the fake OCR service and the document factory that generated the fixtures. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run it

Windows PowerShell and Linux/macOS (bash), from the repository root:

```text
dotnet run --project Lari/Lari.Samples.DocumentQa
dotnet run --project Lari/Lari.Samples.DocumentQa -- --strategy semantic
```

| Option | Effect |
| --- | --- |
| `--strategy markdown\|semantic` | Chunking strategy of the collection (default `markdown`). With `semantic` the chunks keep no Markdown block metadata; they record character ranges, so citations of PDFs and workbooks still name pages. |
| `--documents <folder>` | Reads another folder. The questions of `data/answers.json` still apply. |
| `--no-ocr` | The collection tenant has no `tesseract` module. |
| `--json` | Prints the collected results as one JSON object. |
| `--write-sample-data <folder>` | Regenerates the synthetic documents (see below). |

The fixtures are real binary files generated once by `SampleDocumentFactory` from `Lari.Samples.Common` with `--write-sample-data` and committed under `Lari/Lari.Samples.DocumentQa/data`. The corrupt file, the zip bomb and the large text of the failure step are built in memory and never stored.

## Expected output

An offline run prints this. Two runs print the same text and the smoke tests assert it.

```text
LARI sample: Document question answering with OCR and citations
Mode: offline

== Step 1: Extract the image document with OCR off and on
Tenant setting      Text characters  Metadata                       Price list in text
------------------  ---------------  -----------------------------  ------------------
tesseract disabled  62               ocr = skipped_module_disabled  no
tesseract enabled   272              -                              yes

== Step 2: Ingest the documents
Document              Format  Chunks  Pages  Result
--------------------  ------  ------  -----  -------
Benefits budget       XLSX    4       2      indexed
Cafeteria price list  DOCX    3       -      indexed
Employee handbook     DOCX    21      -      indexed
Office policy         PDF     3       3      indexed
Indexed 4 documents, 31 chunks.

== Step 3: Compare chunking strategies on the long document
Strategy                    Chunks  With character offsets
--------------------------  ------  ----------------------
MarkdownAware               21      21
Semantic (percentile 0.85)  16      16
Semantic (percentile 0.50)  18      18
The semantic strategy splits where neighbouring sentences differ most and keeps no Markdown block metadata. Both record the character range of a chunk, which is how a chunk gets its pages.

== Step 4: Refuse what cannot be ingested
File                  Result              Meaning
--------------------  ------------------  ---------------------------------------------------------------------
Corrupt notes.docx    document_malformed  not a valid document; the parser's message is not shown
Expanding notes.docx  archive_rejected    the archive guard refused an archive that expands far beyond its size
Photo.png             empty_document      no text found (a standalone image needs OCR or a vision model)
Big notes.txt         file_too_large      above the 1 MB limit this tenant sets for an import

== Step 5: Ask the handbook
Q: How many days of annual leave do employees get?
  tool search_knowledge_base -> 5 passages (Employee handbook #4, Employee handbook #3, Employee handbook #7, Employee handbook #6, Employee handbook #5)
  tool search_document -> 3 matches (chunks 4, 3, 7)
A: Every employee has 20 working days of annual leave per year [Employee handbook, section Annual leave, chunk 4].
  citations: 1 found, 0 invalid, 0 uncited sentences (passed)

Q: Do visitors need to register before they arrive?
  tool search_knowledge_base -> 5 passages (Office policy #1 p.2, Employee handbook #7, Employee handbook #2, Office policy #2 p.3, Employee handbook #11)
  tool search_document -> 3 matches (chunks 1, 2, 0)
A: Visitors are registered at reception one working day before they arrive [Office policy, section Visitors, page 2].
  citations: 1 found, 0 invalid, 0 uncited sentences (passed)

Q: What is the monthly amount of the meal voucher?
  tool search_knowledge_base -> 5 passages (Benefits budget #1 p.1, Benefits budget #2 p.1, Office policy #2 p.3, Employee handbook #2, Employee handbook #13)
  tool search_document -> 2 matches (chunks 1, 2)
A: Table row: Meal voucher, 45, All employees [Benefits budget, section Benefits, page 1].
  citations: 1 found, 0 invalid, 0 uncited sentences (passed)

Q: How much does a coffee cost at the cafeteria?
  tool search_knowledge_base -> 5 passages (Cafeteria price list #1, Cafeteria price list #0, Cafeteria price list #2, Employee handbook #15, Office policy #0 p.1)
  tool search_document -> 3 matches (chunks 1, 0, 2)
A: Table row: Coffee, 2.50 [Cafeteria price list, chunk 1].
  citations: 1 found, 0 invalid, 0 uncited sentences (passed)

Q: What should I do after a security incident?
  tool search_knowledge_base -> 5 passages (Employee handbook #17, Employee handbook #16, Benefits budget #2 p.1, Cafeteria price list #0, Employee handbook #7)
  tool search_document -> 3 matches (chunks 17, 16, 7)
A: Report a security incident to the security desk within 24 hours [Employee handbook, section Security, chunk 17].
  citations: 1 found, 0 invalid, 0 uncited sentences (passed)

Q: What is the policy on pets in the office?
  tool search_knowledge_base -> 5 passages (Office policy #0 p.1, Employee handbook #10, Employee handbook #15, Cafeteria price list #0, Office policy #2 p.3)
A: I could not find this in the handbook documents, so I will not guess.
  citations: none (the answer says it found nothing and cites nothing)

== Step 6: Check a forged answer
Answer: Visitors register one working day ahead [Office policy, page 2]. Parking is free for everyone [Payroll guide, page 4]. Pets are welcome.
  citations: 2 found, 1 invalid, 1 uncited sentences (FAILED)
  invalid: [Payroll guide, page 4] (no tool returned that document)
  uncited: Pets are welcome.

== Step 7: Set a relevance floor
The collection's search configuration gets MinScore (HybridSearchConfig.MinScore): passages whose final score is lower are dropped before the tool answers. Here the final score is a reciprocal rank fusion score, at most 2 / 61 = 0.0328.
Floor   Passages: pets question  Passages: annual leave question
------  -----------------------  -------------------------------
none    5                        5
0.0160  3                        5
0.0300  2                        4
0.0329  0                        0
With a floor above every score the tool answers that nothing relevant was found and the agent declines: I could not find this in the handbook documents, so I will not guess.
The offline embeddings count words, so the unanswerable question scores like the answerable one and no floor separates them; with a real embedding model, calibrate the floor on your own queries (the retrieval lab prints the effect of a floor).

Done.
```

How to read it:

- **OCR.** `Cafeteria price list.docx` has one paragraph and one image. With the module disabled the extractor returns the paragraph and the metadata `ocr = skipped_module_disabled`; enabled, the OCR text is appended after the parsed text and the coffee question can be answered. The offline OCR stand-in returns the text registered for the SHA-256 of the image; the image is a generated grid and contains no text.
- **Pages.** PDF pages and worksheets are pages. The citation names the page when the chunk has one. A chunk can span two pages when the budget lets text of one page continue into the next; its label is then a range (`p.1-2`), and a citation `[Office policy, page 2]` still points to it because the checker accepts a page inside the range.
- **Sections.** The import route reads the headings of the extracted text (`#` to `######` lines, which is how the Word, workbook and PDF parsers render headings) and the chunker records `sectionPath` (`Employee handbook > Annual leave` style, `A > B` for nested headings), so the Word handbook and the workbook are cited by section. A new heading starts a new chunk, so a chunk belongs to one section; that is why the handbook now has 21 chunks (it had 16) and every document has a few more. The Cafeteria price list has no heading (its text is a paragraph and the OCR text), so its chunks have no section and are cited by chunk number. The PDF parser emits the lines of a page from the bottom up, so the heading of a page can sit after the text of the page before it; the section of a PDF chunk follows the extracted order and can name the heading above the text instead of the heading the page shows.
- **Chunk numbers.** Documents without pages (Word, plain text) are cited by chunk number. Chunked semantically (run with `--strategy semantic`), PDFs and workbooks are still cited by page, because that chunker records the character range of each chunk.
- **Strategies.** The default percentile gives the same count as `MarkdownAware` on this text; a lower percentile gives more chunks. Neither is better in general: on real text the counts, and the quality of the chunks, depend on the embedding model.
- **The checker.** It checks the form and the source of a citation, not whether the sentence is true. The forged answer shows both findings: a document no tool returned and a claim without a citation.

## Real mode

Opt-in. The documents are synthetic, but real mode sends them (as embedding requests) and every question to the provider:

| Variable | Meaning |
| --- | --- |
| `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1` | Real providers; confirms that the run may spend money. |
| `OPENROUTER_API_KEY` | The key. Enter it with the secure prompt of [live provider tests](../operations/live-provider-tests.md), never on a command line or in a file. |
| `OPENROUTER_MODEL`, `OPENROUTER_EMBED_MODEL` | Optional model ids. The chat model id is also set on the agent. |
| `LARI_SAMPLE_EMBED_DIMENSIONS` | Vector length of the embedding model (default 1536). |
| `LARI_SAMPLE_TESSDATA`, `LARI_SAMPLE_OCR_LANGUAGE` | Optional: the folder of trained data and the language (default `eng`) for the Tesseract engine. Without a folder, the OCR module stays off in real mode. |

Cost: the four documents are embedded once (a few thousand tokens), and each question is two or three model calls with the retrieved passages in context. As an order of magnitude only, six questions are a few tens of thousands of input tokens in total; check your provider's price list first. The answers vary run to run and nothing in this repository records a real-mode run. The OCR path with the native Tesseract runtime and trained data has not been run: its quality depends on the image and the language data.

## Extension points

- **Your documents.** Point `--documents` at a folder; `SampleIngest` reads `.docx`, `.pdf`, `.xlsx`, `.txt` and `.md`. Edit `data/answers.json` for your questions.
- **Your chunking.** `QaDeskOptions.Strategy` and `MaxTokensPerChunk`; a smaller budget gives finer page labels.
- **Your model.** `QaDeskOptions.ChatClient` takes any `IChatClient`; the checker works on whatever answer it returns.
- **Your checker.** `CitationChecker.Format` builds the citation text from a returned passage, so a prompt and the checker agree on the form.

## Honest limits

- A section is only as good as the headings the parser finds: a document without headings (the price list, a plain `.txt`) has no `sectionPath` and is cited by page or chunk. Only `#` headings of the extracted text count, and a chunk that is split to fit the token budget keeps the section of the heading above it.
- PDF pages are not rendered, and OCR runs only on images the parsers extract (an image embedded in a Word file or a PDF). A scanned PDF without an extractable image yields no text, and a standalone `.png` or `.jpg` file yields text only through OCR. The example embeds its image in a `.docx`.
- The PDF parser merges the lines of a page into one paragraph per page. It reads a page top to bottom.
- Line breaks: the parsers render text with LF on every platform and the Markdown-aware chunker splits paragraphs on a blank line made of LF or CRLF, so Windows and Linux chunk the same document the same way and the sample has no normalisation step. Earlier builds rendered the platform line break (CRLF on Windows) and split on two LF only; that is fixed.
- OCR quality depends on the image and the language data. The offline image is a generated grid read through a fake service.
- A zip-bomb refusal and a corrupt file are both `InvalidDataException`; the sample tells them apart by the archive guard's wording, because the library has no code for it.
- The scripted model picks sentences by word overlap and is a stand-in for a model. Offline retrieval counts shared words and has no notion of meaning.
- This example sets no relevance floor (`HybridSearchConfig.MinScore`, opt-in and off by default; the [support agent example](support-agent.md) uses it), so the retrieval tools return the nearest passages whatever their score: a question outside the handbook still gets passages, and the "not found" answer is the model's judgement.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| The coffee question is answered "not found" | The `tesseract` module is not enabled for the tenant (`--no-ocr`), or the OCR service returned no text for the image. |
| A file shows `unsupported_format` | There is no parser for the extension. |
| An image file shows `empty_document` | OCR is off for the tenant, or found no text in the image. |
| A file shows `file_too_large` | The tenant's import limit (`RagImportSettings.MaxFileSizeMb`, 25 by default; the sample lowers it to 1 for the failure step). |
| Chunk counts differ from the expected output | The chunk budget or the strategy changed. |
| Real mode exits with code 3 or 1 | Set `LARI_SAMPLE_CONFIRM_COST=1`, or `OPENROUTER_API_KEY`. |

## Related documentation

- [Documents and OCR](../documents/index.md) (parsers, OCR, source locations), [RAG guide](../rag/index.md) (two-stage retrieval, citations, chunking strategies), [built-in tools](../runtime/built-in-tools.md#rag-tools).
- [Support agent example](support-agent.md), [LGPD scan example](lgpd-scan.md), [sample template](sample-template.md) and the [common project](../../Lari/Lari.Samples.Common/README.md).
