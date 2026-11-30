using Lari.Samples.CliWorkspace;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

var report = await CliWorkspaceApp.RunAsync(args, Console.Out, cancellationToken: cancellation.Token);
return report.ExitCode;
