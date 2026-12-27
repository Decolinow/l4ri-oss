using Lari.Samples.Common;
using Lari.Samples.LongTask;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

if (args is ["bench", ..])
{
    return await BenchmarkCli.RunAsync(
        args, Console.Out, SampleMode.FromEnvironment(), Environment.GetEnvironmentVariable, cancellation.Token);
}

return await LongTaskApp.RunAsync(args, Console.Out, SampleMode.FromEnvironment(), cancellation.Token);
