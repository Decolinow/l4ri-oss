[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Version,
    [Parameter(Mandatory)] [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'package-provenance.ps1')
$sourceCommit = Get-LariSourceCommit -RepositoryRoot $repoRoot
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$feed = (Resolve-Path -LiteralPath $OutputDirectory).Path
$packages = @(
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
    'Lari.AI.Analytics.Parquet',
    'Lari.AI.Channels',
    'Lari.AI.Channels.Alexa',
    'Lari.AI.Channels.Email',
    'Lari.AI.Channels.Grpc',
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
    'Lari.AI.Extensions.Web',
    'Lari.AI.Hosting',
    'Lari.AI.Hosting.Status',
    'Lari.AI.Providers.LocalEcho',
    'Lari.AI.Providers.LocalGuard',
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
foreach ($name in $packages) {
    $path = Join-Path $feed "$name.$Version.nupkg"
    if (Test-Path -LiteralPath $path) { throw "Package version already exists: $path" }
}
foreach ($name in $packages) {
    $project = Join-Path $repoRoot "Lari/$name/$name.csproj"
    # Version is propagated to project-reference dependencies to keep this package batch aligned.
    & dotnet pack $project --configuration Release "-p:Version=$Version" "-p:RepositoryCommit=$sourceCommit" --output $feed
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack for $name failed with exit code $LASTEXITCODE" }
    $package = Join-Path $feed "$name.$Version.nupkg"
    if (-not (Test-Path -LiteralPath $package -PathType Leaf)) { throw "Expected package was not created: $package" }
}
$artifacts = Test-LariNuGetPackageFeed `
    -PackageDirectory $feed `
    -Version $Version `
    -RepositoryCommit $sourceCommit `
    -ExpectedPackageIds $packages
$artifacts | ForEach-Object { Write-Host "$($_.PackageId) $($_.Version) commit=$($_.RepositoryCommit) sha256=$($_.Sha256)" }
