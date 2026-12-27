[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$FeedPath,
    [Parameter(Mandatory)] [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $FeedPath -PathType Container)) {
    throw "Package feed directory does not exist: $FeedPath"
}
if (Test-Path -LiteralPath $OutputPath) {
    throw "Refusing to overwrite an existing NuGet configuration: $OutputPath"
}

$feed = (Resolve-Path -LiteralPath $FeedPath).Path.Replace('\', '/')
$escapedFeed = [System.Security.SecurityElement]::Escape($feed)
$packageIds = @(
    'Lari.AI.Core',
    'Lari.AI.Runtime',
    'Lari.AI.Data.Streaming',
    'Lari.AI.Data.Streaming.Kafka',
    'Lari.AI.Documents',
    'Lari.AI.Ocr.Tesseract',
    'Lari.AI.Imaging.Magick',
    'Lari.AI.Observability.Logging',
    'Lari.AI.Observability.Logging.Sinks.ElasticSearch',
    'Lari.AI.Observability.Logging.Sinks.Loki',
    'Lari.AI.Observability.Logging.Sinks.Otlp',
    'Lari.AI.Observability.Hosting',
    'Lari.AI.Observability.OpenTelemetry',
    'Lari.AI.Extensions.Web',
    'Lari.AI.Hosting',
    'Lari.AI.Hosting.Status',
    'Lari.AI.Providers.LocalEcho',
    'Lari.AI.Providers.LocalGuard',
    'Lari.AI.Analytics.Parquet',
    'Lari.AI.Channels',
    'Lari.AI.Channels.Email',
    'Lari.AI.Channels.Grpc',
    'Lari.AI.Channels.Alexa',
    'Lari.AI.Channels.Telegram',
    'Lari.AI.Channels.WhatsApp',
    'Lari.AI.Channels.WhatsApp.Simulator',
    'Lari.AI.Social',
    'Lari.AI.Social.LinkedIn',
    'Lari.AI.Social.Meta',
    'Lari.AI.Social.Threads',
    'Lari.AI.Social.TikTok',
    'Lari.AI.Social.X',
    'Lari.AI.Social.YouTube',
    'Lari.AI.Distribution',
    'Lari.AI.Distribution.Grpc',
    'Lari.AI.Distribution.Memory',
    'Lari.AI.Distribution.Retrieval',
    'Lari.AI.Storage',
    'Lari.AI.Storage.Local',
    'Lari.AI.Storage.Aws.S3',
    'Lari.AI.Storage.Azure.Blob',
    'Lari.AI.Storage.Google.Gcs',
    'Lari.AI.VectorStorage.InMemory',
    'Lari.AI.Persistence.MongoDB',
    'Lari.AI.Persistence.MongoDB.Rag',
    'Lari.AI.Persistence.MongoDB.Integrations',
    'Lari.AI.Persistence.PostgreSql',
    'Lari.AI.Distribution.Redis',
    'Lari.AI.Graph.Neo4j',
    'Lari.AI.VectorStorage.Qdrant',
    'Lari.AI.Providers.Amazon',
    'Lari.AI.Providers.Anthropic',
    'Lari.AI.Providers.ComfyUi',
    'Lari.AI.Providers.ElevenLabs',
    'Lari.AI.Providers.Fal',
    'Lari.AI.Providers.TypeSafe',
    'Lari.AI.Providers.HeyGen',
    'Lari.AI.Providers.MuseTalk',
    'Lari.AI.Providers.VoiceStudio',
    'Lari.AI.Providers.LocalSpeech',
    'Lari.AI.Integrations.HomeAssistant',
    'Lari.AI.Providers.Google',
    'Lari.AI.Providers.GoogleGemini',
    'Lari.AI.Providers.OpenAI',
    'Lari.AI.Providers.OpenRouter',
    'Lari.AI.Providers.Pollinations',
    'Lari.AI.Providers.Runway',
    'Lari.AI.Providers.ZAI'
)
$localPatterns = ($packageIds | ForEach-Object { "<package pattern=`"$_`" />" }) -join "`n      "
$configuration = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$escapedFeed" />
    <add key="nuget" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      $localPatterns
    </packageSource>
    <packageSource key="nuget">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
"@

$parent = Split-Path -Parent $OutputPath
if ($parent) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
Set-Content -LiteralPath $OutputPath -Value $configuration -Encoding utf8
Write-Output "Created isolated package-source config: $OutputPath"
