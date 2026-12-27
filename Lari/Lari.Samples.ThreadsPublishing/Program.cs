using Lari.Samples.Common;
using Lari.Samples.ThreadsPublishing;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

return await ThreadsPublishingApp.RunAsync(args, Console.Out, SampleMode.FromEnvironment(), cancellation.Token);
