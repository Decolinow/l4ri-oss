using Lari.Samples.Common;
using Lari.Samples.SafetyGates;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

return await SafetyGatesApp.RunAsync(args, Console.Out, SampleMode.FromEnvironment(), cancellation.Token);
