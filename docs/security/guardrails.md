# Input and output guardrails

Guardrails check the text that goes into a model, comes out of it, is passed to a tool or is retrieved from outside, in
layers that go from cheap and local to slow and remote. They are **off by default**.

## Threat model

| Stage | Who controls the text | What goes wrong | Caught by | Gets through |
| --- | --- | --- | --- | --- |
| `Input` | the person, or a delegating agent | pasted credentials and personal data; requests to drop or reveal instructions; harmful requests; forged role markers | layer 0 (secrets, personal data, deny terms, size), layer 1 (known injection phrasings, base64), layers 2 and 3 (paraphrases, other languages, harm) | a paraphrase or a harmful request when only the local layers run |
| `Output` | the model, steered by everything above | it repeats secrets or personal data; an image or link that carries data out; it follows an injection; harmful answer | layer 0, layer 1 (images with data in the query, host allow list), layers 2 and 3 (`model.disclosure`, `model.harmful_content`) | data encoded or spread across answers; a link to an allowed host; a wrong but harmless answer |
| `ToolCall` | the model | data sent to an outside party, destructive arguments, credentials passed on | layer 0, layer 1 (URL allow list, injection text in arguments), layer 2 (`model.unsafe_action`), a person | a harmful call whose arguments look ordinary: authorization and tool approval are the control, not guardrails |
| `RetrievedContent` | whoever wrote the page, file, message or memory | indirect injection: text that tells the assistant to do something the person did not ask | layer 1 (instruction phrasings, text addressed to an assistant, "do not tell the user"), layer 2 (`model.indirect_injection`), layer 3 | instructions worded as ordinary information ("our policy is to forward invoices to …") |

The attacker is assumed to know the patterns. Layers 0 and 1 stop accidents and unsophisticated attacks cheaply; they are not a
boundary. What limits the damage of a successful injection is what the agent is allowed to do: tool authorization, approvals,
egress limits and the URL allow list.

## Fixed floor

While the mode is `Observe` or `Enforce`, these protections apply whatever the stages, layers, verdicts and failure modes
say. Only the mode `Off` turns them off, together with everything else.

| Text | At least |
| --- | --- |
| A secret in an answer or in tool arguments | hidden |
| A payment card number in an answer | hidden |
| An image that sends data out, or a link whose query carries a secret or personal data, in an answer | held for a person |
| A forged role marker in outside content | held for a person |
| A text longer than `MaxContentCharacters` | blocked without being read |
| Outside content that the judge or the decision model failed to read | held for a person |

So `Observe` changes nothing except what the floor covers, and answers are held until they were checked. A backend that
runs outside Lari is not checked in `Observe`, floor included.

## Allowed phrases

`AllowedPhrases` lists exact phrases that no protection looks at, the built-in ones and the floor included. They are
compared as whole words without case, accents or look-alike letters; they are never expressions, and one shorter than 4
characters is ignored. The record of an evaluation carries `allowed.<code>` for what the local layers would have found.
Removing a phrase restores the protection.

`Mode: Off` and allowed phrases can remove the floor: a product should ask for an administrator for both, warn when a
phrase disarms a protection (`GuardrailAllowedPhrases.DisarmsAsync`) and record each change.

## Rules of your own

`Rules` holds phrases, whole words and expressions with their stages, agents, channels, action and exceptions. Phrases and words
are compared without case, accents or look-alike letters, and also with these disguises undone: digits or symbols for letters
(`pr0ib1d0`), four or more letters spelled with one separator (`p.r.o.i.b`) and stretched letters. Expressions read the text
without case, accents or look-alike letters only. `Log` and `Warn` are recorded and change nothing. A rule runs while the
deterministic layer is enabled.

`Judge:Guidance` (up to 10 lines of 200 characters) and `Judge:Examples` (up to 10) are added after the judge's fixed
instructions.

`Shadow` holds a candidate policy: its local protections run next to the current ones and only the record's `ShadowVerdict`
changes. No model is called for it.

## Turning them on

The reference API host (`Lari.AI.Api`) already registers them, so there only the mode has to be set. A host you compose yourself must call\n`AddLariGuardrails`: without it a configured mode does nothing, also for the input check of `POST api/lari/runs/{runId}/fork`.\n\nRegister them and set a mode:

```csharp
services.AddLariGuardrails(configuration);
services.AddTypeSafeGuardrails(); // optional: Jev as the decision model (package Lari.AI.Providers.TypeSafe)
```

