# Lari.Samples.ThreadsPublishing

Publishes text posts to Threads through the real adapter, against an in-process fake of the Threads API, so nothing is ever posted. It runs offline with fakes; the full guide is [docs/examples/threads-publishing.md](../../docs/examples/threads-publishing.md).

## Run it

```powershell
dotnet run --project Lari/Lari.Samples.ThreadsPublishing
```

The same command works in bash. `--json` prints the report as one JSON object.

## Expected output (offline)

The main lines (step headers are left out):

```text
success: True, post id: 9001
  POST /v1.0/1234567890/threads
  GET /v1.0/5001
  POST /v1.0/1234567890/threads_publish
first attempt  -> container_not_ready, retryable: True
second attempt -> success: True, containers created: 1
Posts that went out: 2
```
