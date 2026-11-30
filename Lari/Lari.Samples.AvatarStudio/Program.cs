using Lari.Samples.AvatarStudio;
using Lari.Samples.Common;

return await AvatarStudioApp.RunAsync(args, Console.Out, SampleMode.FromEnvironment(), Environment.GetEnvironmentVariable);
