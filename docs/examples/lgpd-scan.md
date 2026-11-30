← [Examples](index.md) · [Documentation home](../README.md)

# LGPD personal-data detection

A console example of a screening workflow under the Brazilian data protection law (Lei 13.709/2018, LGPD): it reads documents in several formats, finds candidates of personal data with a deterministic detector, lets an agent judge each candidate in its context, and writes a report with a location, a confidence, a severity and an indicative LGPD reference for every finding. It runs offline on synthetic documents, and it is as much an example of keeping personal data out of logs, run events and tool arguments as of finding it. It is a screening aid, not legal advice and not a compliance determination.

## What it shows

- **Document parsing and OCR.** `IDocumentContentExtractor` (the tenant-aware overload) reads `.txt`, `.md`, `.docx`, `.pdf` and `.xlsx`. OCR runs on images the parsers extract only when the `tesseract` module is enabled for the tenant ([documents guide](../documents/index.md)). Offline `FakeOcrService` stands in for the engine.
- **Chunking.** `IChunkerFactory` with `MarkdownAware`, 300 tokens and 30 tokens of overlap. A chunk's metadata gives `charStart` and `charEnd`; the sample maps them to a page with `RagChunkLocation.PageAt` and the document's page spans, so a finding in a PDF or a workbook carries its page (`1-2` when a chunk spans two). A heading starts a new chunk, so the headed documents have more than one chunk.
- **An agent with typed tools.** `lgpd-auditor` has two tools registered in `InMemoryToolRegistry`: `detect_personal_data(chunkId)` and `report_finding(...)`. The result of the scan is read from the collector the second tool writes to, never from model text. This is the pattern that works with every model; the native agent loop also has an optional response schema, which this example does not use.
- **Privacy by design.** Masked mode (the default) replaces every detected value by a placeholder such as `[CPF]` before the text reaches the model; tool arguments carry ids; the example registers no durable event history and no external sink; log lines carry counts and ids and pass through the library's `LogRedactor`.
- **Usage and cost.** Token usage from `UsageRecorded` events is priced and capped by `--max-cost`; `--max-chunks` caps the number of runs.
- **An evaluation fixture.** `data/expected-findings.json` lists, per file, the expected findings and the decoys. The evaluator prints precision, recall and F1 per category.

## Architecture

```mermaid
flowchart LR
    F["data/documents (txt, md, docx, pdf, xlsx, image in docx)"] --> P["IDocumentContentExtractor (tenant-aware, OCR when enabled)"]
    P --> C["IChunkerFactory chunks"]
    C --> S["ChunkStore (in process, raw text)"]
    S --> D["PersonalDataDetector"]
    S --> M["Mask candidates (masked mode)"]
    M --> A["lgpd-auditor run per chunk"]
    A -->|"detect_personal_data(chunkId)"| D
    A -->|"report_finding(...)"| R["FindingCollector"]
    R --> O["Report JSON and Markdown"]
    R --> E["Evaluator vs expected-findings.json"]
```

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Core`, `Lari.AI.Runtime` | Agent, run and tool contracts; the in-memory runtime and tool registry. |
| `Lari.AI.Documents` | Parsers and the chunker. |
| `Lari.AI.Observability.Logging` | `LogRedactor`, the second line of defence for log lines. |
| `Lari.AI.Ocr.Tesseract` | The OCR service of real mode (needs the native Tesseract runtime and `por` data). |
| `Lari.AI.Providers.OpenRouter` | The chat client of real mode. |
| `Lari.Samples.Common` (not a package) | The scripted model, the fake OCR service, the host helper and the document factory that generated the fixtures. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else. Real mode is described below.

## Run it

Windows PowerShell and Linux/macOS (bash), from the repository root:

```text
dotnet run --project Lari/Lari.Samples.LgpdScan
dotnet run --project Lari/Lari.Samples.LgpdScan -- --documents <folder> --out out
```

| Option | Effect |
| --- | --- |
| `--documents <folder>` | Scans another folder (the default is the bundled `data/documents`). The evaluation runs only on the bundled folder. |
| `--out <folder>` | Where `lgpd-report.json`, `lgpd-report.md` and `lgpd-scan.log` are written (default `out` in the current folder). |
| `--inline --allow-raw-to-model` | Sends the raw chunk text to the model. Refused without the second flag. |
| `--max-chunks <n>`, `--max-cost <usd>` | Stop with a message and a partial report. Default cost limit 1.00 USD. |
| `--no-ocr` | Runs with the `tesseract` module disabled for the tenant, to show what OCR adds. |
| `--json` | Prints the collected results as one JSON object. |
| `--write-sample-data <folder>` | Regenerates the synthetic documents (see below). |

The fixtures are real binary files generated once by `SampleDocumentFactory` from `Lari.Samples.Common` with `--write-sample-data` and committed under `Lari/Lari.Samples.LgpdScan/data`. `data/.gitattributes` keeps the text files LF and marks the Office and PDF files binary.

## Expected output

An offline run prints this and writes the two report files. Two runs print the same text and write the same files; the smoke tests assert it. The estimated cost uses illustrative prices (0.15 and 0.60 USD per million tokens), not a quote.

```text
LARI sample: LGPD personal-data scan
Mode: offline
Privacy: masked (placeholders replace every detected value before the model sees the text).

