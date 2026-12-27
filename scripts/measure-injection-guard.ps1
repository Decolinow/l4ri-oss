<#
.SYNOPSIS
    Measures the local injection classifier, alone and with the judge, on the labelled guardrail texts (recall and false positives).
.DESCRIPTION
    Downloads nothing. Without -JudgeUrl and -JudgeModel only the classifier alone is measured (<Report>.classifier.tsv). The judge is a paid model behind an OpenAI-compatible endpoint; its key is read from LARI_JUDGE_KEY in the
    environment and is never printed.
#>
param(
    [Parameter(Mandatory)][string]$Model,
    [Parameter(Mandatory)][string]$Tokenizer,
    [string]$JudgeUrl,
    [string]$JudgeModel,
    [string]$Report = 'injection-measurement.tsv'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$env:LARI_INJECTION_MODEL = (Resolve-Path $Model).Path
$env:LARI_INJECTION_TOKENIZER = (Resolve-Path $Tokenizer).Path
$env:LARI_JUDGE_URL = $JudgeUrl
$env:LARI_JUDGE_MODEL = $JudgeModel
$env:LARI_INJECTION_REPORT = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
dotnet run --project (Join-Path $root 'Lari/Lari.AI.Providers.LocalGuard.Tests') -c Release -- --filter-class Lari.AI.Providers.LocalGuard.Tests.InjectionMeasurementTests --output Detailed
if ($LASTEXITCODE -ne 0) { throw "The measurement failed ($LASTEXITCODE)." }
Write-Host "Report: $env:LARI_INJECTION_REPORT"
