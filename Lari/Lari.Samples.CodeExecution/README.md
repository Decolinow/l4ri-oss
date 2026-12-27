# Code execution sample

A finance agent whose code calls a read-only tool from the provider's container and adds up the result. Offline, no keys: the
Messages API is a scripted copy, so no code actually runs and the numbers are the script's.

```sh
dotnet run --project Lari/Lari.Samples.CodeExecution
```

With the real API, the data the code reads leaves your installation. See [code execution](../../docs/runtime/code-execution.md).
