using Lari.Samples.Common;
using Lari.Samples.WhatsAppBot;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

return await WhatsAppBotApp.RunAsync(args, Console.Out, SampleMode.FromEnvironment(), cancellation.Token);
