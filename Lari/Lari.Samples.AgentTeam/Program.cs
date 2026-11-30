using Lari.Samples.AgentTeam;
using Lari.Samples.Common;

return await AgentTeamApp.RunAsync(args, Console.Out, SampleMode.FromEnvironment(), Environment.GetEnvironmentVariable);