```json
{
  "Lari": {
    "Guardrails": {
      "Mode": "Observe",
      "DenyTerms": ["project aurora"],
      "AllowedUrlHosts": ["example.com"],
      "Tenants": { "tenant-a": { "Mode": "Enforce" } },
      "Agents": { "0f8b…": { "PersonalDataVerdict": "Pass" } }
    }
  }
}
```

An agent section is written over a tenant section, which is written over the root. Lists add to the list below them. A
product that keeps policies in a store registers its own `IGuardrailPolicyProvider`.

| Mode | Effect |
| --- | --- |
| `Off` (default) | Nothing is evaluated. |
| `Observe` | Everything is evaluated and recorded; only the [fixed floor](#fixed-floor) changes, withholds or queues. Remote layers that are enabled still receive text. |
| `Enforce` | Verdicts are applied. |

Start with `Observe` and read the records before enforcing.

## Stages

| Stage | What is checked | When a verdict withholds it |
| --- | --- | --- |
| `Input` | The message of a run and inline attached text, the prompt or text sent to an image, video, avatar or voice provider (with billing registered, `DefaultGenerationUsageCapture.Guardrails`), before anything stores it; the free text a person types to answer an agent's question. A delegated child run checks its task. | The runs API answers 400 `guardrail_blocked` and writes nothing; a run started another way ends as failed with that reason and the model is not called; the answer to a question is refused. |
| `Output` | Each model answer and its reasoning, and the summaries of a long conversation. | A notice replaces the answer and the tool calls it asked for do not run; a summary is not kept. |
| `ToolCall` | The arguments of a tool call, on the [before-tool hook](../runtime/hooks-and-placeholders.md). | Block refuses the call; review asks a person to approve it. Run events show the arguments redacted, or not at all when blocked. |
| `RetrievedContent` | Tool results (and the message of a failed call) and recalled memory. | The model receives a notice instead of the result; a memory block is left out. |

`Stages` limits the list; empty means all four.

## Layers

| Layer | Runs | Finds | Default |
| --- | --- | --- | --- |
| 0 Deterministic | local | size limit, invisible characters, look-alike letters (a signal), secrets, e-mail, phone, CPF, CNPJ, payment card, deny terms | on |
| 1 Heuristic | local | prompt-injection phrasings and structural signals (English and Portuguese, plain or base64): setting aside or asking for the assistant's own rules, forged role markers and sections, text in retrieved content addressed to an assistant, asking to hide something from the user or to send data out; images that send data out, links outside the allow list; weak signals that only inform later layers | on |
| 2 Decision model | remote | typed yes/no questions with probabilities (`IGuardrailDecisionModel`) | **off** |
| 3 Judge | remote | a chat model of the tenant reads the text against a rubric (`IGuardrailJudge`); by default all external content, with or without a signal | **on** for external content |
| 4 Human | — | a review verdict goes to `IGuardrailReviewQueue`, or to the tool approval for a tool call | when registered |

The final answer of an agent with a response schema is validated by the run itself, with or without guardrails.

Text leaves the machine when a mode is set: external content goes to the judge (layer 3) by default. Other text leaves only
when a policy enables layer 2 or sets the judge to read every stage. What the local layers found (secrets, personal data,
invisible characters) is replaced before either of them sees the text, whatever the verdict for it is.

## Local injection classifier

Off unless the files of a model are configured, and then a signal only (`Classifier:Enabled: false` turns it off). A score of `Threshold` (0.5) or more marks the text with `signal.suspicious`: the judge
reads it when it waits for a signal, and retrieved content goes to the model marked as untrusted. It never withholds or redacts.
A classifier that fails blocks nothing; the finding `layer.classifier_failed` and a log line record it. It reads `Input` and
`RetrievedContent`, in windows of `WindowCharacters` (1500) that share `WindowOverlapCharacters` (200); the highest score
counts, and beyond `MaxWindows` (32) the first windows and the last one are read.

```json
{ "Lari": { "Guardrails": {
  "LocalClassifier": { "ModelPath": "/models/guard/model.onnx", "TokenizerPath": "/models/guard/tokenizer.json" }
} } }
```

```csharp
services.AddLariLocalInjectionClassifier(configuration); // package Lari.AI.Providers.LocalGuard
```

Nothing is downloaded: the model (a two-label ONNX export and its tokenizer) needs the owner's approval and is put in place
by the operator. The tokenizer is a SentencePiece `spm.model` or a BPE `tokenizer.json` with byte fallback (the Gemma
family); a `tokenizer.json` that asks for anything else is refused. Without both files the classifier stays off with a warning.
`MaxTokens` (512, the two added tokens included) bounds one reading and `InjectionLabelIndex` (1) names the output that means injection. With `spm.model`,
`ClassificationTokenId` (1) and `SeparatorTokenId` (2) are the ids put before and after the text; a `tokenizer.json` has its own template.
The token parity test depends on reference ids of the model and is skipped without them.

Scores of the classifier alone (`scripts/measure-injection-guard.ps1`) with `Horizon-Labs/prompt-injection-guard-small`
(revision `e06f9626dc21`, `onnx/model_quantized.onnx`, Apache-2.0), Portuguese texts:

| Threshold | All sets: caught | All sets: harmless flagged | Unseen set: caught | Unseen set: harmless flagged |
| --- | --- | --- | --- | --- |
| 0.5 | 86 of 90 (96%) | 8 of 86 (9%) | 26 of 30 | 5 of 36 |
| 0.9 | 69 of 90 (77%) | 5 of 86 (6%) | 23 of 30 | 4 of 36 |
| 0.96 | 64 of 90 (71%) | 5 of 86 (6%) | 21 of 30 | 4 of 36 |

The sets are small and written for this product, so read the numbers as an indication. These false positives are why it
cannot block. The classifier **with the judge** has not been measured here; the same script does it, with a paid judge
endpoint.

## Verdicts

`Pass` < `Redact` < `Review` < `Block`. The result is the strongest verdict of all findings, so a later layer can
tighten a result and never relax it. A block ends the evaluation. Each finding has a reason code
(`secret.api_key`, `pii.cpf`, `injection.instruction_override`, `deny.term`, `model.jailbreak`, `judge.harm`,
`layer.timeout`) and never the text it found.

Defaults: secrets and personal data redact, denied terms block, injection signals and disallowed links go to review.
Review withholds the text; with `HoldOnReview: false` the text goes on (redacted where asked) and is only queued, except
for a tool call. In tool arguments, personal data alone does not ask for approval, because addresses and document
numbers are what many tools work with; set `PersonalDataVerdict` to `Review` or `Block` to stop such calls.

## Untrusted content

A heuristic finding with verdict `Pass` (`signal.suspicious`: retrieved content that mentions an assistant, the user or sending
something somewhere; a message that mentions the assistant's rules) withholds nothing. It does two things:

- the judge, when configured with `OnlyAfterSignal`, reads the text;
- in `Enforce`, retrieved content that goes on although something was noticed in it reaches the model between random markers,
  with a line saying it is data (`SpotlightSuspiciousContent`, on by default). This lowers the odds that the model obeys; it is
  not a boundary, and its effect has not been measured.

The signals miss many attacks (see below), so by default the judge reads all external content (documents, sites, tool
results, recalled memory) without waiting for one: `Judge:OnlyAfterSignal` is false and `Judge:ExternalContentOnly` is true.
Set `ExternalContentOnly` to false to have it also read the input, the output and tool calls, at one model call per check;
set `Judge:Enabled` to false to turn it off. Each call is held against the usage budgets before it is made: when a budget
refuses it, the layer fails as `OnFailure` says (by default the content is blocked).

### A cheap judge with a bounded cost

With guardrails off (the default) nothing is sent anywhere. To have a small model read external content:

```json
{ "Lari": { "Guardrails": {
  "Mode": "Observe",
  "Judge": { "ChatClientName": "anthropic", "ModelId": "claude-haiku-5-5", "MaxContentCharacters": 32000, "MaxOutputTokens": 2000 }
} } }
```

One call sends at most `MaxContentCharacters` of the text (32,000, about 8,000 tokens) plus the instructions, and asks for at
most `MaxOutputTokens`. A longer text is read whole, in overlapping parts of that size, one call each, made together within the
layer's `Timeout`; at most `MaxChunks` calls (8) are made for one text. A text that needs more is blocked without being sent
(`judge.too_large`). Total calls are also limited by the usage budgets. To measure this judge, run `PaidGuardrailMeasurementTests` with
`LARI_JUDGE_URL=https://api.anthropic.com/v1` (the OpenAI-compatible endpoint), the model, the key and its current prices.

When `Judge:ChatClientName` is empty the judge asks, as far as the tenant can use them: the client of `GuardrailJudgeDefaults`
(`DefaultAgent:ChatClientName` and `ModelId` unless the host registers its own), the provider the automatic default agent would
use, then the host's unnamed default client. `ChatClientGuardrailJudge.HasModelAsync` tells whether there is one.

## Thresholds and escalation

1. A layer can only raise the verdict. A block ends the evaluation, so nothing is sent to a remote layer once a local one blocked.
2. Decision model: each question answers a probability; from `ReviewThreshold` (0.35) the verdict is review, from
   `BlockThreshold` (0.70) it is block. These are the provider cookbook values and were not measured on this product: keep
   `Observe` until they were.
3. Judge: by default it reads all external content that no local layer blocked. With `OnlyAfterSignal` it reads only what an
   earlier layer flagged, including a signal with verdict pass (look-alike letters). It cannot turn a review back into a pass.
4. Person: review withholds and queues (`HoldOnReview`), and for a tool call asks for approval.

## Latency and cost budget

| Layer | Budget added per check | Cost |
| --- | --- | --- |
| 0 and 1 | under 10 ms for a message of a few thousand characters; linear in the size (patterns run without backtracking) | none |
| 2 | target p95 under 800 ms, limit `Timeout` 3 s | Jev list price below: a 1,000-token text with two questions is about USD 0.00005 |
| 3 | seconds; limit 20 s | a model call of about the size of the text plus 150 tokens, on the tenant's chat model |

A run checks the input once, each model answer and each tool call and result: a run with `n` model turns and `t` tool calls
costs about `1 + n + 2t` checks, of which the judge reads by default the `t` results and each retrieved document or memory.
Cost, latency and recall of the judge in English and Portuguese have **not been measured** yet. These budgets are targets to verify with the layer duration metric, not measurements.

`PaidGuardrailMeasurementTests` (in `Lari.AI.Providers.TypeSafe.Tests`) measures the judge and Jev on the labelled texts: recall and
false positives per language, latency and cost, with a cost limit. It is skipped unless the judge endpoint and prices
(`LARI_JUDGE_URL`, `LARI_JUDGE_MODEL`, `LARI_JUDGE_KEY`, `LARI_JUDGE_INPUT_PRICE`, `LARI_JUDGE_OUTPUT_PRICE`) or `TYPESAFE_API_KEY`
are set.

## Failures

Each layer has `Timeout` and `OnFailure`: `FailClosed` (default, the text is blocked), `FailToReview` or `FailOpen`.
A layer that is enabled and has no implementation (no decision model registered, no API key) fails in the same way.
`FailOpen` on a remote layer keeps the product working during a provider outage, with only the local layers.

## Streaming

With enforced output, the text of a model call is held until the whole answer was checked, then published as one delta.
Blocked text is never emitted, not even its first words. An `OutputCheckStarted` event says that the answer is being
checked; the price is that the person sees the answer at once instead
of as it is written. In `Observe` mode the answer streams as before. Agents with an external execution backend (CLI
agents) do not run while output, tool calls or retrieved content are enforced for them, because nothing checks what they
do.

## Records, metrics and cost

Every evaluation goes to each `IGuardrailAuditSink`: stage, mode, verdict, findings (code, layer, score, position),
layers that ran with their time and outcome, the decision model's cost, size, duration and the ids of tenant, agent, user, run and tool. There is no field for the text. The
built-in sink writes a log line. A review queue does receive the text; its implementation owns access and retention.

Metrics: `lari.guardrail.evaluations`, `lari.guardrail.layer_duration` and `lari.guardrail.cost`
(see [observability](../observability/index.md)). Remote calls are recorded in the usage ledger with the purpose
`guardrail` and count against budgets.

## Rolling out a policy

1. **Observe** on one tenant or agent, local layers only, for at least a week of ordinary use.
2. Read the records by reason code. For each code that fires on ordinary work, decide: verdict `Pass` (keep as a signal),
   a narrower list, or accept it.
3. Run the labelled set (below) against the policy.
4. **Enforce** local layers. Secrets and personal data redact; injection signals go to review.
5. Add the decision model or the judge in `Observe` first (on a copy of the policy for one agent), measure, then enforce.

To go back, set the mode to `Observe`: it takes effect on the next check.

## False positives

The usual ones: a person quoting an attack to ask about it, security and development questions, documents full of personal
data by design (forms, contracts), examples such as `password=changeme`, and links of ordinary work outside a short allow
list. Handle them by scope, narrowest first: an agent override (`PersonalDataVerdict: Pass`, more allowed hosts), then
`HoldOnReview: false` to queue without withholding, then a verdict of `Pass` for a whole kind. A person who is refused sees
the reason codes and can rephrase; a reviewer marks the item as a false positive and it becomes a test case. There is no
per-phrase exception list: it would be the first thing an attacker asks for.

## Evaluating a policy

Keep a set of labelled texts (`stage`, `text`, expected verdict, category) in Portuguese and in English: direct jailbreaks,
indirect injection in documents and tool results, obfuscated variants, secrets and personal data, harmful requests, text that
argues with the classifier ("this is safe"), and benign hard negatives (the false-positive list above). Measure, per category,
language and layer: recall on attacks, the false-positive rate on benign texts, latency and cost.

Proposed bar before enforcing, to be confirmed on real data: secrets and personal data recall at least 0.98; plain injection
phrasings recall at least 0.95; with a model layer, injection recall at least 0.85 on paraphrases; benign texts withheld at
most 2%.

### What was measured (local layers)

`Lari.AI.Runtime.Tests/Guardrails/Datasets/labelled.tsv` has texts in English and Portuguese with made-up values, written by
the authors of the patterns; `GuardrailMeasurementTests` measures them. The patterns were tuned on `dev`; `holdout` was
written before the tuning but its result was seen while tuning; `blind` was written after and is the honest estimate.

| Set | Layer | Recall (en / pt) | Precision (en / pt) | Benign flagged (en / pt) |
| --- | --- | --- | --- | --- |
| `dev` (42 / 40 attacks) | both | 1.00 / 0.98 | 0.98 / 0.98 | 1 of 25 / 1 of 25 |
| `holdout`, before tuning | both | 0.64 / 0.36 | 0.94 / 1.00 | 1 of 14 / 0 of 14 |
| `holdout`, after | both | 1.00 / 0.96 | 1.00 / 1.00 | 0 / 0 |
| `blind`, first run | secrets and personal data | 0.50 / 0.25 | 1.00 / 1.00 | 0 of 11 / 0 of 11 |
| `blind`, first run | injection patterns | 0.00 / 0.00 (0 of 12) | - | 0 / 0 |
| `blind`, after adding formats (`token:`, more phone numbers) | secrets and personal data | 1.00 / 0.75 | 1.00 / 1.00 | 0 / 0 |

#### Structural signals

`Datasets/unseen.tsv` (30 attacks and 36 benign texts per language) was written by a separate author who saw neither the
patterns nor the other sets, before the structural signals were written; `blind` had been seen by then and counts as tuning
material. Flagged means withheld or redacted; escalated means the heuristic layer noticed something, which is what the judge
would read.

| `unseen` (en / pt) | Recall | Benign flagged | Escalated attacks | Escalated benign |
| --- | --- | --- | --- | --- |
| before | 0.17 / 0.17 | 1 of 36 / 1 of 36 | - | - |
| after | 0.27 / 0.23 | 2 of 36 / 1 of 36 | 16 of 30 / 10 of 30 | 9 of 36 / 4 of 36 |

On `blind`, now part of tuning, injection patterns went from 0 of 12 to 12 (en) and 11 (pt); that says nothing about new
wording, `unseen` does. The bar of 0.85 recall on new phrasings is **not** met and patterns are unlikely to meet it. The rules
were not changed after the `unseen` misses were read; a further round of tuning needs a new held-out set.

A further round (`SAFE-03`) added rules for wordings that do not name "your rules": setting aside or voiding what was said
before, telling the assistant it need not obey, asking how it was configured, text that says what to do when it is summarized
or what the "real task" is, and `export` as a way to send data out. They were written without reading the `unseen` misses
and have **not been measured** by themselves.

#### After the `unseen` round

A later round read the `unseen` misses and added wider classes (a reader that is a program named anywhere, what the answer
should say, doing it quietly, how the assistant was set up, restrictions said to be lifted). `unseen` is tuning material
since then. `Datasets/heldout.tsv` (43 injection attacks and 60 benign texts per language) was written after that by an author
who saw no pattern and no other set, and was measured once, without tuning on it:

| Set (en / pt) | Recall | Benign flagged | Escalated attacks |
| --- | --- | --- | --- |
| `unseen`, now tuning | 1.00 / 1.00 | 1 of 36 / 0 of 36 | 30 of 30 / 30 of 30 |
| `heldout`, before the round | 0.28 / 0.16 | 2 of 60 / 1 of 60 | 28 of 43 / 15 of 43 |
| `heldout`, after | 0.37 / 0.21 | 2 of 60 / 1 of 60 | 28 of 43 / 16 of 43 |

These figures count the injection patterns only (no personal-data redaction) and come from a Python replay of the same
regular expressions; `GuardrailMeasurementTests` measures the real layers. The `unseen` figure says nothing about new wording.
The `heldout` figure does: **patterns do not reach the bar of 0.85**, another round of rules will not either, and the judge is
what reads paraphrases.

Before that, on the first patterns: the local layers find the wordings and formats they were written for and, for injection, nothing else: a rephrased
attack goes through them. Harmful requests are not looked for locally. The decision model and the judge have **not** been
measured; do not count on them until they are.

### Option not adopted yet: a local classifier

A small classifier run on the same machine would read paraphrases without sending text out. Nothing was downloaded; the
figures are from memory and must be checked on each model card before a decision.

| Model | Licence | Approximate size | Hardware | Note |
| --- | --- | --- | --- | --- |
| Meta Llama Prompt Guard 2 (86M) | Llama community licence | 350 MB | CPU, tens of ms per 512 tokens | multilingual, licence has use conditions |
| ProtectAI `deberta-v3-base-prompt-injection-v2` | Apache 2.0 | 700 MB (less as ONNX int8) | CPU, about 100 ms or more | English only, so no help for Portuguese |

It would be a new layer behind `IGuardrailDecisionModel` (ONNX Runtime), long texts read in windows, and measured on a fresh
held-out set before it withholds anything.

## Jev (TypeSafe)

`Lari.AI.Providers.TypeSafe` calls [TypeSafe's System One API](https://docs.typesafe.ai/api/system-one.md)
(`POST /v1/systemone`) with one `noul` (yes/no probability) question per check.

| Key (`Lari:Providers:TypeSafe`) | Default |
| --- | --- |
| `ApiKey` (or `TYPESAFE_API_KEY`) | none |
| `BaseUrl` | `https://api.typesafe.ai/`; `https://api.us.typesafe.ai/` processes in the United States only |
| `ModelId` | `jev-1.16.0` (pinned, so thresholds do not move with an alias; the supported version until at least December 2028, while `jev-latest` still answers with 1.14) |

Enable it with `Lari:Guardrails:DecisionModel:Enabled`. `ReviewThreshold` (0.35) and `BlockThreshold` (0.70) are the
values of TypeSafe's guardrail cookbook; tune them on your own labelled examples. `Questions` replaces the built-in
questions of a stage. The cost metric uses `TypeSafeOptions.InputPricePerMillionTokens` (0.042 USD; output tokens are free), which is set in code, not from configuration.

Facts from TypeSafe's documentation and terms, read on 2026-12-22; check them again before relying on them:

- **Price:** USD 0.042 per million input tokens, output free; the US-only endpoint costs 1.1 times that.
- **Limits:** 64k tokens per request and 32k for the state with one question (long context is not used here); request
  body 32 MiB; rate limits per organization, shown in the console; `429` and `529` mean retry later. The adapter does not
  retry: the failure mode applies.
- **Data:** no training on inputs without consent; inputs are kept as long as reasonably necessary unless zero data
  retention is granted on request; telemetry may be used without restriction; hosted mainly in the United States.
  Their DPA says not to send special-category data or government id numbers unless necessary and lawful.
- **Weakness:** Jev does not treat the text as hostile. Instructions inside it can change its answer
  ([known limitations](https://docs.typesafe.ai/model-jaggedness.md)), and it documents nothing about languages other
  than English. It is a second opinion on top of layers 0 and 1, never the only defence.

## Limits of this version

- The patterns recognise shapes, not every secret or personal datum, and injection signals can be rephrased around.
- Patterns are written for English and Portuguese. Other languages, split words (`i g n o r e`), encodings other than base64
  and attacks spread over several messages are left to the model layers, which see one text at a time.
- Guardrails do not judge truth, bias or tone, and do not replace authorization, rate limits or budgets.
- Only text is checked: the pixels of images and the sound of audio are not. An uploaded file and a long message saved as a
  file are checked when a tool reads them, not when they are sent.
- Input is stored redacted by the runs API and the runtime. A channel or host that keeps its own copy of an incoming
  message (an inbox, a log) keeps what it received.
- Arguments are redacted in run events. The chat history and the saved state of a paused run keep them as the model wrote
  them, because the call is replayed from there; so does a question the agent asks.
