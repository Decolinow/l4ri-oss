using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Retrieval.EntityExtraction;

/// <summary>
/// Deterministic quality filter for extracted entities, applied to whatever the model returns. It rejects what is noise for a
/// document graph (file names, paths, URLs, namespaces and other dotted identifiers, code identifiers, configuration keys,
/// numbers and versions, names that are too short or too long, generic words and common acronyms) and maps the free-form
/// type the model chose onto a small vocabulary.
/// </summary>
public static class EntityQualityFilter
{
    /// <summary>Longest entity name, in characters.</summary>
    public const int MaxNameLength = 60;
    /// <summary>Most words in an entity name.</summary>
    public const int MaxNameWords = 6;

    /// <summary>The types a document keeps even when they are mentioned in a single chunk: they name one real-world thing.</summary>
    public static readonly IReadOnlySet<string> NamedTypes =
        new HashSet<string>(StringComparer.Ordinal) { "person", "organization", "product", "location" };

    /// <summary>The whole type vocabulary an extracted entity can end up with.</summary>
    public static readonly IReadOnlySet<string> Types =
        new HashSet<string>(StringComparer.Ordinal) { "person", "organization", "product", "location", "technology", "concept", "other" };

    private static readonly Dictionary<string, string> TypeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["person"] = "person", ["people"] = "person", ["individual"] = "person", ["author"] = "person", ["user"] = "person",
        ["organization"] = "organization", ["organisation"] = "organization", ["org"] = "organization", ["company"] = "organization",
        ["team"] = "organization", ["institution"] = "organization", ["vendor"] = "organization", ["provider"] = "organization",
        ["location"] = "location", ["place"] = "location", ["city"] = "location", ["country"] = "location", ["region"] = "location",
        ["geo"] = "location", ["gpe"] = "location",
        ["product"] = "product", ["service"] = "product", ["software"] = "product", ["tool"] = "product", ["app"] = "product",
        ["application"] = "product", ["platform"] = "product", ["model"] = "product",
        ["technology"] = "technology", ["tech"] = "technology", ["framework"] = "technology", ["library"] = "technology",
        ["protocol"] = "technology", ["standard"] = "technology", ["language"] = "technology", ["database"] = "technology",
        ["concept"] = "concept", ["topic"] = "concept", ["term"] = "concept", ["domain concept"] = "concept",
        ["other"] = "other"
    };

    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "md", "markdown", "cs", "csproj", "sln", "slnx", "json", "jsonc", "yaml", "yml", "xml", "mjs", "cjs", "ts", "tsx", "jsx",
        "txt", "toml", "props", "targets", "config", "sh", "ps1", "bat", "cmd", "html", "htm", "css", "scss", "py", "lock", "env",
        "dll", "exe", "png", "jpg", "jpeg", "gif", "svg", "pdf", "csv", "log", "sql", "tf", "http", "razor", "cshtml", "ini",
        "gitignore", "dockerfile", "zip", "tar", "gz", "docx", "xlsx", "pptx", "rs", "go", "java", "kt", "rb", "php", "cpp", "h",
        "tpl", "tmpl", "conf", "cfg", "properties", "snap", "bak", "tmp", "map", "mdx", "rst"
    };

    private static readonly HashSet<string> TopLevelDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "org", "net", "io", "ai", "dev", "app", "co", "edu", "gov", "me", "tech", "cloud", "info"
    };

    /// <summary>Real products whose names contain a dot.</summary>
    private static readonly HashSet<string> DottedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "asp.net", "z.ai", "node.js", "next.js", "vue.js", "nuxt.js", "express.js", "three.js", "d3.js", "chart.js", "react.js",
        "angular.js", "ember.js", "backbone.js", "socket.io", "deno.land", "vs.code", "t.js"
    };

    private static readonly HashSet<string> LowerCamelProducts = new(StringComparer.OrdinalIgnoreCase)
    {
        "macos", "ipados", "watchos", "tvos", "visionos", "openai", "devops", "gitops", "mongodb", "postgresql", "mysql",
        "dynamodb", "cosmosdb", "bigquery", "oauth", "openapi", "graphql", "webassembly"
    };

    private static readonly string[] CodeSuffixes =
    [
        "Service", "Services", "Manager", "Runner", "Factory", "Provider", "Options", "Handler", "Controller", "Extractor", "Backend",
        "Resolver", "Registry", "Repository", "Client", "Settings", "Config", "Configuration", "Adapter", "Policy", "Exception",
        "Attribute", "Builder", "Extensions", "Middleware", "Async", "Tests", "Test", "Spec", "Helper", "Utility", "Utils", "Wrapper",
        "Strategy", "Validator", "Mapper", "Converter", "Descriptor", "Dto", "Store", "Reader", "Writer", "Parser", "Scheduler"
    ];

    /// <summary>Words that make a two-part PascalCase token a code identifier (property, enum member, event) rather than a name.</summary>
    private static readonly HashSet<string> CodeWords = new(StringComparer.Ordinal)
    {
        "Id", "Ids", "Key", "Keys", "Default", "Failed", "Exceeded", "Completed", "Created", "Updated", "Deleted", "Cancelled",
        "Canceled", "Started", "Finished", "Enabled", "Disabled", "Name", "Names", "Type", "Types", "Value", "Values", "Status",
        "Count", "Risk", "Run", "Agent", "Tool", "Event", "Events", "Request", "Response", "Result", "Info", "Data", "Url", "Uri",
        "Path", "Mode", "Level", "Role", "Scope", "Is", "Has", "Get", "Set", "Add", "Remove", "Try", "Max", "Min", "Timeout",
        "Required", "Pending", "Approved", "Denied", "Recorded", "Resolved", "Expired", "Invalid", "Missing", "Forbidden"
    };

    /// <summary>Lowercase spellings that are real names (command-line tools and projects), kept even when typed as technology.</summary>
    private static readonly HashSet<string> LowercaseNames = new(StringComparer.Ordinal)
    {
        "git", "npm", "pnpm", "yarn", "kubectl", "nginx", "tesseract", "docker", "helm", "k3d", "k3s", "curl", "bash", "sqlite",
        "redis", "mongo", "postgres", "kafka", "loki", "tempo", "grafana", "prometheus", "ollama", "vllm", "wsl", "wsl2", "node", "dotnet"
    };

    /// <summary>Generic words and everyday acronyms that connect every document to every other one and so say nothing.</summary>
    private static readonly HashSet<string> StopList = new(StringComparer.OrdinalIgnoreCase)
    {
        // generic software words
        "administrator", "administrators", "admin", "admins", "user", "users", "developer", "developers", "owner", "owners",
        "core", "runtime", "server", "servers", "client", "clients", "service", "services", "application", "applications", "app",
        "apps", "system", "systems", "platform", "framework", "frameworks", "library", "libraries", "database", "databases",
        "data", "configuration", "config", "settings", "setting", "environment", "environments", "module", "modules", "component",
        "components", "interface", "interfaces", "function", "functions", "method", "methods", "class", "classes", "object",
        "objects", "file", "files", "folder", "folders", "directory", "directories", "document", "documents", "documentation",
        "docs", "page", "pages", "section", "sections", "chapter", "example", "examples", "test", "tests", "testing", "version",
        "versions", "release", "releases", "feature", "features", "option", "options", "parameter", "parameters", "endpoint",
        "endpoints", "request", "requests", "response", "responses", "error", "errors", "message", "messages", "text", "string",
        "number", "boolean", "list", "array", "table", "key", "keys", "value", "values", "index", "readme", "license", "changelog",
        "dockerfile", "makefile", "default", "defaults", "name", "id", "type", "types", "model", "models", "tool", "tools",
        "provider", "providers", "storage", "backend", "frontend", "front end", "back end", "code", "source", "sources", "log",
        "logs", "path", "paths", "url", "urls", "command", "commands", "script", "scripts", "package", "packages", "project",
        "projects", "task", "tasks", "job", "jobs", "event", "events", "state", "status", "result", "results", "input", "output",
        "support", "setup", "install", "installation", "deployment", "production", "development", "local", "cloud", "network",
        "security", "performance", "cache", "memory", "queue", "session", "sessions", "token", "tokens", "secret", "secrets",
        "request body", "response body", "header", "headers", "body", "query", "queries", "search", "tenant", "tenants",
        "web", "browser", "cli", "gui", "ui", "ux", "sdk", "api", "apis", "rest", "restful", "crud",
        // everyday acronyms and formats
        "http", "https", "json", "yaml", "yml", "xml", "html", "css", "csv", "pdf", "sql", "uri", "uuid", "guid", "ai", "llm",
        "llms", "ml", "io", "os", "ip", "tcp", "udp", "dns", "ssl", "tls", "ssh", "cpu", "gpu", "ram", "ci", "cd", "cicd", "ci/cd",
        "failed", "success", "succeeded", "privileged", "destructive", "readonly", "usd", "utc", "localhost", "csharp", "dotnet", "net", "markdown", "utf-8", "utf8", "ascii", "base64", "regex", "cors", "ok"
    };

    private static readonly Regex VersionPattern = new(@"^(v|version\s)?\d+([.\-_]\d+)*([.\-+]\w+)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PathPattern = new(@"[A-Za-z0-9_.\-~]+/[A-Za-z0-9_.\-~]+", RegexOptions.Compiled);
    private static readonly Regex KebabPattern = new(@"^[a-z0-9]+(-[a-z0-9]+)+$", RegexOptions.Compiled);
    private static readonly Regex LowerCamelPattern = new(@"^[a-z]{2,}[A-Z][A-Za-z0-9]*$", RegexOptions.Compiled);
    private static readonly Regex ManyHumpsPattern = new(@"^(?:[A-Z][a-z0-9]+){3,}$", RegexOptions.Compiled);
    private static readonly Regex InterfacePattern = new(@"^I[A-Z][a-z0-9]+[A-Za-z0-9]*$", RegexOptions.Compiled);
    private static readonly Regex DottedIdentifierPattern = new(@"^[A-Za-z_][\w\-]*(\.[A-Za-z_][\w\-]*)+$", RegexOptions.Compiled);
    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled);

    /// <summary>The name without wrapping quotes, backticks, brackets and trailing punctuation, with collapsed whitespace.</summary>
    public static string Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var cleaned = name.Trim().Trim('"', '\'', '`', '*', '(', ')', '[', ']', ',', ';', '!', '?', ' ');
        cleaned = cleaned.TrimEnd('.', ':');
        return WhitespacePattern.Replace(cleaned, " ");
    }

    /// <summary>Maps the model's type onto the vocabulary (<see cref="Types"/>); anything unknown or empty becomes <c>other</c>.</summary>
    public static string NormalizeType(string? type)
        => !string.IsNullOrWhiteSpace(type) && TypeAliases.TryGetValue(type.Trim(), out var mapped) ? mapped : "other";

    /// <summary>
    /// Whether the type is one of <see cref="NamedTypes"/>: person, organization, product or location.
    /// </summary>
    public static bool IsNamedType(string type) => NamedTypes.Contains(type);

    /// <summary>True when the name is worth a node in the graph.</summary>
    public static bool IsAcceptable(string? name, string? type = null) => RejectReason(name, type) is null;

    /// <summary>Whether <paramref name="name"/> is one of the lowercase spellings that are real names (git, docker, kubectl and so on).</summary>
    public static bool IsKnownLowercaseName(string? name) => name is not null && LowercaseNames.Contains(name);

    /// <summary>
    /// Why the name is not worth a node, or <c>null</c> when it is: <c>empty</c>, <c>short</c>, <c>long</c>, <c>url</c>,
    /// <c>path</c>, <c>code</c>, <c>identifier</c>, <c>number</c>, <c>file</c>, <c>dotted</c>, <c>key</c>, <c>generic</c>.
    /// </summary>
    public static string? RejectReason(string? name, string? type = null)
    {
        var cleaned = Clean(name);
        if (cleaned.Length == 0)
        {
            return "empty";
        }

        var letters = cleaned.Count(char.IsLetter);
        if (letters == 0)
        {
            return "number";
        }

        if (VersionPattern.IsMatch(cleaned))
        {
            return "number";
        }

        if (letters < 2 && !(cleaned.Length >= 2 && cleaned.Any(char.IsDigit)))
        {
            return "short";
        }

        if (cleaned.Length > MaxNameLength || cleaned.Count(c => c == ' ') >= MaxNameWords)
        {
            return "long";
        }

        if (cleaned.Contains("://", StringComparison.Ordinal)
            || cleaned.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains('@'))
        {
            return "url";
        }

        if (cleaned.Contains('\\')
            || cleaned.StartsWith('/')
            || cleaned.StartsWith("~/", StringComparison.Ordinal)
            || cleaned.StartsWith("./", StringComparison.Ordinal)
            || cleaned.StartsWith("../", StringComparison.Ordinal)
            || (cleaned.Contains('/') && !cleaned.Contains(' ') && PathPattern.IsMatch(cleaned) && cleaned.Any(char.IsLower)))
        {
            return "path";
        }

        if (cleaned.IndexOfAny(['(', ')', '{', '}', '<', '>', ';', '=', '$', '#', '`', '|', '[', ']', ':']) >= 0)
        {
            return "code";
        }

        if (cleaned.Contains('_') || cleaned.StartsWith('-') || cleaned.Contains("--", StringComparison.Ordinal))
        {
            return "identifier";
        }

        var lowered = cleaned.ToLowerInvariant();
        var singleToken = !cleaned.Contains(' ');
        if (singleToken && lowered.StartsWith('.')
            && lowered.TrimStart('.') is var leadingExtension
            && (FileExtensions.Contains(leadingExtension) || leadingExtension == "js"))
        {
            return "file";
        }

        if (singleToken && cleaned.Contains('.') && !DottedNames.Contains(lowered))
        {
            var lastDot = cleaned.LastIndexOf('.');
            var extension = cleaned[(lastDot + 1)..];
            var stem = cleaned[..lastDot];
            if (FileExtensions.Contains(extension) || (extension.Equals("js", StringComparison.OrdinalIgnoreCase) && stem.Length > 0 && char.IsLower(stem, 0)))
            {
                return "file";
            }

            // A product written Name.js (Vue.js, Node.js) is real; other dotted tokens are namespaces, hosts and config keys.
            if (!(extension.Equals("js", StringComparison.OrdinalIgnoreCase) && stem.Length > 0 && char.IsUpper(stem, 0) && !stem.Contains('.'))
                && (DottedIdentifierPattern.IsMatch(cleaned) || TopLevelDomains.Contains(extension)))
            {
                return "dotted";
            }
        }

        if (singleToken)
        {
            if (KebabPattern.IsMatch(cleaned))
            {
                return "key";
            }

            if (LowerCamelPattern.IsMatch(cleaned) && !LowerCamelProducts.Contains(lowered) && !IsShortLowerPrefixProduct(cleaned))
            {
                return "identifier";
            }

            if (ManyHumpsPattern.IsMatch(cleaned) || InterfacePattern.IsMatch(cleaned) && HasInnerUpper(cleaned, 1))
            {
                return "identifier";
            }

            if (char.IsUpper(cleaned[0]) && HasInnerUpper(cleaned, 1) && cleaned.Any(char.IsLower)
                && CodeSuffixes.Any(suffix => cleaned.Length > suffix.Length && cleaned.EndsWith(suffix, StringComparison.Ordinal)))
            {
                return "identifier";
            }

            var named = type is not null && IsNamedType(NormalizeType(type));
            if (!named)
            {
                // PascalCase made of code words (TenantId, RunFailed, DefaultAgent) that the model did not call a named thing.
                var humps = Regex.Matches(cleaned, "[A-Z][a-z0-9]*").Select(m => m.Value).ToArray();
                if (humps.Length >= 2 && string.Concat(humps) == cleaned && humps.Any(CodeWords.Contains))
                {
                    return "identifier";
                }

                // A lowercase word the model typed as a technology or concept (hooks, lease, ws) is a common word, not a name.
                // A token that mixes letters and digits (k8s, s3, i18n) is never a common word.
                if (type is not null
                    && cleaned.All(c => char.IsLower(c) || char.IsDigit(c))
                    && !LowercaseNames.Contains(lowered)
                    && !(cleaned.Any(char.IsDigit) && cleaned.Any(char.IsLetter)))
                {
                    return "generic";
                }
            }
        }

        if (StopList.Contains(lowered))
        {
            return "generic";
        }

        return null;
    }

    private static bool HasInnerUpper(string value, int from)
    {
        for (var i = from; i < value.Length; i++)
        {
            if (char.IsUpper(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    // iPhone, eBay, iOS: one lowercase letter before the capital is a brand spelling, not a camelCase identifier.
    private static bool IsShortLowerPrefixProduct(string name)
        => name.Length > 1 && char.IsLower(name[0]) && char.IsUpper(name[1]);
}
