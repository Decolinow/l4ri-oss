[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Version,
    [Parameter(Mandatory)] [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'package-provenance.ps1')
$sourceCommit = Get-LariSourceCommit -RepositoryRoot $repoRoot
$project = Join-Path $repoRoot 'Lari/Lari.AI.Core/Lari.AI.Core.csproj'
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$feed = (Resolve-Path -LiteralPath $OutputDirectory).Path
$package = Join-Path $feed "Lari.AI.Core.$Version.nupkg"
if (Test-Path -LiteralPath $package) { throw "Package version already exists: $package" }
& dotnet pack $project --configuration Release "-p:PackageVersion=$Version" "-p:RepositoryCommit=$sourceCommit" --output $feed
if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed with exit code $LASTEXITCODE" }
if (-not (Test-Path -LiteralPath $package -PathType Leaf)) { throw "Expected package was not created: $package" }
$artifacts = Test-LariNuGetPackageFeed `
    -PackageDirectory $feed `
    -Version $Version `
    -RepositoryCommit $sourceCommit `
    -ExpectedPackageIds @('Lari.AI.Core')
$artifacts | ForEach-Object { Write-Host "$($_.PackageId) $($_.Version) commit=$($_.RepositoryCommit) sha256=$($_.Sha256)" }
