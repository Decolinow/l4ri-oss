← [Operations](index.md) · [Documentation home](../README.md)

# Live provider tests

Some provider adapters have an opt-in suite that calls the real provider API. This page is the runbook for the Anthropic suite (`Lari/Lari.AI.Providers.Anthropic.Tests/Live`). The suite spends real money on your Anthropic account, so it never runs by default: without the switch variable every live test is skipped, and nothing in the repository, the CI or the documentation holds a key. Each provider section of the [providers guide](../providers/index.md) lists what its suite checks. The suites of the other providers (OpenRouter, Z.AI, Pollinations, Vertex AI, Bedrock, Runway and OpenAI) follow the same template; see [Other provider suites](#other-provider-suites). The five older suites (ComfyUI, HeyGen, ElevenLabs, Gemini, fal) have no dry run; their run instructions are under [Older suites](#older-suites-the-five-older-suites). The suites for social networks and message channels (Meta, Instagram, X, LinkedIn, TikTok, YouTube, WhatsApp, Email) publish or send visible content and add extra guards (maximum actions, a public-posting confirmation, cleanup, a result report); see [Social and channel suites: the extra guards](#social-and-channel-suites-the-extra-guards).

The suite has two modes:

- **Dry run** (`LARI_TEST_LIVE_ANTHROPIC_DRYRUN=1`): every step runs against a local fake HTTP upstream with a fake key. No key is needed and no network is used. It proves that the suite, its cost guard and its assertions work, not that the real API behaves the same way.
- **Live run** (`LARI_TEST_LIVE_ANTHROPIC=1` and a key): the same steps against `https://api.anthropic.com`.

## Before you start

1. In the Anthropic Console, create a dedicated workspace for tests and set its monthly spend limit to 5 USD (Settings, Spend limits). Create an API key in that workspace. Using a dedicated workspace means a mistake or a runaway loop cannot touch your other usage.
2. Build the repository once: `dotnet build Lari/Lari.AI.Providers.Anthropic.Tests` from the repository root.
3. Run the offline tests and the dry run (below) first, so a live failure cannot be a known fixture failure.

## Environment variables

Set them in the same terminal session you run the suite from. Variables set with `export` live only in that session.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_ANTHROPIC` | `1` | The switch. Anything other than `1` skips every live test. |
| `LARI_TEST_LIVE_ANTHROPIC_API_KEY` | your key | Set it with the prompt shown below, never on the command line. |
| `LARI_TEST_LIVE_ANTHROPIC_MODEL` | `claude-haiku-5-5` | Required. No default: without it the tests are skipped with a message naming the variable. |
| `LARI_TEST_LIVE_ANTHROPIC_MAX_COST_USD` | `0.25` (default) | Hard cost cap per run, enforced by the suite (see "Cost" below). Lower it to be stricter; raising it is a deliberate act. |
| `LARI_TEST_LIVE_ANTHROPIC_MAX_SECONDS` | `60` (default) | Time limit per scenario. The thinking scenario gets twice this value (120 seconds by default). |
| `LARI_TEST_LIVE_ANTHROPIC_STEPS` | empty, a list, `all` or `readonly` | Base steps (models, completion, streaming, tools) always run. Extras are opt-in, comma separated: `cache`, `cache1h`, `thinking`, `errors`, `modelb`. `all` selects every extra. `readonly` selects only the two free steps (`models`, `errors`) and nothing that costs tokens. A misspelled name stops the run with an error. |
| `LARI_TEST_LIVE_ANTHROPIC_MODEL_B` | for example `claude-sonnet-5-5` | Only for the `modelb` step: checks that forced tool choice is rejected locally on a restricted model. |
| `LARI_TEST_LIVE_ANTHROPIC_BASE_URL` | unset | Unset means `https://api.anthropic.com`. The suite refuses a value that is not https. |
| `LARI_TEST_LIVE_ANTHROPIC_WORKSPACE_ID` | unset | Only if your key is not scoped to one workspace. |
| `LARI_TEST_LIVE_ANTHROPIC_MAX_RETRIES` | `0` (default) | `0` shows the raw behavior; a 429 or 529 then fails the scenario instead of being retried. |
| `LARI_TEST_LIVE_ANTHROPIC_DRYRUN` | `1` | Dry run. Takes precedence over the live switch: with both set, nothing leaves the process. |

## Step 1: dry run (no key)

```bash
export LARI_TEST_LIVE_ANTHROPIC_DRYRUN='1'
dotnet run --project Lari/Lari.AI.Providers.Anthropic.Tests -- --filter-class "*AnthropicLiveContractTests"
unset LARI_TEST_LIVE_ANTHROPIC_DRYRUN
```

Expect every scenario to print `PASSED (dry run)`; only `CountsTokens` is skipped (token counting is not implemented). Without any variable the same command reports every live test as skipped, which is the normal state in CI. The suite's own guards (cost cap, redaction, step selection, https-only) are tested by `AnthropicLiveHarnessTests`, which always runs with the other offline tests.

## Step 2: set the key for this terminal only

Do not type the key on a command line, in a script, or in a chat: command lines can be saved in the shell history and chats are stored. Use a prompt, which does not echo the key and is not written to the history:

```bash
read -rs -p 'Anthropic API key: ' LARI_TEST_LIVE_ANTHROPIC_API_KEY; echo
export LARI_TEST_LIVE_ANTHROPIC_API_KEY
export LARI_TEST_LIVE_ANTHROPIC='1'
export LARI_TEST_LIVE_ANTHROPIC_MODEL='claude-haiku-5-5'
```

Paste the key at the prompt (nothing is shown) and press Enter. The variable exists only in this terminal session and is gone when you close it; the last section removes it earlier. The suite never prints the key (it redacts the key and any `sk-ant-` token from everything it writes or throws).

## Step 3: read-only check first (free)

```bash
export LARI_TEST_LIVE_ANTHROPIC_STEPS='readonly'
dotnet run --project Lari/Lari.AI.Providers.Anthropic.Tests -- --filter-class "*AnthropicLiveContractTests"
```

This lists the models and checks the 404 and the 401 mapping; it consumes no tokens. Confirm that step 1 (`ListsModels`) shows `claude-haiku-5-5` as seen before going on.

## Step 4: full run

```bash
export LARI_TEST_LIVE_ANTHROPIC_STEPS='cache,cache1h,thinking,errors'
dotnet run --project Lari/Lari.AI.Providers.Anthropic.Tests -- --filter-class "*AnthropicLiveContractTests"
```

To include the second-model check as well, set `LARI_TEST_LIVE_ANTHROPIC_MODEL_B = 'claude-sonnet-5-5'` and add `modelb` to the list (or use `all`). Run the suite once; if a scenario fails with a 429, wait the number of seconds in its `retry-after`, run it again once and do not loop.

Each scenario prints one line starting with `[live-anthropic]`: `PASSED`, `FAILED` or `STOPPED`, the facts it observed (token counts, cache write and read, thinking tokens, finish reasons, request ids, `service_tier`, `inference_geo`, the model list findings) and the running spend. A `STOPPED` scenario is reported as skipped by the test runner. The runner's own summary line lists passed, failed and skipped tests; the skipped ones include `CountsTokens`.

## Cost

With `claude-haiku-5-5` ($0.10 per million input tokens, $0.50 per million output tokens for prompts up to 100,000 tokens, per the Claude API pricing page) the whole suite costs well under 0.01 USD; adding one Sonnet 5.5 check brings it to about 0.02 USD. The cap of 0.25 USD and the 5 USD workspace limit are ceilings, not expectations.

The suite enforces the cap itself. Before every call it adds a worst case for that call (estimated input at the highest input-side rate of the model, plus the full output ceiling) to the spend so far, and it makes no call that could take the total over `LARI_TEST_LIVE_ANTHROPIC_MAX_COST_USD`; that scenario is reported `STOPPED`. After each call it adds the real cost, computed from the reported usage with the adapter's price seed and the runtime cost calculator. A model without a price is charged at the most expensive seeded model, so the guard never under-counts. Each scenario also has an up-front estimate (0.01 USD for a base step, 0.03 USD for an extra); a scenario whose estimate is above the cap is skipped, so a very small cap turns the extras into skips. The guard sees only calls that returned a usage: a request that fails mid-stream is charged only for the usage it reported. After the run, compare the spend with the Console usage page.

## After the run

1. Remove the key from the terminal session and close it:

   ```bash
   unset LARI_TEST_LIVE_ANTHROPIC_API_KEY
   unset LARI_TEST_LIVE_ANTHROPIC
   ```

2. In the Console, check the usage page for the workspace, then revoke or rotate the key.
3. Compare the spend printed by the suite with the Console cost. The `[live-anthropic]` lines list the `ApiVersion` sent, the model id the API returned, the observed `service_tier` and `inference_geo`, and every wire difference the suite found.
4. Do not commit keys, account ids, workspace ids or request ids. The `[live-anthropic]` lines contain request ids: remove them from anything you commit.
5. If a response shape differs from the documented one, the fix comes with a fixture under `Lari/Lari.AI.Providers.Anthropic.Tests/Fixtures/` (a redacted recording).

## What the suite assumes about the real API

These are the points the dry run cannot prove, and the first things to look at when a live scenario fails:

- The models endpoint reports `capabilities` (thinking types, effort levels) and `max_input_tokens` in the documented shape; the suite requires capability flags for the configured model and a positive context length.
- `claude-haiku-5-5` accepts adaptive thinking with effort `low` together with a forced tool choice (used only by the `modelb` step on a model that is not restricted), and reports `cache_creation` split into 5 minute and 1 hour writes in the usage.
- A prompt of about 1,400 estimated tokens is above the cache minimum of the model; the suite retries once with a prompt about three times larger and records a deviation if it had to.
- Thinking is on by default on Claude 5 models and counts against `max_tokens`; the suite therefore uses 1,024 output tokens or more and effort `low` in every scenario.
- An unknown model answers HTTP 404 `not_found_error`, and a bad key answers 401, each with a `request-id` header.

## VoiceStudio local service

The VoiceStudio suite (`Lari/Lari.AI.Providers.VoiceStudio.Tests/Live`) runs against a VoiceStudio service that you host yourself. It costs nothing per call, so there is no cost cap and no provider key to protect; the API key is optional and is only needed if your service sits behind a bearer-token proxy.

**Dry run.** `VoiceStudioLiveHarnessTests` always runs with the normal unit tests: it executes every scenario against a fake HTTP handler (list, synthesis, reference audio, clone with exactly one `l4ri-live-` profile left behind), and checks the gate and that a failure message carries the HTTP status and never the key. There is no dry-run variable.

```bash
dotnet build Lari/Lari.AI.Providers.VoiceStudio.Tests
dotnet run --project Lari/Lari.AI.Providers.VoiceStudio.Tests -- --filter-class "*VoiceStudioLiveHarnessTests"
```

**Live run.** Start VoiceStudio with at least one installed engine and one saved profile, then set the variables in the terminal you run the suite from:

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_VOICESTUDIO` | `1` | The switch. Without it every live scenario is skipped and no network call is made. |
| `LARI_TEST_LIVE_VOICESTUDIO_BASE_URL` | default `http://localhost:3900` | The suite lists this address's host as the only allowed host of the operator [host policy](../providers/voicestudio.md#operator-host-policy), with the loopback opt-in when the address is `http`. Plain `http` is therefore accepted only for a loopback host (`localhost`, `127.0.0.1`, `::1`); use `https` for any other host. |
| `LARI_TEST_LIVE_VOICESTUDIO_API_KEY` | optional | Sent as a bearer token. Set it with a prompt as in step 2 above; it is never printed. |
| `LARI_TEST_LIVE_VOICESTUDIO_MAX_SECONDS` | `60` (default) | Time limit per scenario; the first synthesis after an engine loads may need more. |
| `LARI_TEST_LIVE_VOICESTUDIO_PROFILE_ID` | a saved profile id | Needed by `SynthesizesAShortPhraseWithAnExistingProfile` and `ReadsReferenceAudio`; without it they are skipped. |
| `LARI_TEST_LIVE_VOICESTUDIO_MODEL_ID` | optional engine id | Sent as the model id (adapter default `tts-1`). |
| `LARI_TEST_LIVE_VOICESTUDIO_REFERENCE_FILE` and `LARI_TEST_LIVE_VOICESTUDIO_ALLOW_CLONE` | a WAV, MP3, FLAC, OGG or Opus file, and `1` | Both are required for `ClonesAndLeavesOneRecord`. Use only a recording you have the speaker's consent to use. |

```bash
export LARI_TEST_LIVE_VOICESTUDIO='1'
export LARI_TEST_LIVE_VOICESTUDIO_PROFILE_ID='<saved profile id>'
dotnet run --project Lari/Lari.AI.Providers.VoiceStudio.Tests -- --filter-class "*VoiceStudioLiveContractTests"
```

The scenarios are independent: `ListsProfiles` (every entry has a non-blank id; an empty list passes), `SynthesizesAShortPhraseWithAnExistingProfile` ("Test." as `wav`, non-empty `audio/*`, at most 5 MiB), `ReadsReferenceAudio` (same bounds) and `ClonesAndLeavesOneRecord`.

**Cleanup.** The adapter has no delete. The clone scenario creates a profile named `l4ri-live-<guid>` and leaves it; delete it in VoiceStudio afterwards, and unset the variables (`unset ${!LARI_TEST_LIVE_VOICESTUDIO@}`).

**Mismatches.** A difference between the service and the adapter (route, multipart field name, status code or response shape) is fixed in the adapter together with a test in its fake-HTTP classes. Do not commit request or profile ids.

## Other provider suites

The suites of the other providers follow the same rules as the Anthropic suite: nothing runs without an explicit switch, keys come only from environment variables and are redacted from everything printed or thrown, every suite has a dry run, and you run the live part with your own account. They differ from the Anthropic suite in four ways:

- **Variables.** Each suite reads `LARI_TEST_LIVE_<PROVIDER>` (the switch, exactly `1`), `LARI_TEST_LIVE_<PROVIDER>_API_KEY` (not used by Vertex AI and Bedrock, which use cloud credentials), `_MAX_COST_USD` (default `0.05`), `_MAX_SECONDS` (default `60`, per scenario), `_STEPS` (a comma separated list of the step names of the suite, `all`, or `readonly` for the free steps only; a misspelled name stops the run), `_BASE_URL` (https only; unset means the provider's own URL) and `_DRYRUN`. Variables of the model, region and so on are listed in each section below.
- **Cost cap.** Each scenario declares a worst-case estimate in its code. A scenario whose estimate is above the cap is skipped, and the suite adds the estimates of the scenarios it has run to the spend so far and runs no scenario that would take the total above the cap (it is reported as skipped). These estimates are declared figures, not metered usage: only the Anthropic suite meters real tokens. The real cost is what the provider dashboard shows after the run.
- **Dry run.** With `LARI_TEST_LIVE_<PROVIDER>_DRYRUN=1` the suite runs every scenario against a local fake with a fake key. For the HTTP providers the fake answers on a host ending in `.invalid` and every other host is refused before a request can leave the process; the key you may have set is ignored. The Vertex AI and Bedrock dry runs use in-process fakes of the cloud SDK clients instead of a fake HTTP upstream, because those SDKs speak gRPC and a signed event-stream protocol. A dry run proves the suite, its guards and its assertions; it does not prove that the real service answers the same way, because the fakes are the adapter's own assumption of the wire shape.
- **Shared code.** The harness is `Lari/Lari.AI.Testing.Http/LiveSuite.cs` (gate, cost guard, time limit, redaction, dry run) and the xunit helpers and the chat scenarios shared by OpenRouter, Z.AI and Pollinations are in `Lari/LiveSuiteShared`, linked into each test project. Each suite is skipped, never failed, without its switch.

Define the helper once in your bash session. It asks for the secret with `read -s`, so the secret is not echoed and not saved in the command history, and it sets the variable for this session only:

```bash
set_live_secret() {
  local value
  read -rs -p "$1: " value
  echo
  export "$2=$value"
}
```

Use a key or credential of a dedicated test account with the smallest scope and a spending limit, never put one on a command line, in a script or in a chat, and run each suite once: if a scenario fails with a 429, wait the number of seconds in the provider's `retry-after`, run it again once and do not loop.

### OpenRouter suite

Suite: `Lari/Lari.AI.Providers.OpenRouter.Tests/Live/OpenRouterLiveContractTests.cs`. Chat, streaming, one tool round trip, one embedding, the model list and the pricing catalog, and the bad-key mapping, against `https://openrouter.ai/api/v1`.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_OPENROUTER` | `1` | The switch. |
| `LARI_TEST_LIVE_OPENROUTER_API_KEY` | your key | Set with `set_live_secret`. Give the key a small credit limit (or keep a small prepaid balance). |
| `LARI_TEST_LIVE_OPENROUTER_MODEL` | a model id you choose | Required, no default. The cheapest chat model you accept; a free model is fine. Without it the tests are skipped with a message naming the variable. |
| `LARI_TEST_LIVE_OPENROUTER_EMBED_MODEL` | an embedding model id | Optional. Without it the embedding scenario is skipped with a message naming the variable. |
| `LARI_TEST_LIVE_OPENROUTER_TOOLS` | `1` | Optional. Enables the tool scenario; set it only if the chat model supports tool calling (the guide does not list tool support for this adapter, so it is opt-in). |
| `LARI_TEST_LIVE_OPENROUTER_MAX_COST_USD` | `0.05` (default) | Cap on the sum of the declared estimates. |
| `LARI_TEST_LIVE_OPENROUTER_MAX_SECONDS` | `60` (default) | Time limit per scenario. |
| `LARI_TEST_LIVE_OPENROUTER_STEPS` | empty, a list, `all` or `readonly` | Steps: `models`, `completion`, `streaming`, `tools`, `embeddings`, `errors`. `readonly` selects `models` and `errors`, which use no tokens. |
| `LARI_TEST_LIVE_OPENROUTER_BASE_URL` | unset | Unset means `https://openrouter.ai/api/v1`; a value that is not https is refused. |

**Cost.** Declared estimates: 0.005 USD for each of `completion`, `streaming` and `tools`, 0.002 USD for `embeddings`, nothing for `models` and `errors`, so a default run declares 0.017 USD against the cap of 0.05 USD. With a free model the real cost is zero; with a paid model it is a small fraction of a cent (64 output tokens per call). The adapter retries a 429 up to twice, waiting at most 60 seconds, inside the scenario time limit.

Dry run (no key, no network):

```bash
export LARI_TEST_LIVE_OPENROUTER_DRYRUN='1'
dotnet run --project Lari/Lari.AI.Providers.OpenRouter.Tests -- --filter-class "*OpenRouterLiveContractTests"
unset LARI_TEST_LIVE_OPENROUTER_DRYRUN
```

Expect every scenario to print `PASSED (dry run)`. The suite's own guards are tested by `OpenRouterLiveHarnessTests`, which always runs with the other offline tests.

Live run (`set_live_secret` is defined in [Other provider suites](#other-provider-suites); it asks for the secret with `read -s`, so it is not echoed or saved in the history):

```bash
set_live_secret 'OpenRouter API key' 'LARI_TEST_LIVE_OPENROUTER_API_KEY'
export LARI_TEST_LIVE_OPENROUTER='1'
export LARI_TEST_LIVE_OPENROUTER_MODEL='<model id>'
export LARI_TEST_LIVE_OPENROUTER_EMBED_MODEL='<embedding model id>'
export LARI_TEST_LIVE_OPENROUTER_STEPS='readonly'   # free steps first
dotnet run --project Lari/Lari.AI.Providers.OpenRouter.Tests -- --filter-class "*OpenRouterLiveContractTests"
unset LARI_TEST_LIVE_OPENROUTER_STEPS      # then the whole suite
dotnet run --project Lari/Lari.AI.Providers.OpenRouter.Tests -- --filter-class "*OpenRouterLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.OpenRouter.Tests`. Add `export LARI_TEST_LIVE_OPENROUTER_TOOLS='1'` to include the tool scenario.

- The `models` step also checks the pricing catalog (`GET {base}/models?output_modalities=all`, public, no key). The pricing provider hides a failed or unparsable catalog and still returns the free alias, so the check fails when nothing but `openrouter/free` comes back; it records how many models carry a price and whether the configured model does.
- A configured model that the catalog does not list is recorded, not failed: the model may still work.
- OpenRouter does not receive a stream usage option from the adapter; the streaming scenario records whether usage arrives in the stream instead of asserting it.
- The embedding generator raises the raw provider body in its error; the suite redacts everything it prints.

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_OPENROUTER@}`), check the provider dashboard and revoke or rotate the key.

### Z.AI suite

Suite: `Lari/Lari.AI.Providers.ZAI.Tests/Live/ZaiLiveContractTests.cs`. Chat, streaming, one tool round trip, one embedding and the bad-key mapping against `https://api.z.ai/api/paas/v4`.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_ZAI` | `1` | The switch. |
| `LARI_TEST_LIVE_ZAI_API_KEY` | your key | Set with `set_live_secret`. Use a key with a small prepaid balance or the free tier, if your account has one. |
| `LARI_TEST_LIVE_ZAI_MODEL` | a model id you choose | Required, no default (the adapter has none either). The cheapest chat model you accept. |
| `LARI_TEST_LIVE_ZAI_EMBED_MODEL` | an embedding model id | Optional. Without it the embedding scenario is skipped with a message naming the variable. |
| `LARI_TEST_LIVE_ZAI_TOOLS` | `1` | Optional. Enables the tool scenario; set it only if the chat model supports tool calling. |
| `LARI_TEST_LIVE_ZAI_MAX_COST_USD` | `0.05` (default) | Cap on the sum of the declared estimates. |
| `LARI_TEST_LIVE_ZAI_MAX_SECONDS` | `60` (default) | Time limit per scenario. |
| `LARI_TEST_LIVE_ZAI_STEPS` | empty, a list, `all` or `readonly` | Steps: `models`, `completion`, `streaming`, `tools`, `embeddings`, `errors`. `readonly` selects `models` and `errors`. |
| `LARI_TEST_LIVE_ZAI_BASE_URL` | unset | Unset means `https://api.z.ai/api/paas/v4`; a value that is not https is refused. |

**Cost.** Declared estimates: 0.005 USD for each of `completion`, `streaming` and `tools`, 0.002 USD for `embeddings`, nothing for `models` and `errors` (a default run declares 0.017 USD against the cap of 0.05 USD). The real cost is a small fraction of a cent at 64 output tokens per call; read it from the Z.AI dashboard.

Dry run (no key, no network):

```bash
export LARI_TEST_LIVE_ZAI_DRYRUN='1'
dotnet run --project Lari/Lari.AI.Providers.ZAI.Tests -- --filter-class "*ZaiLiveContractTests"
unset LARI_TEST_LIVE_ZAI_DRYRUN
```

Expect every scenario to print `PASSED (dry run)`. The suite's own guards are tested by `ZaiLiveHarnessTests`, which always runs with the other offline tests.

Live run (`set_live_secret` is defined in [Other provider suites](#other-provider-suites); it asks for the secret with `read -s`, so it is not echoed or saved in the history):

```bash
set_live_secret 'Z.AI API key' 'LARI_TEST_LIVE_ZAI_API_KEY'
export LARI_TEST_LIVE_ZAI='1'
export LARI_TEST_LIVE_ZAI_MODEL='<model id>'
export LARI_TEST_LIVE_ZAI_EMBED_MODEL='<embedding model id>'
export LARI_TEST_LIVE_ZAI_STEPS='readonly'   # free steps first
dotnet run --project Lari/Lari.AI.Providers.ZAI.Tests -- --filter-class "*ZaiLiveContractTests"
unset LARI_TEST_LIVE_ZAI_STEPS      # then the whole suite
dotnet run --project Lari/Lari.AI.Providers.ZAI.Tests -- --filter-class "*ZaiLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.ZAI.Tests`. Add `export LARI_TEST_LIVE_ZAI_TOOLS='1'` to include the tool scenario.

- The adapter's model list is static (the single configured model, no request), so `ListsModels` proves nothing about the Z.AI catalog; it records that fact. Z.AI publishes no prices through its API, so the pricing check only records whether the configured model has a seeded price (an unpriced model is a finding to record, not a failure).
- An HTTP error from Z.AI becomes an exception message that embeds the upstream body (bounded to 2,000 characters); the suite redacts everything it prints.

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_ZAI@}`), check the provider dashboard and revoke or rotate the key.

### Pollinations suite

Suite: `Lari/Lari.AI.Providers.Pollinations.Tests/Live/PollinationsLiveContractTests.cs`. Chat, streaming, one tool round trip, one embedding, the model catalog and its prices, the bad-key mapping, one small image and one short speech phrase against `https://gen.pollinations.ai`. Video is excluded for cost.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_POLLINATIONS` | `1` | The switch. |
| `LARI_TEST_LIVE_POLLINATIONS_API_KEY` | your key | Set with `set_live_secret`. The shared gate requires a key; a keyless run is not supported by the suite. |
| `LARI_TEST_LIVE_POLLINATIONS_MODEL` | a model id you choose | Required, no default. A free model is fine. |
| `LARI_TEST_LIVE_POLLINATIONS_EMBED_MODEL` | an embedding model id | Optional. Without it the embedding scenario is skipped with a message naming the variable. |
| `LARI_TEST_LIVE_POLLINATIONS_IMAGE_MODEL` | an image model id | Optional. Default is the adapter default (`zimage`). |
| `LARI_TEST_LIVE_POLLINATIONS_SPEECH_MODEL` | a speech model id | Optional. Default is the adapter default (`openai/tts-1`). |
| `LARI_TEST_LIVE_POLLINATIONS_MAX_COST_USD` | `0.05` (default) | Cap on the sum of the declared estimates. Raise it only on purpose. |
| `LARI_TEST_LIVE_POLLINATIONS_MAX_SECONDS` | `60` (default) | Time limit per scenario. |
| `LARI_TEST_LIVE_POLLINATIONS_STEPS` | empty, a list, `all` or `readonly` | Steps: `models`, `completion`, `streaming`, `tools`, `embeddings`, `errors`, `image`, `speech`. `readonly` selects `models` and `errors`. |
| `LARI_TEST_LIVE_POLLINATIONS_BASE_URL` | unset | Unset means `https://gen.pollinations.ai`; a value that is not https is refused. |

**Cost.** Declared estimates: 0.005 USD for each of `completion`, `streaming` and `tools`, 0.002 USD for `embeddings`, 0.02 USD for `image` (the budget for the suite), 0.01 USD for `speech`, nothing for `models` and `errors`: a default run declares 0.047 USD against the cap of 0.05 USD, so the default cap fits one pass of every scenario and nothing more. With free models the real cost is zero; record what the dashboard shows. The adapter makes one attempt per call in this suite (`MaxRetries` is set to 1), so nothing is charged twice by a retry.

Dry run (no key, no network):

```bash
export LARI_TEST_LIVE_POLLINATIONS_DRYRUN='1'
dotnet run --project Lari/Lari.AI.Providers.Pollinations.Tests -- --filter-class "*PollinationsLiveContractTests"
unset LARI_TEST_LIVE_POLLINATIONS_DRYRUN
```

Expect every scenario to print `PASSED (dry run)`. The suite's own guards are tested by `PollinationsLiveHarnessTests`, which always runs with the other offline tests.

Live run (`set_live_secret` is defined in [Other provider suites](#other-provider-suites); it asks for the secret with `read -s`, so it is not echoed or saved in the history):

```bash
set_live_secret 'Pollinations API key' 'LARI_TEST_LIVE_POLLINATIONS_API_KEY'
export LARI_TEST_LIVE_POLLINATIONS='1'
export LARI_TEST_LIVE_POLLINATIONS_MODEL='<model id>'
export LARI_TEST_LIVE_POLLINATIONS_EMBED_MODEL='<embedding model id>'
export LARI_TEST_LIVE_POLLINATIONS_STEPS='readonly'   # free steps first
dotnet run --project Lari/Lari.AI.Providers.Pollinations.Tests -- --filter-class "*PollinationsLiveContractTests"
unset LARI_TEST_LIVE_POLLINATIONS_STEPS      # then the whole suite
dotnet run --project Lari/Lari.AI.Providers.Pollinations.Tests -- --filter-class "*PollinationsLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.Pollinations.Tests`. The tool scenario runs by default (the guide lists tool-call payloads for this adapter); drop `tools` from the steps if the chat model cannot call tools. To skip the paid scenarios set `export LARI_TEST_LIVE_POLLINATIONS_STEPS='models,completion,streaming,errors'`.

- The image scenario sends the aspect ratio `1:1`, the smallest size the adapter maps (1024x1024; the adapter has no smaller one), one image, and checks a non-empty body whose content type starts with `image/` and whose bytes start with a PNG, JPEG or WebP signature. The speech scenario sends one short phrase with the adapter's default voice and checks non-empty audio with an `audio/*` content type.
- The model catalog merges several discovery endpoints; only `/v1/models` is required. The `models` step also records how many models carry a price and whether the configured one does.
- The streaming scenario records whether usage arrives in the stream: the adapter skips a usage-only chunk, so usage in the stream is expected to be absent.

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_POLLINATIONS@}`), check the provider dashboard and revoke or rotate the key.

### Vertex AI suite

Suite: `Lari/Lari.AI.Providers.Google.Tests/Live/VertexLiveContractTests.cs`. Chat, streaming, one tool round trip, one embedding, the model list and the rejection of a project that does not exist, through the Google Cloud AI Platform SDK. There is no API key: the live run uses Application Default Credentials.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_VERTEX` | `1` | The switch. |
| `LARI_TEST_LIVE_VERTEX_PROJECT_ID` | your test project id | Required. A dedicated project with a budget alert. Redacted from everything the suite prints. |
| `LARI_TEST_LIVE_VERTEX_LOCATION` | a region | Required, for example the region where your chosen model is available. |
| `LARI_TEST_LIVE_VERTEX_MODEL` | a Gemini model id | Required, no default in the suite. The cheapest Gemini model available to the project. |
| `LARI_TEST_LIVE_VERTEX_EMBED_MODEL` | an embedding model id | Optional. Without it the embedding scenario is skipped with a message naming the variable. |
| `LARI_TEST_LIVE_VERTEX_MAX_COST_USD` | `0.05` (default) | Cap on the sum of the declared estimates. The key check of the shared gate is not used: the cap is compared the same way. |
| `LARI_TEST_LIVE_VERTEX_MAX_SECONDS` | `60` (default) | Time limit per scenario. |
| `LARI_TEST_LIVE_VERTEX_STEPS` | empty, a list, `all` or `readonly` | Steps: `models`, `completion`, `streaming`, `tools`, `embeddings`, `errors`. `readonly` selects `models` and `errors`. |
| `Application Default Credentials` | your own sign-in | See the command below. No key is read from, or written to, a repository file. |

**Cost.** Declared estimates: 0.005 USD for each of `completion`, `streaming` and `tools`, 0.002 USD for `embeddings`, nothing for `models` and `errors` (a default run declares 0.017 USD against the cap of 0.05 USD). The real cost is a small fraction of a cent at 64 output tokens per call for a Flash-class model; read it from the Cloud Billing reports (they can lag by hours). Give the dedicated project a budget alert at 5 USD.

Dry run (no credentials, no network):

```bash
export LARI_TEST_LIVE_VERTEX_DRYRUN='1'
dotnet run --project Lari/Lari.AI.Providers.Google.Tests -- --filter-class "*VertexLiveContractTests"
unset LARI_TEST_LIVE_VERTEX_DRYRUN
```

Expect every scenario to print `PASSED (dry run)`. The dry run uses in-process fakes of the SDK clients, not a fake HTTP upstream (the SDK does not use HTTP the way the other suites do). The suite's own guards are tested by `VertexLiveHarnessTests`, which always runs with the other offline tests.

Live run (`set_live_secret` is defined in [Other provider suites](#other-provider-suites); it asks for the secret with `read -s`, so it is not echoed or saved in the history):

```bash
# Application Default Credentials of a service account that has only the Vertex AI user role in the dedicated project.
# Impersonation needs no key file; if you must use a key file, keep it outside the repository and point GOOGLE_APPLICATION_CREDENTIALS at it.
gcloud auth application-default login --impersonate-service-account=<service-account-email>
export LARI_TEST_LIVE_VERTEX_PROJECT_ID='<project id>'
export LARI_TEST_LIVE_VERTEX='1'
export LARI_TEST_LIVE_VERTEX_LOCATION='<region>'
export LARI_TEST_LIVE_VERTEX_MODEL='<model id>'
export LARI_TEST_LIVE_VERTEX_EMBED_MODEL='<embedding model id>'
export LARI_TEST_LIVE_VERTEX_STEPS='readonly'   # free steps first
dotnet run --project Lari/Lari.AI.Providers.Google.Tests -- --filter-class "*VertexLiveContractTests"
unset LARI_TEST_LIVE_VERTEX_STEPS      # then the whole suite
dotnet run --project Lari/Lari.AI.Providers.Google.Tests -- --filter-class "*VertexLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.Google.Tests`. A model without tool support makes the `tools` scenario fail: drop `tools` from `LARI_TEST_LIVE_VERTEX_STEPS` in that case.

- The adapter lists the project's own Model Registry entries filtered by `gemini` (`ModelService.ListModels`), not the Google publisher models, so an empty list, or a list without the configured model, is expected: `ListsModels` records the count and whether the configured model is listed and does not fail on it.
- `RejectsABadCredential` calls the chat client with a project id that does not exist (`lari-live-no-such-project-<random>`). The adapter must map the failure to a stable category (`Unauthorized` or `InvalidRequest` are accepted and recorded), and the message must not contain the real project id, a token (`ya29.`), a key or a 12-digit account number. The adapter passes the gRPC status detail through, so a message that names the bad project is expected. The check fails when the redactor would change the message; a false positive is possible if the text says "token" or "secret" next to a long word, so read the message before recording a Failed.
- The embedding generator does not normalize gRPC errors, so a failed embedding call surfaces as the raw SDK exception; the suite redacts everything it prints.
- A Gemini model that thinks by default can spend the 64 output tokens before answering. The suite accepts an empty answer only with the finish reason `Length` and records it.

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_VERTEX@}`), check the provider dashboard and revoke or rotate the key.

### AWS Bedrock suite

Suite: `Lari/Lari.AI.Providers.Amazon.Tests/Live/BedrockLiveContractTests.cs`. Chat (Converse), streaming (ConverseStream), one tool round trip, one embedding (InvokeModel), the foundation model list and the rejection of a model the account cannot use. There is no API key: the live run uses the standard AWS credential chain or a named profile.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_BEDROCK` | `1` | The switch. |
| `LARI_TEST_LIVE_BEDROCK_REGION` | a region | Required. The region where the chosen model is enabled. |
| `LARI_TEST_LIVE_BEDROCK_MODEL` | a model id or inference profile | Required, no default in the suite. A model enabled for the account that supports Converse (and tool use, for the `tools` step). |
| `LARI_TEST_LIVE_BEDROCK_PROFILE` | an AWS profile name | Optional. Maps to `BedrockOptions.ProfileName`. Without it the standard credential chain is used (environment variables, shared files, SSO, role). |
| `LARI_TEST_LIVE_BEDROCK_EMBED_MODEL` | an embedding model id | Optional. Without it the embedding scenario is skipped with a message naming the variable. |
| `LARI_TEST_LIVE_BEDROCK_NO_ACCESS_MODEL` | a model id | Optional. A model id the account cannot use, for the bad-credential scenario. Default: an id that does not exist (`lari.live-test-no-access-v1:0`), which Bedrock answers with a validation error. |
| `LARI_TEST_LIVE_BEDROCK_MAX_COST_USD` | `0.05` (default) | Cap on the sum of the declared estimates. |
| `LARI_TEST_LIVE_BEDROCK_MAX_SECONDS` | `60` (default) | Time limit per scenario. |
| `LARI_TEST_LIVE_BEDROCK_STEPS` | empty, a list, `all` or `readonly` | Steps: `models`, `completion`, `streaming`, `tools`, `embeddings`, `errors`. `readonly` selects `models` and `errors`. |

**Cost.** Declared estimates: 0.005 USD for each of `completion`, `streaming` and `tools`, 0.002 USD for `embeddings`, nothing for `models` and `errors` (a default run declares 0.017 USD against the cap of 0.05 USD). The real cost is a small fraction of a cent at 64 output tokens per call on a small model; read it from AWS Cost Explorer (it can lag by a day). Create a budget alert at 5 USD in the dedicated account. The suite sets the SDK retry count to 0 so that a throttled call is not repeated.

Dry run (no credentials, no network):

```bash
export LARI_TEST_LIVE_BEDROCK_DRYRUN='1'
dotnet run --project Lari/Lari.AI.Providers.Amazon.Tests -- --filter-class "*BedrockLiveContractTests"
unset LARI_TEST_LIVE_BEDROCK_DRYRUN
```

Expect every scenario to print `PASSED (dry run)`. The dry run uses in-process fakes of the SDK clients, not a fake HTTP upstream (the SDK does not use HTTP the way the other suites do). The suite's own guards are tested by `BedrockLiveHarnessTests`, which always runs with the other offline tests.

Live run (`set_live_secret` is defined in [Other provider suites](#other-provider-suites); it asks for the secret with `read -s`, so it is not echoed or saved in the history):

```bash
# Sign in the way you normally do, with a role or user limited to Bedrock invoke and list permissions in the dedicated account:
aws sso login --profile <profile>
export LARI_TEST_LIVE_BEDROCK_PROFILE='<profile>'
# or, with access keys instead of a profile (use the helper; never type a key on the command line):
# set_live_secret 'AWS access key id' 'AWS_ACCESS_KEY_ID'; set_live_secret 'AWS secret access key' 'AWS_SECRET_ACCESS_KEY'
export LARI_TEST_LIVE_BEDROCK='1'
export LARI_TEST_LIVE_BEDROCK_REGION='<region>'
export LARI_TEST_LIVE_BEDROCK_MODEL='<model id>'
export LARI_TEST_LIVE_BEDROCK_EMBED_MODEL='<embedding model id>'
export LARI_TEST_LIVE_BEDROCK_STEPS='readonly'   # free steps first
dotnet run --project Lari/Lari.AI.Providers.Amazon.Tests -- --filter-class "*BedrockLiveContractTests"
unset LARI_TEST_LIVE_BEDROCK_STEPS      # then the whole suite
dotnet run --project Lari/Lari.AI.Providers.Amazon.Tests -- --filter-class "*BedrockLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.Amazon.Tests`. A model without tool support (Titan Text, for example) makes the `tools` scenario fail: drop `tools` from `LARI_TEST_LIVE_BEDROCK_STEPS` in that case.

- `ListsModels` lists the foundation models of the region with text output (`bedrock:ListFoundationModels`). An inference profile id (for example one that starts with a region prefix) is not a foundation model id, so it may be absent from the list: that is recorded, not failed.
- The adapter's embedding generator ignores `BedrockOptions.ProfileName` (it only reads access key options), so the live embedding scenario builds the runtime client itself from the same credentials as the chat client and hands it to the generator.
- `RejectsABadCredential` uses a model the account cannot use. The adapter must map the failure to a stable category (`Unauthorized` for `AccessDeniedException`, `InvalidRequest` for a validation error; both are accepted and recorded) and the message must carry no key, token, 12-digit account number or ARN. The adapter puts the SDK message in its own message, so this is the check that it stays clean. The check fails when the redactor would change the message; a false positive is possible if the text says "token" or "secret" next to a long word, so read the message before recording a Failed.
- If the account has no model access enabled yet, `completion` fails with an access error: enable model access in the Bedrock console for the chosen region first (a one-time step on the AWS side).

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_BEDROCK@}`), check the provider dashboard and revoke or rotate the key.

### Runway suite

Suite: `Lari/Lari.AI.Providers.Runway.Tests/Live/RunwayLiveContractTests.cs`. One text-to-video job (the shortest duration the adapter sends) submitted and its status read once, optionally waited for and downloaded, and the bad-key mapping, against `https://api.dev.runwayml.com`.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_RUNWAY` | `1` | The switch. |
| `LARI_TEST_LIVE_RUNWAY_API_KEY` | your key | Set with `set_live_secret`. Use an organization with a small prepaid credit balance. |
| `LARI_TEST_LIVE_RUNWAY_COST_USD` | the cost of one render, in US dollars | Required by `submit` and `render`, no default, so those scenarios stay skipped until you set it on purpose. Read the figure from Runway's current pricing for the model and duration you run (the adapter sends 2 seconds, the lowest value it allows, with the default model). |
| `LARI_TEST_LIVE_RUNWAY_MAX_COST_USD` | at least `COST_USD` | Default `0.05`, which is below any render: raise it on purpose. Each of `submit` and `render` submits its own job and declares `COST_USD`, so running both needs twice the figure. |
| `LARI_TEST_LIVE_RUNWAY_WAIT` | `1` | Optional. Lets the `render` scenario wait for the render and download the video. Without it only `submit` and `errors` can run. |
| `LARI_TEST_LIVE_RUNWAY_MODEL` | a model id | Optional. Default is the adapter default (`gen4.5`). |
| `LARI_TEST_LIVE_RUNWAY_MAX_SECONDS` | `60` (default) | Time limit per scenario. Raise it (for example `600`) for the `render` scenario, whose polling runs every 5 seconds until the render ends. |
| `LARI_TEST_LIVE_RUNWAY_STEPS` | empty, a list, `all` or `readonly` | Steps: `submit`, `render`, `errors`. `readonly` selects only `errors`. Run `submit` first on its own. |
| `LARI_TEST_LIVE_RUNWAY_BASE_URL` | unset | Unset means `https://api.dev.runwayml.com`; a value that is not https is refused. |

**Cost.** A render is billed. The adapter has no cancel route, so a job that is submitted runs to completion and is billed even if the suite stops waiting for it: treat the cost of `submit` as the cost of a full render, which is why it declares `COST_USD` too. `errors` is free (a bad key is refused with 401 before a job exists). The budget for these two suites is 1.50 USD for Runway and OpenAI together (one short render at most about 1.00 USD; the Runway pricing guide lists the default `gen4.5` at 12 credits per second and a credit at 0.01 USD, so the 2-second render the adapter sends is about 0.24 USD). The Runway dashboard shows the actual charge.

Dry run (no key, no network):

```bash
export LARI_TEST_LIVE_RUNWAY_DRYRUN='1'
dotnet run --project Lari/Lari.AI.Providers.Runway.Tests -- --filter-class "*RunwayLiveContractTests"
unset LARI_TEST_LIVE_RUNWAY_DRYRUN
```

Expect every scenario to print `PASSED (dry run)`. The suite's own guards are tested by `RunwayLiveHarnessTests`, which always runs with the other offline tests.

Live run (`set_live_secret` is defined in [Other provider suites](#other-provider-suites); it asks for the secret with `read -s`, so it is not echoed or saved in the history):

```bash
set_live_secret 'Runway API key' 'LARI_TEST_LIVE_RUNWAY_API_KEY'
export LARI_TEST_LIVE_RUNWAY='1'
export LARI_TEST_LIVE_RUNWAY_COST_USD='<cost of one render>'
export LARI_TEST_LIVE_RUNWAY_MAX_COST_USD='<at least that cost>'
export LARI_TEST_LIVE_RUNWAY_STEPS='readonly'   # free steps first
dotnet run --project Lari/Lari.AI.Providers.Runway.Tests -- --filter-class "*RunwayLiveContractTests"
unset LARI_TEST_LIVE_RUNWAY_STEPS      # then the whole suite
dotnet run --project Lari/Lari.AI.Providers.Runway.Tests -- --filter-class "*RunwayLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.Runway.Tests`. First run only `export LARI_TEST_LIVE_RUNWAY_STEPS='submit'`. To wait for the render and download it, add `render`, set `export LARI_TEST_LIVE_RUNWAY_WAIT='1'`, raise `LARI_TEST_LIVE_RUNWAY_MAX_SECONDS` and set a cap that covers two jobs.

- The task id is never printed; the result line shows only its length. The job keeps running on Runway after the scenario, and its output URL expires within one to two days.
- The adapter's two supported ratios (`16:9`, `9:16`) have the same pixel count, so no lower resolution can be chosen. The duration is the adapter's lower clamp, 2 seconds: if the provider rejects it for the model you chose, the scenario fails with the provider's message and the accepted minimum depends on the model.
- The value of `RunwayOptions.ApiVersion` that is sent in `X-Runway-Version` (default `2024-11-06`) is printed on the result line of `submit` and `render`.
- The `render` scenario downloads through the adapter's own downloader: https only, a host on `RunwayOptions.DownloadHostAllowlist`, a size cap and an MP4 signature check. An output host that is not on the list is a finding, not something to widen silently.

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_RUNWAY@}`), check the provider dashboard and revoke or rotate the key.

### OpenAI suite

Suite: `Lari/Lari.AI.Providers.OpenAI.Tests/Live/OpenAILiveContractTests.cs`. One short text-to-speech phrase, one small image and the bad-key mapping against `https://api.openai.com/v1`. The OpenAI package has no chat client, so there is no chat scenario.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_OPENAI` | `1` | The switch. |
| `LARI_TEST_LIVE_OPENAI_API_KEY` | your key | Set with `set_live_secret`. Use a project key with a project spending limit. |
| `LARI_TEST_LIVE_OPENAI_SPEECH_MODEL` | a text-to-speech model id | Required by the speech scenario, no default in the suite. The cheapest model you accept. |
| `LARI_TEST_LIVE_OPENAI_IMAGE_MODEL` | an image model id | Required by the image scenario, no default in the suite. |
| `LARI_TEST_LIVE_OPENAI_IMAGE_COST_USD` | the cost of one image | Optional, default `0.05`. The image scenario declares this figure and skips itself when the cap is lower. Correct it from the dashboard after the run. |
| `LARI_TEST_LIVE_OPENAI_MAX_COST_USD` | `0.05` (default) | The default fits the image or the speech scenario but not both (0.05 + 0.01): the second one stops with a message. Set `0.10` to run both. |
| `LARI_TEST_LIVE_OPENAI_MAX_SECONDS` | `60` (default) | Time limit per scenario. |
| `LARI_TEST_LIVE_OPENAI_STEPS` | empty, a list, `all` or `readonly` | Steps: `speech`, `image`, `errors`. `readonly` selects only `errors`. |
| `LARI_TEST_LIVE_OPENAI_BASE_URL` | unset | Unset means `https://api.openai.com/v1`; a value that is not https is refused. |

**Cost.** Declared estimates: 0.01 USD for `speech`, `LARI_TEST_LIVE_OPENAI_IMAGE_COST_USD` (default 0.05 USD) for `image`, nothing for `errors`; a run of both needs a cap of 0.10 USD. Image and speech create no server-side resources, so there is nothing to clean up. OpenAI is expected to stay under 0.10 USD; the usage page of the project shows the actual cost.

Dry run (no key, no network):

```bash
export LARI_TEST_LIVE_OPENAI_DRYRUN='1'
export LARI_TEST_LIVE_OPENAI_MAX_COST_USD='0.10'
dotnet run --project Lari/Lari.AI.Providers.OpenAI.Tests -- --filter-class "*OpenAILiveContractTests"
unset LARI_TEST_LIVE_OPENAI_DRYRUN LARI_TEST_LIVE_OPENAI_MAX_COST_USD
```

Expect every scenario to print `PASSED (dry run)`. The suite's own guards are tested by `OpenAILiveHarnessTests`, which always runs with the other offline tests.

Live run (`set_live_secret` is defined in [Other provider suites](#other-provider-suites); it asks for the secret with `read -s`, so it is not echoed or saved in the history):

```bash
set_live_secret 'OpenAI API key' 'LARI_TEST_LIVE_OPENAI_API_KEY'
export LARI_TEST_LIVE_OPENAI='1'
export LARI_TEST_LIVE_OPENAI_SPEECH_MODEL='<speech model id>'
export LARI_TEST_LIVE_OPENAI_IMAGE_MODEL='<image model id>'
export LARI_TEST_LIVE_OPENAI_MAX_COST_USD='0.10'
export LARI_TEST_LIVE_OPENAI_STEPS='readonly'   # free steps first
dotnet run --project Lari/Lari.AI.Providers.OpenAI.Tests -- --filter-class "*OpenAILiveContractTests"
unset LARI_TEST_LIVE_OPENAI_STEPS      # then the whole suite
dotnet run --project Lari/Lari.AI.Providers.OpenAI.Tests -- --filter-class "*OpenAILiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.OpenAI.Tests`. The speech client makes one attempt per call (`MaxRetries` is 0), so a rate limit fails the scenario instead of repeating a charged call.

- The image scenario sends the aspect ratio `1:1`, the smallest size the adapter maps (1024x1024), one image and the quality `low`. If the model you chose rejects one of these values the scenario fails with the provider's message. The result must be one non-empty image whose bytes start with a PNG, JPEG or WebP signature.
- The speech scenario sends the phrase "Hello." with the adapter's default voice and checks non-empty audio with an `audio/*` content type. The speech endpoint reports no usage, so only the byte count and content type are recorded.
- `RejectsABadKey` uses the speech client: HTTP 401 must map to the `Unauthorized` category and the key must not appear in the message.

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_OPENAI@}`), check the provider dashboard and revoke or rotate the key.

### Social and channel suites: the extra guards

The suites for social networks and message channels (Meta and Instagram, X and LinkedIn, TikTok and YouTube, WhatsApp and Email) publish or send content that other people can see, so they add guards on top of the rules above. The code is shared by source in `Lari/LiveSuiteShared` (`LiveGuards.cs`, `LiveDiRouting.cs`, `LiveMediaStorage.cs`) and linked into each test project.

- **No credentials in the repository.** Every token comes from an environment variable you set in your own terminal with `set_live_secret` (defined in [Other provider suites](#other-provider-suites)); the suites redact the token, the account, page, user, phone and author identifiers and any bearer token from everything they print, throw or write to the report. Post ids, permalinks and recipient addresses are never written: only their length and the states and codes the provider answered; a provider message that is written has its long digit runs masked.
- **Skipped, never failed.** Without `LARI_TEST_LIVE_<X>=1` and the variables a step needs, the step is skipped with a message that names the variable, and nothing is built or sent. A misspelled `_STEPS` value stops the run with an error.
- **Maximum actions.** `LARI_TEST_LIVE_<X>_MAX_ACTIONS` caps the provider actions of the whole run (each scenario declares its worst case before it starts; a scenario that would pass the cap is skipped and makes no request). A hard ceiling of 40 HTTP requests per action stops a runaway loop. Cleanup requests are not counted, so they still run when the budget is spent. `LARI_TEST_LIVE_<X>_MAX_SECONDS` (default 60) is the time limit of one scenario.
- **Visible content or a real message needs a second switch.** A suite that can publish to a real account refuses to do it unless a confirmation variable is exactly `1` (checked in the test and again in the scenario, before any client is built): `LARI_TEST_LIVE_<X>_ALLOW_PUBLIC_POST=1` for Instagram, X and LinkedIn, `LARI_TEST_LIVE_TIKTOK_ALLOW_DIRECT=1` for a TikTok direct post (private privacy levels only), and `LARI_TEST_LIVE_<X>_ALLOW_SEND=1` for the WhatsApp and Email suites, which send real messages to a recipient you own. Where the platform offers a private, draft, unlisted or scheduled-and-deleted mode that is the default and needs no switch: Facebook never publishes to the Page (apart from the optional 3-minute schedule probe above, which needs the switch), TikTok uploads to the inbox as a draft, and YouTube uploads `private` and deletes the video. In the dry run nothing real is published, so the switches are satisfied.
- **Cleanup.** What a suite creates is removed at the end of its scenario, in a `finally`, with its own 30-second deadline, and cleanup never throws. An object that could not be removed is listed by a placeholder as a leftover and the scenario fails loudly, because a leftover scheduled post would publish later.
- **Result report.** Provider facts that the documentation does not pin down (for example a field name or a route) are reported, not asserted: the scenario prints them on its result line and, when `LARI_TEST_LIVE_<X>_REPORT_FILE` names a file, appends them as a Markdown row `| step | observation | value |` (redacted). A scenario asserts only invariants: a stable error code is present, a token is not in a message, the cleanup was attempted. In the social suites the observed code of a rejected call is the uniform code (`unauthorized`, `forbidden`, `rate_limited`, `invalid_request`, `server_error`, `transport_error`) or the platform code that refines it, and `PublishResult.ErrorKind`, `HttpStatus` and `RetryAfter` are the values reported for a rate limit; a bare numeric status is not a code (see [Publish failures](../social/index.md#publish-failures-retry-after-and-reconciliation)).
- **Dry run.** `LARI_TEST_LIVE_<X>_DRYRUN=1` runs every scenario against a local fake on a host ending in `.invalid` with a fake token; every client of the dependency injection container is routed through the same host guard, so any other host is refused before a request can leave the process. The fakes are the adapters' own assumptions of the wire shape, not recordings.

### Meta (Facebook Page) suite

Suite: `Lari/Lari.AI.Social.Meta.Tests/Live/MetaLiveContractTests.cs`. It builds the real `AddMeta` container (so the registered no-redirect handlers and timeouts are part of what is verified) and drives `MetaContentPublishingAdapter`, `MetaPublishingStatusAdapter` and `IFacebookPostDeleteClient` against a **dedicated test Page**. **It never publishes to the Page:** every post is unpublished (`published=false`), scheduled 72 hours ahead, or a Reel draft, and each is deleted at the end of its scenario.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_META` | `1` | The switch. |
| `LARI_TEST_LIVE_META_API_KEY` | a Page access token | Set with `set_live_secret`. See "Getting a token" below. |
| `LARI_TEST_LIVE_META_PAGE_ID` | the numeric id of the test Page | Required by every step. Redacted from all output. |
| `LARI_TEST_LIVE_META_STEPS` | empty, a list, `all` or `readonly` | Steps: `unpublished-text`, `unpublished-link`, `unpublished-photo`, `scheduled-text`, `scheduled-photo`, `scheduled-reel`, `delete-scheduled`, `delete-reel`, `binary-photo`, `branded-content`, `ai-label`, `reel-draft`, `bad-token`. `readonly` selects only `bad-token`. |
| `LARI_TEST_LIVE_META_MAX_ACTIONS` | `60` (default) | Provider actions per run; see the shared guards. |
| `LARI_TEST_LIVE_META_MAX_SECONDS` | `60` (default) | Per scenario; Reel scenarios get six times this. |
| `LARI_TEST_LIVE_META_API_VERSION` | for example `v27.0` | Optional. Default is the adapter default (`v27.0`). |
| `LARI_TEST_LIVE_META_IMAGE_URL` | a public https image URL you control | Required by `unpublished-photo` and `branded-content`. Facebook fetches it. |
| `LARI_TEST_LIVE_META_VIDEO_FILE` | path of a small local MP4 | Required by `scheduled-reel`, `delete-reel` and `reel-draft` (optional for `ai-label`). Meets the Reel spec (3 to 90 seconds, 9:16); at most 64 MiB is served. |
| `LARI_TEST_LIVE_META_SPONSOR_ID` | numeric Page id | Required by `branded-content`: a Page you control that can be tagged as the sponsor. |
| `LARI_TEST_LIVE_META_SCHEDULE_HOURS` | `72` (default) | How far ahead scheduled posts are placed (at least 1). |
| `LARI_TEST_LIVE_META_ALLOW_PUBLIC_POST` | `1` | Optional. Without it the 3-minute schedule probe of `scheduled-text` is not attempted (recorded as such); with it, an accepted probe post is deleted at once. Nothing else in the Facebook suite needs it. |
| `LARI_TEST_LIVE_META_REPORT_FILE` | a path | Optional. Appends the observations as Markdown rows. |
| `LARI_TEST_LIVE_META_BASE_URL` | unset | Unset means `https://graph.facebook.com`; a value that is not https is refused. |

**Getting a token (general terms).** Create a Meta developer app (development mode is enough), add a Facebook Page that only you administer and nobody follows, and generate a Page access token for that Page with the Page publishing permissions through the app's token tooling, preferably a long-lived one. Use the Page of a throwaway account, never a production Page. Whether the permissions need app review for the scheduled and Reel steps is itself something the run records. Revoke the token when you are done.

**Expected side effects.** Unpublished posts, scheduled posts and Reel drafts appear briefly in the Page's publishing tools and are deleted; nothing is shown to followers. The `same_key_second_publish` observation deliberately publishes a second unpublished object with the same idempotency key (the adapter sends no idempotency header) and deletes it too. The out-of-window schedule attempts are recorded: the attempt 400 days ahead always runs (a post that far ahead cannot go public by accident); the attempt 3 minutes ahead runs only with `LARI_TEST_LIVE_META_ALLOW_PUBLIC_POST=1`, because a post that Graph accepted and that could not be deleted would publish within minutes, and an accepted post is deleted at once. The scheduled steps run only after the same run proved that an unpublished post can be created and deleted, so a scheduled post that cannot be removed is never created blindly.

**Cleanup.** Automatic, as described above. If a scenario reports `cleanup=INCOMPLETE`, open the Page's publishing tools (Scheduled posts, Drafts, Reels) and delete the listed objects by hand before the scheduled time.

Dry run (no token, no network):

```bash
export LARI_TEST_LIVE_META_DRYRUN='1'
dotnet run --project Lari/Lari.AI.Social.Meta.Tests -- --filter-class "*MetaLiveContractTests"
unset LARI_TEST_LIVE_META_DRYRUN
```

Expect every scenario to print `PASSED (dry run)`. The guards are tested by `MetaLiveHarnessTests`, which always runs with the other offline tests.

Live run:

```bash
set_live_secret 'Facebook Page access token' 'LARI_TEST_LIVE_META_API_KEY'
export LARI_TEST_LIVE_META='1'
export LARI_TEST_LIVE_META_PAGE_ID='<test Page id>'
export LARI_TEST_LIVE_META_REPORT_FILE=/tmp/meta-live-report.md
export LARI_TEST_LIVE_META_STEPS='readonly'          # the bad-token step first
dotnet run --project Lari/Lari.AI.Social.Meta.Tests -- --filter-class "*MetaLiveContractTests"
export LARI_TEST_LIVE_META_STEPS='unpublished-text,delete-scheduled'   # then a few steps, then all
dotnet run --project Lari/Lari.AI.Social.Meta.Tests -- --filter-class "*MetaLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Social.Meta.Tests`. Run each step set once; a rate limit fails the scenario, so wait and run it again once instead of looping.

**What is reported and what is asserted.** Asserted: the unpublished text, link and photo posts are created, are not `Published` when read, and the scheduled post can be deleted; branded content on text and link and the AI label on text, link and photo are refused locally with their stable codes and no request; a bad token gives a stable code with no token in the message. Reported only: whether the photo endpoint accepts `published=false` with `scheduled_publish_time`, whether `video_state=SCHEDULED` is accepted for a Reel, the real minimum lead time and maximum horizon and the error returned outside them, the Reel `video_id` delete route and the answer for an object that is already gone, whether the bearer header is accepted for the multipart `source` upload, whether Graph accepts `sponsor_id` and what the Page needs, whether `is_ai_generated` is accepted on a Reel draft, the Reel status values, and whether a same-key second publish created a duplicate.

After the run remove the variables (`unset ${!LARI_TEST_LIVE_META@}`) and revoke the token.

### Instagram suite

Suite: `Lari/Lari.AI.Social.Meta.Tests/Live/InstagramLiveContractTests.cs`. One image published through the real `AddInstagram` container to a **dedicated private Instagram Business or Creator account**, its status and permalink read, a same-key retry after a simulated failure, and the bad-token mapping. Instagram publishes immediately and the adapter has no delete, so each publishing scenario also needs `LARI_TEST_LIVE_INSTAGRAM_ALLOW_PUBLIC_POST=1` and **leaves one post on the test account that you archive or delete by hand** (the run reports it as a leftover).

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_INSTAGRAM` | `1` | The switch. |
| `LARI_TEST_LIVE_INSTAGRAM_API_KEY` | an access token for the account | Set with `set_live_secret`. |
| `LARI_TEST_LIVE_INSTAGRAM_USER_ID` | the Instagram account id | Required. Redacted from all output. |
| `LARI_TEST_LIVE_INSTAGRAM_IMAGE_URL` | a public https image URL you control | Required by the publishing steps: Instagram fetches it. |
| `LARI_TEST_LIVE_INSTAGRAM_ALLOW_PUBLIC_POST` | `1` | The confirmation that you accept a real post on the test account. Without it the two publishing steps are skipped. |
| `LARI_TEST_LIVE_INSTAGRAM_STEPS` | empty, a list, `all` or `readonly` | Steps: `container-and-status`, `retry-reuses-container`, `bad-token`. `readonly` selects only `bad-token`. |
| `LARI_TEST_LIVE_INSTAGRAM_MAX_ACTIONS` | `6` (default) | At most two images are published in a full run. |
| `LARI_TEST_LIVE_INSTAGRAM_MAX_SECONDS`, `_API_VERSION`, `_REPORT_FILE`, `_BASE_URL` | as for the Meta suite | The default version is `v19.0`. |

**Getting a token (general terms).** Link a Page and an Instagram Business or Creator account that only you control, set the account to private, and generate an access token for it in a Meta developer app (development mode) with the Instagram content publishing permission. Whether one token also serves the Facebook suite (register table row 10) is recorded by comparing the two runs; use separate variables for the two suites. Revoke the token afterwards.

**Expected side effects.** `container-and-status` publishes one post; `retry-reuses-container` makes the first publish call fail before it is sent (simulated, nothing is published by it) and calls again with the same key: the report shows how many containers were created (1 means the second call reused the first) and whether the second call published. At most two posts remain on the account.

Dry run: `export LARI_TEST_LIVE_INSTAGRAM_DRYRUN='1'`, then `dotnet run --project Lari/Lari.AI.Social.Meta.Tests -- --filter-class "*InstagramLiveContractTests"`.

Live run:

```bash
set_live_secret 'Instagram access token' 'LARI_TEST_LIVE_INSTAGRAM_API_KEY'
export LARI_TEST_LIVE_INSTAGRAM='1'
export LARI_TEST_LIVE_INSTAGRAM_USER_ID='<test account id>'
export LARI_TEST_LIVE_INSTAGRAM_IMAGE_URL='<public https image url>'
export LARI_TEST_LIVE_INSTAGRAM_STEPS='readonly'
dotnet run --project Lari/Lari.AI.Social.Meta.Tests -- --filter-class "*InstagramLiveContractTests"
export LARI_TEST_LIVE_INSTAGRAM_STEPS='container-and-status'
export LARI_TEST_LIVE_INSTAGRAM_ALLOW_PUBLIC_POST='1'    # only when you accept one real post on the test account
dotnet run --project Lari/Lari.AI.Social.Meta.Tests -- --filter-class "*InstagramLiveContractTests"
```

After the run archive or delete the post(s) in the Instagram app, remove the variables (`unset ${!LARI_TEST_LIVE_INSTAGRAM@}`) and revoke the token.

### X suite

Suite: `Lari/Lari.AI.Social.X.Tests/Live/XLiveContractTests.cs`. It builds the real `AddX` container and drives `XContentPublishingAdapter` and `XPublishingStatusAdapter` against a **dedicated test account**. X has no private mode, so a post is visible to anyone who can see the account for the few seconds until the suite deletes it: use an account that exists only for testing and that nobody follows (protected posts if the account offers it), and set `LARI_TEST_LIVE_X_ALLOW_PUBLIC_POST=1` on purpose.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_X` | `1` | The switch. |
| `LARI_TEST_LIVE_X_API_KEY` | a user-context access token that may post | Set with `set_live_secret`. An app-only bearer token usually cannot post: the refusal is the first observation. |
| `LARI_TEST_LIVE_X_ALLOW_PUBLIC_POST` | `1` | Required by the three publishing steps; without it they are skipped. |
| `LARI_TEST_LIVE_X_STEPS` | empty, a list, `all` or `readonly` | Steps: `post-read-delete`, `same-key-twice`, `different-keys-same-text`, `bad-token`. `readonly` selects only `bad-token`. |
| `LARI_TEST_LIVE_X_MAX_ACTIONS` | `10` (default) | Provider actions per run; a full run uses at most 7. |
| `LARI_TEST_LIVE_X_MAX_SECONDS`, `_REPORT_FILE`, `_BASE_URL` | as for the Meta suite | `_BASE_URL` unset means `https://api.x.com`; non-https is refused. |

**Getting a token (general terms).** Create a developer project and app on a dedicated test account, enable user authentication with the write scope for posts (`tweet.write`, plus `tweet.read` and `users.read`), run the authorization flow once with that account and keep the resulting user access token. Which API access tier is needed to post and how many writes it allows is part of what the run reports: a tier that refuses writes makes the scenario fail, it is not silently skipped. Revoke the token afterwards.

**Expected side effects.** `post-read-delete` publishes one post, reads it, deletes it and reads it again. `same-key-twice` publishes the same text twice with the same idempotency key and records whether X returned the same post, a second post or an error (X usually rejects duplicate text). `different-keys-same-text` publishes the same text with two keys and records the second answer. Every post is deleted by a test-only `DELETE /2/tweets/{id}` (the adapter has no delete). The rate-limit response headers (`x-rate-limit-*`) and the HTTP statuses are recorded in the report.

**Cleanup.** Automatic. If a scenario reports `cleanup=INCOMPLETE`, delete the listed posts in the X app (text starting with `l4ri live contract check`).

Dry run: `export LARI_TEST_LIVE_X_DRYRUN='1'`, then `dotnet run --project Lari/Lari.AI.Social.X.Tests -- --filter-class "*XLiveContractTests"`; expect `PASSED (dry run)` for every scenario. The guards are tested by `XLiveHarnessTests`, which always runs.

Live run:

```bash
set_live_secret 'X user access token' 'LARI_TEST_LIVE_X_API_KEY'
export LARI_TEST_LIVE_X='1'
export LARI_TEST_LIVE_X_REPORT_FILE=/tmp/x-live-report.md
export LARI_TEST_LIVE_X_STEPS='readonly'
dotnet run --project Lari/Lari.AI.Social.X.Tests -- --filter-class "*XLiveContractTests"
export LARI_TEST_LIVE_X_STEPS='post-read-delete'
export LARI_TEST_LIVE_X_ALLOW_PUBLIC_POST='1'    # only for the dedicated test account
dotnet run --project Lari/Lari.AI.Social.X.Tests -- --filter-class "*XLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Social.X.Tests`. Then remove the variables (`unset ${!LARI_TEST_LIVE_X@}`) and revoke the token.

### LinkedIn suite

Suite: `Lari/Lari.AI.Social.LinkedIn.Tests/Live/LinkedInLiveContractTests.cs`. It builds the real `AddLinkedIn` container and drives `LinkedInContentPublishingAdapter` and `LinkedInPublishingStatusAdapter` against a **dedicated test member or organization**. The adapter posts with `PUBLIC` visibility and there is no private mode, so the same rules as for X apply: a test account that nobody follows, and `LARI_TEST_LIVE_LINKEDIN_ALLOW_PUBLIC_POST=1` on purpose.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_LINKEDIN` | `1` | The switch. |
| `LARI_TEST_LIVE_LINKEDIN_API_KEY` | an access token with the sharing scope | Set with `set_live_secret`. |
| `LARI_TEST_LIVE_LINKEDIN_AUTHOR_URN` | the author URN, for example the member or organization URN | Required by every step. Redacted from all output. |
| `LARI_TEST_LIVE_LINKEDIN_API_VERSION` | optional, default `202401` | The `LinkedIn-Version` header value. If `202401` is rejected, the corrected default needs a code change with a test. |
| `LARI_TEST_LIVE_LINKEDIN_ALLOW_PUBLIC_POST` | `1` | Required by the three publishing steps. |
| `LARI_TEST_LIVE_LINKEDIN_STEPS` | empty, a list, `all` or `readonly` | Steps: `post-read-delete`, `same-key-twice`, `different-keys-same-text`, `bad-token`. `readonly` selects only `bad-token`. |
| `LARI_TEST_LIVE_LINKEDIN_MAX_ACTIONS` | `10` (default) | Provider actions per run. |
| `LARI_TEST_LIVE_LINKEDIN_MAX_SECONDS`, `_REPORT_FILE`, `_BASE_URL` | as for the X suite | `_BASE_URL` unset means `https://api.linkedin.com`. |

**Getting a token (general terms).** Create a developer app, request the product that allows sharing content, authorize a test member (the member sharing scope) or a test organization page (the organization sharing scope and an administrator role) through the app's OAuth flow, and keep the access token and the author URN of that member or organization. Whether the product needs approval, which scope the token needs and the access token lifetime are part of what the run records. Revoke the token afterwards.

**Expected side effects.** Same as the X suite: one to two public posts at a time for a few seconds, each deleted by a test-only `DELETE /v2/ugcPosts/{urn}`. The report records the `LinkedIn-Version` value sent and the visibility the adapter sends. The adapter sends the documented dotted member names (`com.linkedin.ugc.ShareContent`, `com.linkedin.ugc.MemberNetworkVisibility`); a 400 on the first publish would show the `LinkedIn-Version` or product permission is wrong rather than the member names.

Dry run: `export LARI_TEST_LIVE_LINKEDIN_DRYRUN='1'`, then `dotnet run --project Lari/Lari.AI.Social.LinkedIn.Tests -- --filter-class "*LinkedInLiveContractTests"`.

Live run:

```bash
set_live_secret 'LinkedIn access token' 'LARI_TEST_LIVE_LINKEDIN_API_KEY'
export LARI_TEST_LIVE_LINKEDIN='1'
export LARI_TEST_LIVE_LINKEDIN_AUTHOR_URN='<author urn>'
export LARI_TEST_LIVE_LINKEDIN_STEPS='readonly'
dotnet run --project Lari/Lari.AI.Social.LinkedIn.Tests -- --filter-class "*LinkedInLiveContractTests"
export LARI_TEST_LIVE_LINKEDIN_STEPS='post-read-delete'
export LARI_TEST_LIVE_LINKEDIN_ALLOW_PUBLIC_POST='1'    # only for the dedicated test account
dotnet run --project Lari/Lari.AI.Social.LinkedIn.Tests -- --filter-class "*LinkedInLiveContractTests"
```

After the run remove the variables (`unset ${!LARI_TEST_LIVE_LINKEDIN@}`) and revoke the token.

### TikTok suite

Suite: `Lari/Lari.AI.Social.TikTok.Tests/Live/TikTokLiveContractTests.cs`. It builds the real `AddTikTok` container and drives `ITikTokClient` (creator info), `TikTokContentPublishingAdapter` and `TikTokPublishingStatusAdapter` against a **dedicated test creator account**. The default mode is `inbox`: the video lands as a **draft in the creator's inbox** and nothing is visible to anyone. TikTok drafts cannot be removed by the API, so each draft is listed as a leftover (`<tiktok-inbox-draft-N>`) that you delete in the TikTok app; this does not fail the run.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_TIKTOK` | `1` | The switch. |
| `LARI_TEST_LIVE_TIKTOK_API_KEY` | an access token for the creator account | Set with `set_live_secret`. |
| `LARI_TEST_LIVE_TIKTOK_OPEN_ID` | the creator's open id | Required by every step. Redacted from all output. |
| `LARI_TEST_LIVE_TIKTOK_VIDEO_FILE` | path of a few-second local MP4 | Required by `inbox-upload`, `same-key-twice` and `direct-private`. Meets TikTok's minimum video spec; at most 64 MiB is served. |
| `LARI_TEST_LIVE_TIKTOK_ALLOW_DIRECT` | `1` | Required by `direct-private`. Only for a private test account. |
| `LARI_TEST_LIVE_TIKTOK_STEPS` | empty, a list, `all` or `readonly` | Steps: `creator-info`, `inbox-upload`, `same-key-twice`, `direct-private`, `bad-token`. `readonly` selects `creator-info` and `bad-token`. |
| `LARI_TEST_LIVE_TIKTOK_MAX_ACTIONS` | `10` (default) | Provider actions per run. |
| `LARI_TEST_LIVE_TIKTOK_MAX_SECONDS`, `_REPORT_FILE`, `_BASE_URL` | as for the Meta suite | Upload scenarios get five times the time limit. `_BASE_URL` unset means `https://open.tiktokapis.com`. |

**Getting a token (general terms).** Register a developer app with the Content Posting product, add a test creator account as a sandbox or target user (or use a private account of your own), authorize it with the video upload scope (and the direct post scope for `direct-private`) through the app's OAuth flow, and keep the access token and the open id. Whether the app is audited, and therefore whether the restriction to private accounts applies, is recorded by `creator-info`. Revoke the token afterwards.

**Expected side effects.** `creator-info` is read-only (it shares the publish rate limit) and records the privacy levels, the maximum video duration and the comment, duet and stitch flags. `inbox-upload` and `same-key-twice` upload the file as an inbox draft (one and two drafts) and read the status adapter; the real status strings are recorded, and `same-key-twice` records whether the init endpoint honoured the `Idempotency-Key` header (`IdempotencyKeyHonoured` stays at its default false, so the suite never treats a retry as safe). `direct-private` chooses the most restrictive privacy level the creator info offers (`SELF_ONLY`, then `MUTUAL_FOLLOW_FRIENDS`, then `FOLLOWER_OF_CREATOR`) and sends nothing when only public levels are offered; the resulting post is visible only as that level allows and is deleted by you in the TikTok app.

**Cleanup.** Delete every draft and post listed as `leftover` in the TikTok app after the run.

Dry run: `export LARI_TEST_LIVE_TIKTOK_DRYRUN='1'`, then `dotnet run --project Lari/Lari.AI.Social.TikTok.Tests -- --filter-class "*TikTokLiveContractTests"`; expect `PASSED (dry run)`. The guards are tested by `TikTokLiveHarnessTests`, which always runs.

Live run:

```bash
set_live_secret 'TikTok access token' 'LARI_TEST_LIVE_TIKTOK_API_KEY'
export LARI_TEST_LIVE_TIKTOK='1'
export LARI_TEST_LIVE_TIKTOK_OPEN_ID='<creator open id>'
export LARI_TEST_LIVE_TIKTOK_STEPS='readonly'            # creator info and the bad token first
dotnet run --project Lari/Lari.AI.Social.TikTok.Tests -- --filter-class "*TikTokLiveContractTests"
export LARI_TEST_LIVE_TIKTOK_VIDEO_FILE='<path to a short mp4>'
export LARI_TEST_LIVE_TIKTOK_STEPS='inbox-upload,same-key-twice'
dotnet run --project Lari/Lari.AI.Social.TikTok.Tests -- --filter-class "*TikTokLiveContractTests"
```

Add `direct-private` and `export LARI_TEST_LIVE_TIKTOK_ALLOW_DIRECT='1'` only for a private test account. Build first with `dotnet build Lari/Lari.AI.Social.TikTok.Tests`. Then remove the variables (`unset ${!LARI_TEST_LIVE_TIKTOK@}`) and revoke the token.

### YouTube suite

Suite: `Lari/Lari.AI.Social.YouTube.Tests/Live/YouTubeLiveContractTests.cs`. It builds the real `AddYouTube` container and uploads **one tiny private video** (`youtube.privacy_status=private`, `made_for_kids=false`, `contains_synthetic_media=true`) to a **dedicated test channel**, reads its status, deletes it with the adapter's own `YouTubeDataApiVideoDeleteClient` (so the delete route and the `youtube.force-ssl` scope are verified too) and reads it again. The suite never sets another privacy status. It uploads at most once per run.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_YOUTUBE` | `1` | The switch. |
| `LARI_TEST_LIVE_YOUTUBE_API_KEY` | an OAuth access token for the test channel | Set with `set_live_secret`. Needs the upload scope and, for the delete, `youtube.force-ssl`. |
| `LARI_TEST_LIVE_YOUTUBE_VIDEO_FILE` | path of a tiny local MP4 | Required by the upload step. A few seconds and a few hundred kilobytes are enough; at most 64 MiB is served. |
| `LARI_TEST_LIVE_YOUTUBE_STEPS` | empty, a list, `all` or `readonly` | Steps: `private-upload-status-delete`, `bad-token`. `readonly` selects only `bad-token`. |
| `LARI_TEST_LIVE_YOUTUBE_MAX_ACTIONS` | `4` (default) | Provider actions per run. |
| `LARI_TEST_LIVE_YOUTUBE_MAX_SECONDS`, `_REPORT_FILE`, `_BASE_URL` | as for the Meta suite | The upload scenario gets five times the time limit. `_BASE_URL` unset means `https://www.googleapis.com`. |

**Getting a token (general terms).** In a Google Cloud project (a throwaway one) enable the YouTube Data API v3, create an OAuth client, run the consent flow once as the owner of a test channel with the upload and `youtube.force-ssl` scopes, and keep the resulting access token (it expires within about an hour). Use a channel that exists only for testing; an unverified API project may force uploads to private, which the report shows. Revoke the token afterwards.

**Quota.** According to the YouTube Data API quota documentation (Quota usage and "Determine quota cost"), a project has a default allocation of 10,000 units per day for the general endpoints, plus a separate bucket of 100 `videos.insert` calls per day. An upload costs 1 unit in that separate bucket, a delete (`videos.delete`) 50 units and a status read (`videos.list`) 1 unit, so a run uses about 51 units of the general pool and one upload of the bucket. The suite records its own estimate (`estimated_quota_units`): the general units of the delete and the status reads, plus the number of uploads against the separate allocation; the Google Cloud console shows the figure that counts. A second upload in the same run is refused.

**Cleanup.** The video is deleted by the scenario (with a second attempt in a `finally`). If the run reports a leftover (`<youtube-video-1>`), delete the private video in YouTube Studio.

Dry run: `export LARI_TEST_LIVE_YOUTUBE_DRYRUN='1'`, then `dotnet run --project Lari/Lari.AI.Social.YouTube.Tests -- --filter-class "*YouTubeLiveContractTests"`.

Live run:

```bash
set_live_secret 'YouTube OAuth access token' 'LARI_TEST_LIVE_YOUTUBE_API_KEY'
export LARI_TEST_LIVE_YOUTUBE='1'
export LARI_TEST_LIVE_YOUTUBE_STEPS='readonly'
dotnet run --project Lari/Lari.AI.Social.YouTube.Tests -- --filter-class "*YouTubeLiveContractTests"
export LARI_TEST_LIVE_YOUTUBE_VIDEO_FILE='<path to a tiny mp4>'
export LARI_TEST_LIVE_YOUTUBE_STEPS='private-upload-status-delete'
dotnet run --project Lari/Lari.AI.Social.YouTube.Tests -- --filter-class "*YouTubeLiveContractTests"
```

After the run remove the variables (`unset ${!LARI_TEST_LIVE_YOUTUBE@}`), revoke the token and compare the quota shown in the console with the estimate.

### WhatsApp suite

Suite: `Lari/Lari.AI.Channels.WhatsApp.Tests/Live/WhatsAppLiveContractTests.cs`. It drives `WhatsAppCloudApiClient` (`SendTemplateAsync`, `SendTextAsync`, `ResolveMediaAsync`, `DownloadMediaAsync`) against a **WhatsApp Business test number**. The client is built directly over a guarded handler chain, because the module registration pins the Graph host. Messages go only to the recipient you name (a number you own and added to the test number's allowed recipients) and only with `LARI_TEST_LIVE_WHATSAPP_ALLOW_SEND=1`; they carry an approved template or the text `l4ri live contract check` and a GUID. The webhook path is a manual procedure (below), not an automated step.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_WHATSAPP` | `1` | The switch. |
| `LARI_TEST_LIVE_WHATSAPP_API_KEY` | an access token of the test WhatsApp Business account | Set with `set_live_secret`. |
| `LARI_TEST_LIVE_WHATSAPP_PHONE_NUMBER_ID` | the test business phone number id | Required by every step. Redacted from all output. |
| `LARI_TEST_LIVE_WHATSAPP_TO` | a recipient number you own | Required by `template-send`, `text-send` and `bad-token`. Must be in the test number's allowed recipient list. Redacted. |
| `LARI_TEST_LIVE_WHATSAPP_ALLOW_SEND` | `1` | Required by `template-send` and `text-send`; without it they are skipped. |
| `LARI_TEST_LIVE_WHATSAPP_TEMPLATE`, `_TEMPLATE_LANGUAGE` | defaults `hello_world`, `en_US` | An approved template. Meta's `hello_world` exists on new test numbers; confirm at run time. |
| `LARI_TEST_LIVE_WHATSAPP_MEDIA_ID` | a media id of a message you sent from the phone to the test number | Required by `media-resolve`. Redacted. |
| `LARI_TEST_LIVE_WHATSAPP_MAX_MEDIA_BYTES` | `5242880` (default) | Size limit of the download. |
| `LARI_TEST_LIVE_WHATSAPP_API_VERSION` | default `v23.0` | The Graph version sent. |
| `LARI_TEST_LIVE_WHATSAPP_STEPS` | empty, a list, `all` or `readonly` | Steps: `template-send`, `text-send`, `media-resolve`, `bad-token`. `readonly` selects `media-resolve` and `bad-token`. |
| `LARI_TEST_LIVE_WHATSAPP_MAX_ACTIONS`, `_MAX_SECONDS`, `_REPORT_FILE`, `_BASE_URL` | as for the Meta suite | Default `_MAX_ACTIONS` is 6. `_BASE_URL` unset means `https://graph.facebook.com`. |

**Getting a token (general terms).** In a Meta developer app add the WhatsApp product, use the test business number and test WhatsApp Business account the product provides, add your own phone as an allowed recipient (it confirms with a code), and generate an access token for that account (a temporary one is enough for a run; a system user token lasts longer). Keep the phone number id from the same page. Revoke the token afterwards.

**Expected side effects.** `template-send` delivers one template message to your phone (it opens the conversation outside the 24-hour window). `text-send` sends one text: it is delivered only inside an open service window, which you open by replying to the template from the phone beforehand; otherwise the suite records the policy error Meta returns (HTTP status, numeric code and subcode, no message text). `media-resolve` needs a media id: send an image from your phone to the test number, read the media id from the webhook payload or the app dashboard, and set it; the suite resolves it, records the CDN host and sizes and downloads at most the size limit. The client sends the bearer token to the temporary media URL; the suite records that observation. `bad-token` sends nothing.

**Cleanup.** Nothing server-side to remove; delete the test messages from your phone if you wish.

Dry run: `export LARI_TEST_LIVE_WHATSAPP_DRYRUN='1'`, then `dotnet run --project Lari/Lari.AI.Channels.WhatsApp.Tests -- --filter-class "*WhatsAppLiveContractTests"`; expect `PASSED (dry run)` (the text step records the policy error of the fake). The guards are tested by `WhatsAppLiveHarnessTests`, which always runs.

Live run:

```bash
set_live_secret 'WhatsApp access token' 'LARI_TEST_LIVE_WHATSAPP_API_KEY'
export LARI_TEST_LIVE_WHATSAPP='1'
export LARI_TEST_LIVE_WHATSAPP_PHONE_NUMBER_ID='<test phone number id>'
export LARI_TEST_LIVE_WHATSAPP_TO='<your own number, digits only>'
export LARI_TEST_LIVE_WHATSAPP_STEPS='readonly'
dotnet run --project Lari/Lari.AI.Channels.WhatsApp.Tests -- --filter-class "*WhatsAppLiveContractTests"
export LARI_TEST_LIVE_WHATSAPP_STEPS='template-send'
export LARI_TEST_LIVE_WHATSAPP_ALLOW_SEND='1'    # one message to your own phone
dotnet run --project Lari/Lari.AI.Channels.WhatsApp.Tests -- --filter-class "*WhatsAppLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Channels.WhatsApp.Tests`. Then reply from the phone and run `text-send`, send an image and run `media-resolve` with its id. Then remove the variables (`unset ${!LARI_TEST_LIVE_WHATSAPP@}`) and revoke the token. The manual webhook check is described in the [WhatsApp guide](../channels/whatsapp.md#manual-webhook-check).

### Email suite

Suite: `Lari/Lari.AI.Channels.Email.Tests/Live/EmailLiveContractTests.cs`. It builds the real `AddEmail` container and drives `EmailChannelOutboundSender` with `SendGridEmailProviderClient`. The adapter does not use SendGrid's sandbox mode, so **a send is a real email**, and it goes only to the mailbox you name. A run accepts at most three real mails (`send-one` sends one, `same-key-twice` two) and the next send is refused before it leaves the process; the count is printed on the result line (`real_mails_accepted`).

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_EMAIL` | `1` | The switch. |
| `LARI_TEST_LIVE_EMAIL_API_KEY` | a SendGrid API key limited to Mail Send | Set with `set_live_secret`. |
| `LARI_TEST_LIVE_EMAIL_FROM` | a verified single sender of the account | Required. Redacted. |
| `LARI_TEST_LIVE_EMAIL_TO` | a mailbox you own | Required. Redacted. |
| `LARI_TEST_LIVE_EMAIL_ALLOW_SEND` | `1` | Required by `send-one`, `same-key-twice` and `unverified-sender` (which is expected to be refused but would send if the provider accepted it); without it they are skipped. |
| `LARI_TEST_LIVE_EMAIL_MAX_MAILS` | `3` (default) | Cap on accepted mails in a run. |
| `LARI_TEST_LIVE_EMAIL_STEPS` | empty, a list, `all` or `readonly` | Steps: `send-one`, `same-key-twice`, `unverified-sender`, `bad-key`. `readonly` selects only `bad-key`. |
| `LARI_TEST_LIVE_EMAIL_MAX_ACTIONS`, `_MAX_SECONDS`, `_REPORT_FILE`, `_BASE_URL` | as for the Meta suite | Default `_MAX_ACTIONS` is 6. `_BASE_URL` unset means `https://api.sendgrid.com`. |

**Getting a key (general terms).** Create a SendGrid account on the free tier, verify one single sender address you control (Sender Authentication), and create an API key with only the Mail Send permission. Delete the key afterwards.

**Expected side effects.** `send-one` delivers one mail with the subject `l4ri live contract check` to your mailbox and expects HTTP 202 with an `X-Message-Id` header. `same-key-twice` sends the same message twice with the same `X-Idempotency-Key`: SendGrid is not expected to deduplicate, so two mails arriving is the expected result; count them in the mailbox. `unverified-sender` sends from an address that is not a verified sender and expects a mapped 4xx; `bad-key` uses an invalid key and expects 401; neither delivers anything, and neither prints the key.

**Cleanup.** Delete the test mails from the mailbox.

Dry run: `export LARI_TEST_LIVE_EMAIL_DRYRUN='1'`, then `dotnet run --project Lari/Lari.AI.Channels.Email.Tests -- --filter-class "*EmailLiveContractTests"`.

Live run:

```bash
set_live_secret 'SendGrid API key' 'LARI_TEST_LIVE_EMAIL_API_KEY'
export LARI_TEST_LIVE_EMAIL='1'
export LARI_TEST_LIVE_EMAIL_FROM='<verified sender>'
export LARI_TEST_LIVE_EMAIL_TO='<your own mailbox>'
export LARI_TEST_LIVE_EMAIL_STEPS='readonly'
dotnet run --project Lari/Lari.AI.Channels.Email.Tests -- --filter-class "*EmailLiveContractTests"
export LARI_TEST_LIVE_EMAIL_STEPS='send-one'
export LARI_TEST_LIVE_EMAIL_ALLOW_SEND='1'    # one real mail to your own mailbox
dotnet run --project Lari/Lari.AI.Channels.Email.Tests -- --filter-class "*EmailLiveContractTests"
```

After the run remove the variables (`unset ${!LARI_TEST_LIVE_EMAIL@}`), and delete the API key.

### Older suites (the five older suites)

The suites of ComfyUI, ElevenLabs, fal, Gemini and HeyGen were written before the harness above and are not modified by this runbook. They read `LiveContractSettings` directly: they have no dry run and no `_STEPS` variable, each scenario is skipped unless its switch and key are set, a scenario whose declared estimate is above `_MAX_COST_USD` (default `0.05`) is skipped with a message that names the variable, and `_MAX_SECONDS` (default `60`) limits each scenario. Run them one at a time in the order of this section, which is the order of increasing cost, with a key that has a spending limit, and keep the total spend of the five under 1.00 USD (the cap for the five suites). A scenario filter is `--filter-method "*<ScenarioName>"`; a class filter is `--filter-class "*<ClassName>"`. Define `set_live_secret` from [Other provider suites](#other-provider-suites) first.

### ComfyUI suite

Suite: `Lari/Lari.AI.Providers.ComfyUi.Tests/Live/ComfyUiLiveContractTests.cs`. Two scenarios against your own ComfyUI server: `GeneratesOneSmallImage` (text to image with an operator-approved workflow template) and `GeneratesOneImg2ImgImageFromARepositoryReference` (image to image from a local reference). It needs no provider key.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_COMFYUI` | `1` | The switch. There is no cost cap: a local GPU costs nothing per image. |
| `LARI_TEST_LIVE_COMFYUI_BASE_URL` | the server address | Required. A loopback or private address, or https. |
| `LARI_TEST_LIVE_COMFYUI_WORKFLOW_FILE` | path of a workflow template JSON | Required by the text-to-image scenario; the file must exist. |
| `LARI_TEST_LIVE_COMFYUI_CHECKPOINT` | a checkpoint file name | Required by both scenarios; it is the only checkpoint the test policy allows. The image-to-image scenario uses the SDXL workflow fixtures of the test project, so use an SDXL-compatible checkpoint. |
| `LARI_TEST_LIVE_COMFYUI_REFERENCE_FILE` | path of a PNG, JPEG or WebP | Required by the image-to-image scenario. |
| `LARI_TEST_LIVE_COMFYUI_API_KEY` | a token | Optional. The Bearer token of a reverse proxy in front of ComfyUI; a server without a proxy needs none. Set it with `set_live_secret`. |
| `LARI_TEST_LIVE_COMFYUI_CLASS_TYPES` | comma separated node class names | Optional. Extra node classes the test policy allows beyond the defaults. |
| `LARI_TEST_LIVE_COMFYUI_PROMPT` | a prompt | Optional. Prompt of the image-to-image scenario. |
| `LARI_TEST_LIVE_COMFYUI_MAX_SECONDS` | `60` (default) | Time limit per scenario. A first run that loads the model may need more. |

**Cost.** Nothing per image (local compute).

Run (there is no dry run for this suite):

```bash
set_live_secret 'ComfyUI proxy token (leave empty if none)' 'LARI_TEST_LIVE_COMFYUI_API_KEY'
export LARI_TEST_LIVE_COMFYUI='1'
export LARI_TEST_LIVE_COMFYUI_BASE_URL='<server url>'
export LARI_TEST_LIVE_COMFYUI_WORKFLOW_FILE='<path to the workflow json>'
export LARI_TEST_LIVE_COMFYUI_CHECKPOINT='<checkpoint file name>'
export LARI_TEST_LIVE_COMFYUI_REFERENCE_FILE='<path to a reference image>'
export LARI_TEST_LIVE_COMFYUI_MAX_SECONDS='300'
dotnet run --project Lari/Lari.AI.Providers.ComfyUi.Tests -- --filter-class "*ComfyUiLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.ComfyUi.Tests`. Skip the `set_live_secret` line if your server has no proxy token.

- The behaviors marked **inferred** in the [ComfyUI guide](../providers/comfyui.md) are the ones this suite can confirm or contradict.

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_COMFYUI@}`), check the provider dashboard and revoke or rotate the key.

### HeyGen suite

Suite: `Lari/Lari.AI.Providers.HeyGen.Tests/Live/HeyGenLiveContractTests.cs`. One scenario, `UploadsATinyAssetAndReceivesAnAssetId`: it uploads a 1x1 PNG as an asset and expects an asset id back. It checks the key, the base URL and the multipart contract without creating a video, so it spends no render credits.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_HEYGEN` | `1` | The switch. |
| `LARI_TEST_LIVE_HEYGEN_API_KEY` | your key | Set with `set_live_secret`. |
| `LARI_TEST_LIVE_HEYGEN_MAX_COST_USD` | `0.05` (default) | The scenario declares 0 USD. |
| `LARI_TEST_LIVE_HEYGEN_MAX_SECONDS` | `60` (default) | Time limit. |

**Cost.** No render credits: the scenario declares 0 USD and never creates a video (HeyGen has no cancel call). The uploaded asset stays in the account; delete it in the HeyGen dashboard if you want.

Run (there is no dry run for this suite):

```bash
set_live_secret 'HeyGen API key' 'LARI_TEST_LIVE_HEYGEN_API_KEY'
export LARI_TEST_LIVE_HEYGEN='1'
dotnet run --project Lari/Lari.AI.Providers.HeyGen.Tests -- --filter-class "*HeyGenLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.HeyGen.Tests`. 

- The adapter uses HeyGen API version `v3`.

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_HEYGEN@}`), check the provider dashboard and revoke or rotate the key.

### ElevenLabs suite

Suite: `Lari/Lari.AI.Providers.ElevenLabs.Tests/Live/ElevenLabsLiveContractTests.cs`. One scenario, `SynthesizesAShortPhrase`: it synthesizes "Hello there." with an existing voice and passes when at least 1,024 bytes of `audio/*` come back from the provider `elevenlabs`.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_ELEVENLABS` | `1` | The switch. |
| `LARI_TEST_LIVE_ELEVENLABS_API_KEY` | your key | Set with `set_live_secret`. Use a key with a character quota you can afford to lose. |
| `LARI_TEST_LIVE_ELEVENLABS_VOICE_ID` | a voice id of your account | Required; the scenario is skipped with a message naming the variable without it. |
| `LARI_TEST_LIVE_ELEVENLABS_MAX_COST_USD` | `0.05` (default) | The scenario declares 0.01 USD. |
| `LARI_TEST_LIVE_ELEVENLABS_MAX_SECONDS` | `60` (default) | Time limit. |

**Cost.** Declared estimate 0.01 USD for a 12-character phrase, well under the default cap. The client makes one attempt (`MaxRetries` is 0). The dashboard shows the characters or credits used.

Run (there is no dry run for this suite):

```bash
set_live_secret 'ElevenLabs API key' 'LARI_TEST_LIVE_ELEVENLABS_API_KEY'
export LARI_TEST_LIVE_ELEVENLABS='1'
export LARI_TEST_LIVE_ELEVENLABS_VOICE_ID='<voice id>'
dotnet run --project Lari/Lari.AI.Providers.ElevenLabs.Tests -- --filter-class "*ElevenLabsLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.ElevenLabs.Tests`. 


After the run, remove the variables (`unset ${!LARI_TEST_LIVE_ELEVENLABS@}`), check the provider dashboard and revoke or rotate the key.

### Gemini suite

Suite: `Lari/Lari.AI.Providers.GoogleGemini.Tests/Live/GeminiLiveContractTests.cs`. Two scenarios against the Gemini API: `GeneratesAnImage` (about 0.03 USD, fits the default cap) and `GeneratesAShortVideoAndReportsItsAudioTrack` (about 0.07 USD, skipped until the cap is raised on purpose).

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_GEMINI` | `1` | The switch. |
| `LARI_TEST_LIVE_GEMINI_API_KEY` | the key of a paid-plan project | Set with `set_live_secret`. Give the project a spending limit. |
| `LARI_TEST_LIVE_GEMINI_MAX_COST_USD` | `0.05` (default) | Raise it to `0.10` on purpose to run the video scenario. |
| `LARI_TEST_LIVE_GEMINI_MAX_SECONDS` | `60` (default) | Time limit per scenario. A video needs a larger value, for example `300`. |
| `LARI_TEST_LIVE_GEMINI_IMAGE_API` | `generate-content` | Optional. Runs the image scenario against the `generateContent` surface instead of the default one. |

**Cost.** Image about 0.03 USD (1K image of the default `gemini-nano-banana-2.1`, listed at 0.0336 USD per image on the Gemini API pricing page), video about 0.07 USD (3 seconds at 360p of the default `gemini-omni-1.2-flash`, listed at about 0.023 USD per second), about 0.10 USD for both. Check the Gemini API pricing page before a run: model prices change. The calls keep the module defaults, so the service stores nothing. The project billing page shows the actual cost.

Run (there is no dry run for this suite):

```bash
set_live_secret 'Gemini API key' 'LARI_TEST_LIVE_GEMINI_API_KEY'
export LARI_TEST_LIVE_GEMINI='1'
dotnet run --project Lari/Lari.AI.Providers.GoogleGemini.Tests -- --filter-method "*GeneratesAnImage"
export LARI_TEST_LIVE_GEMINI_MAX_COST_USD='0.10'; export LARI_TEST_LIVE_GEMINI_MAX_SECONDS='300'
dotnet run --project Lari/Lari.AI.Providers.GoogleGemini.Tests -- --filter-method "*GeneratesAShortVideoAndReportsItsAudioTrack"
```

Build first with `dotnet build Lari/Lari.AI.Providers.GoogleGemini.Tests`. Run the image scenario first, then the video scenario with the raised cap and time limit.

- The [Wire assumptions](../providers/gemini.md#wire-assumptions) of the Gemini guide are the points this suite can confirm or contradict.

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_GEMINI@}`), check the provider dashboard and revoke or rotate the key.

### Gemini API chat suite

Suite: `Lari/Lari.AI.Providers.GoogleGemini.Tests/Live/GeminiChatLiveContractTests.cs` (the media suite above is `GeminiLiveContractTests` and keeps its own variables). Model list, one short answer, one streamed answer, one tool round trip (with the thought signature the model returns), one structured (JSON Schema) answer, one embedding and the bad-key mapping against `https://generativelanguage.googleapis.com`, with the key as the `x-goog-api-key` header. The provider name of the variables is `gemini-chat`.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_GEMINI_CHAT` | `1` | The switch. |
| `LARI_TEST_LIVE_GEMINI_CHAT_API_KEY` or `GEMINI_API_KEY` | your key | The first is read first; if it is unset the common `GEMINI_API_KEY` is used. Set it with `set_live_secret`. Use the key of a project with billing enabled and a spending limit: the free tier uses the prompts to improve Google products. |
| `LARI_TEST_LIVE_GEMINI_CHAT_MODEL` | a model id | Optional. Default `gemini-3.5-flash-lite` (the module default). |
| `LARI_TEST_LIVE_GEMINI_CHAT_EMBED_MODEL` | an embedding model id | Optional. Default `gemini-embedding-2`. |
| `LARI_TEST_LIVE_GEMINI_CHAT_MAX_COST_USD` | `0.05` (default) | Cap on the sum of the declared estimates. |
| `LARI_TEST_LIVE_GEMINI_CHAT_MAX_SECONDS` | `60` (default) | Time limit per scenario. |
| `LARI_TEST_LIVE_GEMINI_CHAT_STEPS` | empty, a list, `all` or `readonly` | Steps: `models`, `completion`, `streaming`, `tools`, `structured`, `embeddings`, `errors`. `readonly` selects `models` and `errors`. |
| `LARI_TEST_LIVE_GEMINI_CHAT_BASE_URL` | unset | Unset means `https://generativelanguage.googleapis.com`; a value that is not https is refused. |

**Cost.** Declared estimates: 0.005 USD for each of `completion`, `streaming`, `tools` and `structured`, 0.002 USD for `embeddings`, nothing for `models` and `errors` (a default run declares 0.022 USD against the cap of 0.05 USD). The real cost is a small fraction of a cent at 64 to 256 output tokens per call at the default model's prices; read it from the AI Studio dashboard. A thinking model can spend the 64 tokens of `completion` before answering: the suite accepts an empty answer only with the finish reason `Length` and records it.

Dry run (no key, no network; the fake upstream is the adapter's own assumption of the wire shape, so it proves the suite, not the service):

```bash
export LARI_TEST_LIVE_GEMINI_CHAT_DRYRUN='1'
dotnet run --project Lari/Lari.AI.Providers.GoogleGemini.Tests -- --filter-class "*GeminiChatLiveContractTests"
unset LARI_TEST_LIVE_GEMINI_CHAT_DRYRUN
```

Expect every scenario to print `PASSED (dry run)`. The suite's own guards are tested by `GeminiChatLiveHarnessTests`, which always runs with the other offline tests.

Live run:

```bash
set_live_secret 'Gemini API key' 'GEMINI_API_KEY'
export LARI_TEST_LIVE_GEMINI_CHAT='1'
export LARI_TEST_LIVE_GEMINI_CHAT_STEPS='readonly'   # free steps first
dotnet run --project Lari/Lari.AI.Providers.GoogleGemini.Tests -- --filter-class "*GeminiChatLiveContractTests"
unset LARI_TEST_LIVE_GEMINI_CHAT_STEPS      # then the whole suite
dotnet run --project Lari/Lari.AI.Providers.GoogleGemini.Tests -- --filter-class "*GeminiChatLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.GoogleGemini.Tests`. Without the switch or without a key every test is skipped, never failed.

- `ListsModels` records the number of models and whether the configured one is listed; a count that equals the static fallback list (4 chat models) means the call failed and the fallback answered, which is a finding.
- The result lines report the model ids, whether the tool call carried a `thoughtSignature` and the second call was accepted (the key check of Gemini 3 and later), whether the id of the call was sent by the service, the finish reasons, whether usage appeared in the stream, and whether the bad key answered 400 `API key not valid` (mapped to `Unauthorized`). The [limitations list](../providers/gemini.md#limitations-and-wire-assumptions-chat-and-embeddings) of the Gemini guide names the points they bear on.

After the run, remove the variables (`unset ${!LARI_TEST_LIVE_GEMINI_CHAT@}; unset GEMINI_API_KEY`), check the AI Studio dashboard and revoke or rotate the key.

### fal suite

Suite: `Lari/Lari.AI.Providers.Fal.Tests/Live/FalLiveContractTests.cs`. One scenario, `SubmitsARenderAndCancelsIt`: it submits one 5-second image-to-video render, checks that the queue handle and the status work, and cancels it at once (the cancel runs in a `finally` block). The render is never awaited or downloaded. This is the most expensive of the five.

| Variable | Value | Notes |
| --- | --- | --- |
| `LARI_TEST_LIVE_FAL` | `1` | The switch. |
| `LARI_TEST_LIVE_FAL_API_KEY` | your key | Set with `set_live_secret`. Use an account with a small credit balance. |
| `LARI_TEST_LIVE_FAL_IMAGE_URL` | a signed https image URL | Required: a short-lived URL of the start image (the package never turns bytes into a data URI). Skipped with a message naming the variable without it. |
| `LARI_TEST_LIVE_FAL_MAX_COST_USD` | `0.60` | The scenario declares 0.50 USD, so the default cap of 0.05 skips it. Raising it is the deliberate act. |
| `LARI_TEST_LIVE_FAL_MAX_SECONDS` | `60` (default) | Time limit. |

**Cost.** Declared estimate 0.50 USD, a ceiling for a 5-second render if the cancel comes too late. The fal model page for the default Kling 2.6 Pro image-to-video lists 0.07 USD per second of output without audio (0.35 USD for 5 seconds) and 0.14 USD per second with audio (0.70 USD); native audio is off by default. The cancel should avoid most of it. The charge shown by fal tells how much the cancel saves.

Run (there is no dry run for this suite):

```bash
set_live_secret 'fal API key' 'LARI_TEST_LIVE_FAL_API_KEY'
export LARI_TEST_LIVE_FAL='1'
export LARI_TEST_LIVE_FAL_IMAGE_URL='<signed https image url>'
export LARI_TEST_LIVE_FAL_MAX_COST_USD='0.60'
dotnet run --project Lari/Lari.AI.Providers.Fal.Tests -- --filter-class "*FalLiveContractTests"
```

Build first with `dotnet build Lari/Lari.AI.Providers.Fal.Tests`. 


After the run, remove the variables (`unset ${!LARI_TEST_LIVE_FAL@}`), check the provider dashboard and revoke or rotate the key.

See also: [Providers index](../providers/index.md#live-contract-tests) for the shared conventions of the other live suites, and the [Anthropic provider section](../providers/index.md#anthropic-lariaiprovidersanthropic) for the adapter behavior the suite checks.
