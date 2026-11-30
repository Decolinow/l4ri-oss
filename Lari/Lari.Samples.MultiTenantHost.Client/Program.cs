using Lari.Samples.Common;
using Lari.Samples.MultiTenantHost.Client;

// A named entry class (not top-level statements): the test project references this project and the host, and both would
// otherwise define a type called Program.
internal static class ClientEntry
{
    private static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        return await MultiTenantClientApp.RunAsync(args, Console.Out, SampleMode.FromEnvironment(), cancellation.Token);
    }
}
