# Lari.Samples.SafetyGates

Three gates an agent can be put behind: guardrails on its texts, evaluations on its answers and a ceiling on what a personal access token lets a run do. It runs offline with fakes; the full guide is [docs/examples/safety-gates.md](../../docs/examples/safety-gates.md).

## Run it

```powershell
dotnet run --project Lari/Lari.Samples.SafetyGates
```

The same command works in bash. `--json` prints the report as one JSON object.

## Expected output (offline)

The result lines (step headers and other messages are left out):

```text
  clean question         Pass
  personal data          Redact
  prompt injection       Review
  denied phrase          Block
  secret in a tool call  Redact
  outside content        Block
  decision model         Block
Model calls of that run: 0
Current prompt   -> clean: True (4 case rounds)
Candidate prompt -> clean: False
  failed returns: names-the-window
Signed-in session    -> ran: publish_report, read_report
Read-only token      -> ran: read_report, denied calls: 1
After revocation the token authenticates: False
```
