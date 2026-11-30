using Lari.Samples.Common;
using Lari.Samples.SocialPublisher;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

return await SocialPublisherApp.RunAsync(args, Console.Out, SampleMode.FromEnvironment(), cancellation.Token);