== Step 1: Parse and chunk the documents
File                           Format  Chunks  Candidates  Note
-----------------------------  ------  ------  ----------  --------------
customer-record.txt            TXT     1       7
incident-report.pdf            PDF     3       5
integration-notes.md           MD      2       5
occupational-health-note.docx  DOCX    1       4
payroll-export.xlsx            XLSX    2       7
scan-attachment.docx           DOCX    1       2           OCR text added

== Step 2: Review each chunk with the agent
Reviewed 10 chunks; 0 had no candidates and were skipped (report_finding needs a candidate id).
Estimated cost: 0.003453 USD (illustrative prices).

== Step 3: Report
Findings: 26 (critical 2, high 2, medium 10, low 12).
Id    File                           Chunk  Page  Category  Tier         Confidence  Severity  Reference
----  -----------------------------  -----  ----  --------  -----------  ----------  --------  ----------------------
f001  customer-record.txt            0      -     cpf       format_only  0.70        medium    Art. 5, I
f002  customer-record.txt            0      -     rg        pattern      0.85        medium    Art. 5, I
f003  customer-record.txt            0      -     email     pattern      0.85        low       Art. 5, I
f004  customer-record.txt            0      -     phone     pattern      0.85        low       Art. 5, I
f005  customer-record.txt            0      -     address   contextual   0.60        medium    Art. 5, I
f006  customer-record.txt            0      -     address   contextual   0.60        medium    Art. 5, I
f007  incident-report.pdf            0      1     email     pattern      0.85        low       Art. 5, I
f008  incident-report.pdf            0      1     rg        pattern      0.85        medium    Art. 5, I
f009  incident-report.pdf            1      1-2   phone     pattern      0.85        low       Art. 5, I
f010  incident-report.pdf            1      1-2   address   contextual   0.60        medium    Art. 5, I
f011  incident-report.pdf            1      1-2   address   contextual   0.60        medium    Art. 5, I
f012  integration-notes.md           0      -     cnpj      format_only  0.70        low       Art. 5, I
f013  integration-notes.md           0      -     email     pattern      0.85        low       Art. 5, I
f014  integration-notes.md           1      -     secret    pattern      0.85        critical  Art. 46
f015  integration-notes.md           1      -     secret    pattern      0.85        critical  Art. 46
f016  occupational-health-note.docx  0      -     health    contextual   0.60        high      Art. 5, II and Art. 11
f017  occupational-health-note.docx  0      -     health    contextual   0.60        high      Art. 5, II and Art. 11
f018  payroll-export.xlsx            0      1     cpf       format_only  0.70        medium    Art. 5, I
f019  payroll-export.xlsx            0      1     phone     pattern      0.85        low       Art. 5, I
f020  payroll-export.xlsx            0      1     email     pattern      0.85        low       Art. 5, I
f021  payroll-export.xlsx            0      1     cpf       format_only  0.70        medium    Art. 5, I
f022  payroll-export.xlsx            0      1     phone     pattern      0.85        low       Art. 5, I
f023  payroll-export.xlsx            0      1     email     pattern      0.85        low       Art. 5, I
f024  payroll-export.xlsx            1      2     cnpj      format_only  0.70        low       Art. 5, I
f025  scan-attachment.docx           0      -     cpf       format_only  0.70        medium    Art. 5, I
f026  scan-attachment.docx           0      -     phone     pattern      0.85        low       Art. 5, I
Wrote lgpd-report.json, lgpd-report.md and lgpd-scan.log.

== Step 4: Evaluate against the fixture
Category  TP  FP  FN  Precision  Recall  F1
--------  --  --  --  ---------  ------  ----
cpf       4   0   0   1.00       1.00    1.00
cnpj      2   0   0   1.00       1.00    1.00
rg        2   0   0   1.00       1.00    1.00
email     5   0   0   1.00       1.00    1.00
phone     5   0   0   1.00       1.00    1.00
address   4   0   0   1.00       1.00    1.00
health    2   0   0   1.00       1.00    1.00
secret    2   0   0   1.00       1.00    1.00
all       26  0   0   1.00       1.00    1.00
Offline the scripted agent and the detector score 1.00 by construction: this proves the plumbing, not a model.

