# Lari.Samples.DocumentQa

Question answering over documents with OCR and checked citations: a Word handbook, a PDF, a workbook and an image of a price table are parsed (OCR only when the tenant enabled the `tesseract` module), chunked and indexed, and an agent answers with two-stage retrieval and cites `[title, section S, page N]` or `[title, section S, chunk N]` (without the section when the chunk has none). A checker verifies that every citation points to a passage a tool returned. It runs offline on synthetic documents. The full guide is [docs/examples/document-qa.md](../../docs/examples/document-qa.md).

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

`Lari.AI.Core`, `Lari.AI.Runtime`, `Lari.AI.Documents`, `Lari.AI.VectorStorage.InMemory`, `Lari.AI.Ocr.Tesseract` and `Lari.AI.Providers.OpenRouter` (real mode only) and `Lari.Samples.Common` (not a package).

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run

Windows PowerShell and Linux/macOS (bash), from the repository root:

```text
dotnet run --project Lari/Lari.Samples.DocumentQa
dotnet run --project Lari/Lari.Samples.DocumentQa -- --strategy semantic
```

Other options: `--documents <folder>`, `--no-ocr`, `--json`, `--write-sample-data <folder>`.

## Expected output

An offline run prints the lines below (two runs print the same text; the tests assert it). The guide lists the whole output, including the six answers and the forged-answer check.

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

== Step 4: Refuse what cannot be ingested
File                  Result              Meaning
--------------------  ------------------  ---------------------------------------------------------------------
Corrupt notes.docx    document_malformed  not a valid document; the parser's message is not shown
Expanding notes.docx  archive_rejected    the archive guard refused an archive that expands far beyond its size
Photo.png             empty_document      no text found (a standalone image needs OCR or a vision model)
Big notes.txt         file_too_large      above the 1 MB limit this tenant sets for an import

== Step 5: Ask the handbook
Q: What is the monthly amount of the meal voucher?
  tool search_knowledge_base -> 5 passages (Benefits budget #1 p.1, Benefits budget #2 p.1, Office policy #2 p.3, Employee handbook #2, Employee handbook #13)
  tool search_document -> 2 matches (chunks 1, 2)
A: Table row: Meal voucher, 45, All employees [Benefits budget, section Benefits, page 1].
  citations: 1 found, 0 invalid, 0 uncited sentences (passed)
```

The run goes on with step 6 (a forged answer the checker rejects) and, offline only, step 7: a relevance floor (`HybridSearchConfig.MinScore`) written to the collection, with the number of passages each floor leaves for two questions. The guide has the full output.

## Real mode

Opt-in: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1` and `OPENROUTER_API_KEY` (set with the secure prompt of [live provider tests](../../docs/operations/live-provider-tests.md), never on a command line or in a file); optional `LARI_SAMPLE_TESSDATA` for the Tesseract engine. Real mode sends the documents and every question to OpenRouter and spends money per token; it was not run for this repository, and the OCR path is unverified. Details are in the [guide](../../docs/examples/document-qa.md#real-mode).

## How to extend

Point `--documents` at your folder and edit `data/answers.json`; pass your own `IChatClient` through `QaDeskOptions`; adapt `CitationChecker.Format` to your citation style. Read the guide's honest limits first.
