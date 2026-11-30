using Lari.Samples.CostGovernance;
using Lari.Samples.Common;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

return await CostGovernanceApp.RunAsync(args, Console.Out, SampleMode.FromEnvironment(), cancellation.Token);
