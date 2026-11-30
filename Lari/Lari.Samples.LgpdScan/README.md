# Lari.Samples.LgpdScan

A screening workflow for personal data under the Brazilian LGPD: it parses documents (`.txt`, `.md`, `.docx`, `.pdf`, `.xlsx`, and an image embedded in a Word file read through OCR), chunks them, finds candidates with a deterministic detector, lets an agent judge each candidate with two typed tools, and writes a JSON and a Markdown report. It runs offline on synthetic data. It is a screening aid, not legal advice and not a compliance determination. The full guide is [docs/examples/lgpd-scan.md](../../docs/examples/lgpd-scan.md).

## Architecture

```mermaid
flowchart LR
    F["data/documents"] --> P["IDocumentContentExtractor (tenant-aware, OCR when enabled)"]
    P --> C["IChunkerFactory chunks"]
    C --> S["ChunkStore (in process)"]
    S --> M["Mask detected values (masked mode)"]
    M --> A["lgpd-auditor run per chunk"]
    A -->|"detect_personal_data(chunkId)"| D["PersonalDataDetector"]
    A -->|"report_finding(...)"| R["FindingCollector"]
    R --> O["Report JSON and Markdown"]
    R --> E["Evaluator vs expected-findings.json"]
```

## Packages used

`Lari.AI.Core`, `Lari.AI.Runtime`, `Lari.AI.Documents`, `Lari.AI.Observability.Logging` (the redactor), `Lari.AI.Ocr.Tesseract` and `Lari.AI.Providers.OpenRouter` (real mode only) and `Lari.Samples.Common` (not a package).

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run

Windows PowerShell and Linux/macOS (bash), from the repository root:

```text
dotnet run --project Lari/Lari.Samples.LgpdScan
dotnet run --project Lari/Lari.Samples.LgpdScan -- --documents <folder> --out out --max-chunks 5
```

Other options: `--inline --allow-raw-to-model`, `--max-cost <usd>`, `--no-ocr`, `--json`, `--write-sample-data <folder>`.

## Expected output

An offline run prints the lines below and writes `lgpd-report.json`, `lgpd-report.md` and `lgpd-scan.log` to the `--out` folder (default `out`). Two runs print the same text. The tests assert it.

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
(a table of the 26 findings: id, file, chunk, page, category, tier, confidence, severity, reference)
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

The guide lists the whole findings table. The 1.00 is by construction: the scripted agent knows the decoys of the fixture, so the evaluation proves the plumbing and the detector, not a model.

## Real mode

Opt-in: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1`, `LARI_SAMPLE_ACK_PERSONAL_DATA_TO_PROVIDER=1`, `OPENROUTER_API_KEY` (secure prompt, never on a command line) and the two price variables. Real mode sends chunk text to a hosted model, which is processing of personal data and may be an international transfer (art. 33); a local OpenAI-compatible model is the recommended choice for real documents. It spends money per token, was not run for this repository, and its OCR path is unverified. Details are in the [guide](../../docs/examples/lgpd-scan.md#real-mode).

## How to extend

Add a category to `PersonalDataDetector`, an entry to `data/lgpd-mapping.json` and a decoy to the fixture; pass your own `IChatClient` through `ScanOptions`; read the guide's honest limits before relying on a result.
