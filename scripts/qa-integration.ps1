[CmdletBinding()]
param(
    [string[]]$ProjectPath = @(),

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',

    [ValidateSet('Normal', 'Detailed')]
    [string]$TestOutput = 'Normal',

    [ValidateSet('auto', 'external', 'testcontainers')]
    [string]$InfrastructureMode = $(
        if ([string]::IsNullOrWhiteSpace($env:LARI_TEST_INFRA_MODE)) {
            'auto'
        }
        else {
            $env:LARI_TEST_INFRA_MODE
        }
    ),

    [switch]$NoRestore
)

$repositoryRoot = Split-Path -Parent $PSScriptRoot
if ($ProjectPath.Count -eq 0) {
    $ProjectPath = @(
        'Lari/Lari.AI.Integration.Tests/Lari.AI.Integration.Tests.csproj',
        'Lari/Lari.AI.Persistence.Integration.Tests/Lari.AI.Persistence.Integration.Tests.csproj',
        'Lari/Lari.AI.Storage.Integration.Tests/Lari.AI.Storage.Integration.Tests.csproj'
    )
}

$env:LARI_TEST_INFRA_MODE = $InfrastructureMode
. (Join-Path $PSScriptRoot 'Invoke-LariTestProjects.ps1')

$exitCode = Invoke-LariTestProjects `
    -ProjectPath $ProjectPath `
    -WorkingDirectory $repositoryRoot `
    -Configuration $Configuration `
    -TestOutput $TestOutput `
    -NoRestore:$NoRestore

exit $exitCode
