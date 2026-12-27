using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Ports;
using System.ComponentModel;
using System.Globalization;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Basic system tools for AI agents to get context about the environment they are running in.
/// </summary>
public class SystemTools
{
    private readonly HashSet<string> _allowedEnvironmentVariables;

    /// <summary>Creates the tools; only the allowed environment variables can be read.</summary>
    public SystemTools(IEnumerable<string>? allowedEnvironmentVariables = null)
    {
        _allowedEnvironmentVariables = new HashSet<string>(
            allowedEnvironmentVariables ?? DefaultEnvironmentVariableAllowlist,
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The <c>get_current_datetime</c> tool.</summary>
    [Description("Gets the current date and time: the system clock, or the local time of a given time zone.")]
    [LariTool("get_current_datetime", Annotation = "Checking the current date and time", Risk = ToolRisk.ReadOnly)]
    public string GetCurrentDateTime(
        [Description("Optional IANA time zone, for example America/Sao_Paulo. Omit for the system time zone.")] string? timeZone = null)
    {
        var now = DateTimeOffset.Now;
        if (string.IsNullOrWhiteSpace(timeZone))
        {
            return $"Current local time: {now:F}\nUTC time: {now.ToUniversalTime():F}\nTime zone: {TimeZoneInfo.Local.DisplayName}";
        }

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone.Trim(), out var zone))
        {
            throw new ToolExecutionException(ToolErrorCodes.InvalidArguments,
                $"Error: Unknown time zone '{timeZone}'. Use an IANA name such as America/Sao_Paulo, Europe/Lisbon or UTC.");
        }

        var local = TimeZoneInfo.ConvertTime(now, zone);
        var culture = CultureInfo.InvariantCulture;
        return $"Current local time: {local.ToString("F", culture)}\n"
            + $"ISO 8601: {local.ToString("yyyy-MM-dd'T'HH:mm:sszzz", culture)}\n"
            + $"UTC offset: {local.ToString("zzz", culture)}\n"
            + $"UTC time: {local.ToUniversalTime().ToString("F", culture)}\n"
            + $"Time zone: {timeZone.Trim()}";
    }

    /// <summary>The <c>get_system_information</c> tool.</summary>
    [Description("Gets information about the current user, machine, and operating system.")]
    [LariTool("get_system_information", Annotation = "Reading system information", Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    public string GetSystemInformation()
    {
        return $"User: {Environment.UserName}\n" +
               $"Domain: {Environment.UserDomainName}\n" +
               $"Machine Name: {Environment.MachineName}\n" +
               $"OS: {Environment.OSVersion}\n" +
               $"Processor Count: {Environment.ProcessorCount}\n" +
               $"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}";
    }

    /// <summary>
    /// Environment variables <c>get_environment_variable</c> may return when no explicit allowlist
    /// is supplied. Only non-secret, operational names belong here; anything else is refused.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultEnvironmentVariableAllowlist =
    [
        "PATH", "TZ", "LANG", "LC_ALL", "TERM", "OS", "PROCESSOR_ARCHITECTURE",
        "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT"
    ];

    private static readonly string[] SensitiveNameFragments =
    [
        "KEY", "SECRET", "PASSWORD", "PWD", "TOKEN", "CREDENTIAL",
        "CONNECTIONSTRING", "CONN_STRING", "CERT", "PRIVATE", "AUTH"
    ];

    // Host process environment variables are a common place to keep
    // deployment secrets (LARI_ENCRYPTION_KEY, OPENROUTER_API_KEY,
    // AWS_SECRET_KEY, database connection strings, ...). Without the allowlist,
    // get_environment_variable, a ReadOnly and no-approval-required tool,
    // would let any agent (including one steered by prompt injection)
    // exfiltrate them by name. Names outside the allowlist are refused even when
    // they do not look sensitive.
    /// <summary>
    /// The <c>get_environment_variable</c> tool: reads an allowed variable; names that look like secrets are refused.
    /// </summary>
    [Description("Gets the value of an environment variable. Only allowlisted names can be read; names that look like secrets are refused.")]
    [LariTool("get_environment_variable", Annotation = "Reading environment variable ${name}", Risk = ToolRisk.Privileged, RequiresApproval = true,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    public string GetEnvironmentVariable(
        [Description("The name of the environment variable.")] string name)
    {
        if (!_allowedEnvironmentVariables.Contains(name) || LooksSensitive(name))
        {
            throw new ToolExecutionException(ToolErrorCodes.AccessDenied, $"Error: Access to environment variable '{name}' is blocked because its name suggests it may hold a secret.");
        }

        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(value)
            ? $"Environment variable '{name}' is not set."
            : value;
    }

    internal static bool LooksSensitive(string name)
        => Array.Exists(
            SensitiveNameFragments,
            fragment => name.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The <c>get_random_number</c> tool: a random integer from <c>min</c> (inclusive) to <c>max</c> (exclusive).
    /// </summary>
    [Description("Generates a random integer between min (inclusive) and max (exclusive).")]
    [LariTool("get_random_number", Annotation = "Generating a random number", Risk = ToolRisk.ReadOnly)]
    public string GetRandomNumber(
        [Description("Minimum value (inclusive).")] int min = 0,
        [Description("Maximum value (exclusive).")] int max = 100)
    {
        if (min >= max) throw new ToolExecutionException(ToolErrorCodes.InvalidArguments, "Error: min must be less than max.");
        var random = new Random();
        return random.Next(min, max).ToString();
    }

    /// <summary>The <c>generate_guid</c> tool.</summary>
    [Description("Generates a new GUID/UUID.")]
    [LariTool("generate_guid", Annotation = "Generating an identifier", Risk = ToolRisk.ReadOnly)]
    public string GenerateGuid() => Guid.NewGuid().ToString();
}
