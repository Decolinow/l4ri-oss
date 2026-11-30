using Lari.Samples.Common;
using Lari.Samples.EventStreaming;

return await EventStreamingApp.RunAsync(args, Console.Out, SampleMode.FromEnvironment(), Environment.GetEnvironmentVariable);
