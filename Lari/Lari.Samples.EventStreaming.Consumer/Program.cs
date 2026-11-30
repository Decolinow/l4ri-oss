using Lari.Samples.EventStreaming.Consumer;

// A stand-alone consumer. It never reads a key from a file or a command line: the access token comes from the
// LARI_SAMPLE_ACCESS_TOKEN variable of this terminal.
//
//   hub:   dotnet run --project Lari/Lari.Samples.EventStreaming.Consumer -- hub --url http://127.0.0.1:<port>/hubs/lari/runs --run <run-guid> [--after <sequence>]
//   file:  dotnet run --project Lari/Lari.Samples.EventStreaming.Consumer -- file --path <records.jsonl>
return await ConsumerApp.RunAsync(args, Console.Out, Environment.GetEnvironmentVariable);
