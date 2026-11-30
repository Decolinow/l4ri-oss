function Invoke-LariTestProjects {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string[]]$ProjectPath,

        [Parameter(Mandatory)]
        [string]$WorkingDirectory,

        [ValidateSet('Debug', 'Release')]
        [string]$Configuration = 'Debug',

        [ValidateSet('Normal', 'Detailed')]
        [string]$TestOutput = 'Normal',

        [switch]$NoRestore
    )

    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Write-Error 'dotnet is required to run integration tests.'
        return 127
    }

    try {
        $resolvedWorkingDirectory = (Resolve-Path -LiteralPath $WorkingDirectory -ErrorAction Stop).Path
    }
    catch {
        Write-Error "Test working directory does not exist: $WorkingDirectory"
        return 2
    }

    $resolvedProjects = [System.Collections.Generic.List[string]]::new()
    foreach ($candidate in $ProjectPath) {
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            Write-Error 'ProjectPath cannot contain an empty path.'
            return 2
        }

        $candidatePath = if ([System.IO.Path]::IsPathRooted($candidate)) {
            $candidate
        }
        else {
            Join-Path $resolvedWorkingDirectory $candidate
        }

        try {
            $resolvedProject = (Resolve-Path -LiteralPath $candidatePath -ErrorAction Stop).Path
        }
        catch {
            Write-Error "Test project does not exist: $candidatePath"
            return 2
        }

        if ([System.IO.Path]::GetExtension($resolvedProject) -ne '.csproj') {
            Write-Error "Expected a .csproj file, got: $resolvedProject"
            return 2
        }

        $resolvedProjects.Add($resolvedProject)
    }

    if ($resolvedProjects.Count -eq 0) {
        Write-Error 'At least one test project must be provided.'
        return 2
    }

    Push-Location -LiteralPath $resolvedWorkingDirectory
    try {
        foreach ($project in $resolvedProjects) {
            Write-Host "Running integration tests: $project"
            $arguments = @(
                'test',
                '--project', $project,
                '--configuration', $Configuration,
                '--output', $TestOutput
            )
            if ($NoRestore) {
                $arguments += '--no-restore'
            }

            & dotnet @arguments | Out-Host
            $testExitCode = $LASTEXITCODE
            if ($testExitCode -ne 0) {
                return $testExitCode
            }
        }
    }
    finally {
        Pop-Location
    }

    return 0
}
