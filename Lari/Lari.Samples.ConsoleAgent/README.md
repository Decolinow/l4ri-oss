# Lari.Samples.ConsoleAgent

The smallest runnable agent: an in-memory agent with one local C# tool (`add`) and the OpenRouter chat provider, run from a console. No ASP.NET host and no database are involved. It is not an offline example: it calls the real OpenRouter API, so it needs a key and network access and spends tokens on your account.

The code walkthrough is in the [framework examples](../../docs/examples/framework-features.md#creating-a-basic-agent-with-openrouter); the other samples are listed in the [example index](../../docs/examples/index.md).

## Run

From the repository root. Enter the key with the secure prompt of [live provider tests](../../docs/operations/live-provider-tests.md) and never on a command line or in a file:

```bash
export OPENROUTER_API_KEY="<key>"
dotnet run --project Lari/Lari.Samples.ConsoleAgent -- "How much is 258 plus 852?"
```

| Setting | Default | Meaning |
| --- | --- | --- |
| `OPENROUTER_API_KEY` | none (required) | OpenRouter API key. |
| `OPENROUTER_MODEL` | `openai/gpt-4o` | Model id sent to OpenRouter. |
| arguments | a Portuguese addition question | Joined into the prompt. |

The run streams the model's output to the console and the model calls the `add` tool for the arithmetic.

## Packages used

`Lari.AI.Core`, `Lari.AI.Runtime` and `Lari.AI.Providers.OpenRouter`.