Screening aid only: not legal advice and not a compliance determination. A lawyer or the data protection officer decides.
```

How to read it:

- **Seven candidates, six findings in the first file.** The detector flags the sentence "a Brazilian CPF is written as 000.000.000-00" as a CPF-shaped candidate (a decoy). The agent ignores it because the context only explains a format. The same happens for a mailbox in a code comment and for health words in an awareness notice (the decoys listed in `expected-findings.json`).
- **Tiers.** A CPF or CNPJ whose check digits verify is `validated`; one in the right shape with wrong digits is `format_only`. Every CPF and CNPJ of the fixtures is `format_only` on purpose (see below). Other structured shapes are `pattern`; an address or a health term is `contextual`, a candidate only the surrounding text can confirm.
- **Pages.** PDF pages and worksheets are pages. A heading starts a new chunk, so the findings of the two-page PDF and the two-sheet workbook show the page of their chunk (`1`, `2`), and `1-2` where a chunk spans two pages (the PDF parser emits the lines of a page from the bottom up, so a heading and its text can sit on different pages).
- **OCR.** `scan-attachment.docx` has no text of its own: it holds one image. The OCR text is added after the parsed text (`OCR text added`), and `--no-ocr` leaves the file without findings and the note `OCR skipped_module_disabled`.
- **The score is 1.00 by construction.** The scripted agent follows a rule that knows the decoys of this fixture. The evaluation proves the plumbing and the detector. Removing one pattern (the tests remove `phone`) makes the evaluator report a recall of 0.00 for that category and fail.

## Report

`out/lgpd-report.json` and `out/lgpd-report.md` carry the disclaimer, the mapping version, the mode, a per-severity and a per-reference summary, the findings (file, chunk, section, page, offset range inside the chunk, category, tier, confidence, severity, reference, a masked excerpt and a rationale) and the next steps that LGPD art. 33, art. 46 and art. 48 suggest. `data/lgpd-mapping.json` maps each category to an indicative reference and severity: identifiers to art. 5, I (medium or low), health to art. 5, II and art. 11 (high, sensitive personal data), secrets to art. 46 (critical). It is data you can edit and it is labelled indicative.

A finding is located by file, chunk index, the nearest heading above the first candidate of the chunk, the page when the format has pages, and the character range inside the chunk. A finding repeated by chunk overlap is reported once.

## Privacy

- **Masked mode** replaces every detected value, not only structured identifiers, with a typed placeholder before the text reaches the model. The model judges context from the words around the placeholder and from the candidate list. **Inline mode** sends the raw text and is refused without `--allow-raw-to-model`.
- Names and other free text that the detector cannot see are not masked, in either mode, and the excerpts in the report can contain them. Treat the report as sensitive.
- Tool arguments are ids, categories, numbers and a short rationale that `report_finding` rejects when it contains a value of the chunk (also when a number is written with other separators). The rejection is an ordinary tool error and the run goes on.
- Run events, chat messages and sinks carry raw content, and the redaction stage covers logs only ([event streaming](../streaming/index.md) "Security notes", [observability](../observability/index.md#redaction)). The example therefore registers no durable event history and no Kafka or other sink, and logs counts and ids through `LogRedactor`.
- The smoke test searches every fixture value in the console output, the report files and log file, the raw log lines, the tool arguments, every run event and every message the scripted model received (masked mode).
- Sending text to a hosted model is processing of personal data and may be an international transfer (LGPD art. 33). Real mode prints this and requires an explicit acknowledgement. For real documents the recommended real mode is a local model behind an OpenAI-compatible endpoint, so that nothing leaves your network.

## Synthetic data

Nothing in the fixtures can belong to a real person: names are fictional; e-mail addresses are on `example.com`, `example.org` or `example.test`; CPF and CNPJ numbers are patterned and their check digits are deliberately wrong; phone and RG numbers use zeros or ascending digits; the address is on a fictional street with CEP `00000-000`; secret-shaped strings use the prefix `lari_demo_` and zeros so that neither a secret scanner nor the repository's pre-publication scan flags them. The check-digit arithmetic is tested with numbers computed in memory at test time and never stored or printed, because a number with correct check digits cannot be proven unissued. The decoys are a sentence that explains the CPF format, an order number of eleven digits (not a candidate: an unformatted number counts only when its check digits are right), a version string and a mailbox in a code comment.

## Real mode

Opt-in, and meant for your own documents on a machine you control:

| Variable | Meaning |
| --- | --- |
| `LARI_SAMPLE_MODE=real` | Real providers. |
| `LARI_SAMPLE_CONFIRM_COST=1` | Confirms that the run may spend money. |
| `LARI_SAMPLE_ACK_PERSONAL_DATA_TO_PROVIDER=1` | Confirms that you may send the text to the provider and region you use. Required in real mode, masked or inline. |
| `OPENROUTER_API_KEY` | The key. Enter it with the secure prompt of [live provider tests](../operations/live-provider-tests.md), never on a command line or in a file. |
| `OPENROUTER_MODEL` | The model id. |
| `OPENROUTER_BASE_URL` | Optional: another OpenAI-compatible endpoint such as a local model server. The sample builds the client directly and does not apply the host policy of the host-wide client, so choose the address yourself; this path is not verified. |
| `LARI_SAMPLE_PRICE_INPUT_PER_MILLION`, `LARI_SAMPLE_PRICE_OUTPUT_PER_MILLION` | Your price in US dollars per million tokens. Required so that `--max-cost` can be enforced. |
| `LARI_SAMPLE_TESSDATA`, `LARI_SAMPLE_OCR_LANGUAGE` | Optional: the folder of trained data and the language (default `por`) for the Tesseract engine. Without a folder, OCR is off. |

Cost: each chunk with candidates is one agent run of about three model calls (detect, report, answer), each carrying the system prompt, the chunk and the tool results. As a rough size, a run uses a few thousand input tokens and a few hundred output tokens per chunk of 300 tokens; multiply by your prices and by the number of chunks. The scan skips chunks the detector found nothing in. A hosted provider charges per token and the result varies from run to run. No real-mode run is recorded in this repository, and the OCR result with the native Tesseract runtime is unverified.

In real mode the evaluator measures the model against the fixture, which is what it is for. Do not commit or send real personal data when verifying this example.

## Extension points

- **Your categories.** Add a pattern and a category to `PersonalDataDetector`, an entry to `lgpd-mapping.json` and a decoy or two to the fixture.
- **Your report.** `ReportWriter.Build` returns the model both formats are written from.
- **Your model.** `ScanOptions.ChatClient` takes any `IChatClient`; the tools do not change.
- **A durable run record.** Add `AddLariPersistentRunEventHistoryStreaming` only after you have decided how long raw content may be kept: events then hold the prompts.

## Honest limits

- A screening aid, not legal advice and not a compliance determination. The LGPD references are indicative.
- Pattern detection misses personal data written in free text (names, descriptions, health narratives that use no known term) and flags look-alikes. It cannot prove that a document is free of personal data.
- A model can miss or invent findings and its answers vary. The offline 1.00 says nothing about a model.
- OCR quality varies. OCR runs only on images the parsers extract: an image embedded in a Word document or a PDF. A standalone image file has no parser (`.png` and `.jpg` are not supported extensions), so the example embeds its image in a `.docx`. PDF pages are not rendered, so a scanned PDF without an extractable image yields no text.
- The PDF parser reads a page top to bottom (it sorts by the PDF's upward y axis, largest first), so the text of a page of `incident-report.pdf` reads in order.
- Line breaks: the parsers render text with LF on every platform and the chunker splits paragraphs on a blank line made of LF or CRLF, so Windows and Linux print the same output without a normalisation step in the scan. Earlier builds rendered the platform line break and split on two LF only; that is fixed.
- The sample derives the section of a finding from the nearest heading in the chunk text. The Markdown-aware chunker also records `sectionPath` in the chunk metadata, which the sample does not use.
- The detector does not look at the file name or at document metadata.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `Inline mode sends the document text ...` and exit code 2 | Add `--allow-raw-to-model`, or stay masked. |
| Real mode exits with code 3 | Set `LARI_SAMPLE_CONFIRM_COST=1` and `LARI_SAMPLE_ACK_PERSONAL_DATA_TO_PROVIDER=1`. |
| Real mode exits with code 1 | Set `OPENROUTER_API_KEY` and both price variables. |
| A file shows `failed: document_malformed` | The file is not a valid Office or PDF document. The parser's own message is not shown, because it can echo content. |
| A file shows `failed: unsupported_format` | There is no parser for the extension. |
| `No expectations for this folder` | The evaluation runs only on the bundled folder. |

## Related documentation

- [Documents and OCR](../documents/index.md), [RAG guide](../rag/index.md) (chunking), [built-in tools](../runtime/built-in-tools.md) and [Tools, hooks and placeholders](../core/tools-hooks-placeholders.md).
- [Observability: redaction](../observability/index.md#redaction) and [event streaming: security notes](../streaming/index.md).
- [Sample template](sample-template.md) and the [common project](../../Lari/Lari.Samples.Common/README.md).
