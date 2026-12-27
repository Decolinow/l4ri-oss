<#
.SYNOPSIS
    Exercises the distributed sample topology end to end.
.DESCRIPTION
    Builds and launches the sample control plane, retrieval workers and memory
    worker with a shared Qdrant store, then drives the console client through
    runtime overview, RAG ingest/search and memory ranking. Local gRPC uses
    h2c; do not expose these sample endpoints outside a trusted development
    environment.
.PARAMETER NoLaunch
    Uses hosts already running at ControlPlaneUrl and the sample gRPC ports.
.PARAMETER NoBuild
    Skips building when the solution has already been built.
.PARAMETER ControlPlaneUrl
    HTTP URL for the sample control-plane REST endpoints.
.PARAMETER QdrantUrl
    Existing Qdrant gRPC URL. When omitted, the script starts and removes an isolated temporary Qdrant container.
.EXAMPLE
    ./scripts/smoke-distributed.ps1
.EXAMPLE
    ./scripts/smoke-distributed.ps1 -NoLaunch -ControlPlaneUrl http://localhost:15080
#>
[CmdletBinding()]
param(
    [switch]$NoLaunch,
    [switch]$NoBuild,
    [string]$ControlPlaneUrl = "http://localhost:15080",
    [string]$QdrantUrl
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$controlPlaneProject = Join-Path $repoRoot "Lari/Lari.Samples.ControlPlaneHost/Lari.Samples.ControlPlaneHost.csproj"
$retrievalWorkerProject = Join-Path $repoRoot "Lari/Lari.Samples.RetrievalModuleWorker/Lari.Samples.RetrievalModuleWorker.csproj"
$memoryWorkerProject = Join-Path $repoRoot "Lari/Lari.Samples.MemoryModuleWorker/Lari.Samples.MemoryModuleWorker.csproj"
$clientProject = Join-Path $repoRoot "Lari/Lari.Samples.DistributedConsoleClient/Lari.Samples.DistributedConsoleClient.csproj"
$processes = @()
$tempPath = [IO.Path]::GetTempPath()
$qdrantContainerName = $null
$qdrantUrlForHosts = $QdrantUrl
$dockerCommand = Get-Command docker -ErrorAction SilentlyContinue
if ($dockerCommand) {
    $script:dockerLauncher = $dockerCommand.Source
    $script:dockerPrefix = @()
}
elseif (Get-Command wsl.exe -ErrorAction SilentlyContinue) {
    $script:dockerLauncher = "wsl.exe"
    $script:dockerPrefix = @("--exec", "docker")
}
else {
    $script:dockerLauncher = $null
    $script:dockerPrefix = @()
}

function Invoke-Docker {
    param([Parameter(ValueFromRemainingArguments)] [string[]]$DockerArguments)

    $arguments = @($script:dockerPrefix) + @($DockerArguments)
    & $script:dockerLauncher @arguments
}

function Stop-Hosts {
    foreach ($process in $processes) {
        if ($process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
}

function Start-SampleHost {
    param(
        [Parameter(Mandatory)] [string]$ProjectPath,
        [Parameter(Mandatory)] [string]$HttpPort,
        [Parameter(Mandatory)] [string]$GrpcPort,
        [Parameter(Mandatory)] [string]$LogName,
        [string]$TargetName,
        [string]$ServiceToken,
        [string]$QdrantUrl
    )

    $previousHttpPort = $env:Lari__HttpPort
    $previousGrpcPort = $env:Lari__GrpcHttp2Port
    $previousTargetName = [Environment]::GetEnvironmentVariable("Modules__distribution-control-plane__TargetName", "Process")
    $previousServiceToken = [Environment]::GetEnvironmentVariable("Modules__distribution-control-plane__ServiceToken", "Process")
    $previousQdrantUrl = $env:ConnectionStrings__Qdrant
    try {
        $env:Lari__HttpPort = $HttpPort
        $env:Lari__GrpcHttp2Port = $GrpcPort
        [Environment]::SetEnvironmentVariable("Modules__distribution-control-plane__TargetName", $TargetName, "Process")
        [Environment]::SetEnvironmentVariable("Modules__distribution-control-plane__ServiceToken", $ServiceToken, "Process")
        if ($QdrantUrl) { $env:ConnectionStrings__Qdrant = $QdrantUrl }
        return Start-Process -FilePath dotnet -ArgumentList @("run", "--no-build", "--no-restore", "--no-launch-profile", "--project", $ProjectPath) -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $tempPath "lari-smoke-$LogName.out.log") -RedirectStandardError (Join-Path $tempPath "lari-smoke-$LogName.err.log")
    }
    finally {
        $env:Lari__HttpPort = $previousHttpPort
        $env:Lari__GrpcHttp2Port = $previousGrpcPort
        [Environment]::SetEnvironmentVariable("Modules__distribution-control-plane__TargetName", $previousTargetName, "Process")
        [Environment]::SetEnvironmentVariable("Modules__distribution-control-plane__ServiceToken", $previousServiceToken, "Process")
        $env:ConnectionStrings__Qdrant = $previousQdrantUrl
    }
}

function Test-TcpPort {
    param([Parameter(Mandatory)] [int]$Port)

    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $connection = $client.ConnectAsync("127.0.0.1", $Port)
        # Not Task.IsCompletedSuccessfully: Windows PowerShell 5.1 (.NET Framework) has no such member.
        return $connection.Wait(500) -and $client.Connected
    }
    catch {
        return $false
    }
    finally {
        $client.Dispose()
    }
}

try {
    if (-not $NoBuild) {
        $solutionPath = Join-Path $repoRoot "Lari.slnx"
        if (-not (Test-Path $solutionPath)) {
            $solutionPath = Join-Path $repoRoot "Lari/Lari.slnx"
        }
        if (-not (Test-Path $solutionPath)) { throw "Could not find Lari.slnx in the repository." }
        Write-Host "Building the solution once before starting the sample hosts..."
        & dotnet build $solutionPath -v:q
        if ($LASTEXITCODE -ne 0) { throw "Build of the LARI solution failed." }
    }

    if (-not $NoLaunch) {
        if (-not $qdrantUrlForHosts) {
            if (-not $script:dockerLauncher) {
                throw "Docker is required to start the temporary shared Qdrant. Pass -QdrantUrl to use an existing Qdrant instance."
            }

            $qdrantContainerName = "lari-smoke-qdrant-$([guid]::NewGuid().ToString('N'))"
            Write-Host "Starting an isolated temporary Qdrant container..."
            Invoke-Docker run --detach --rm --name $qdrantContainerName --publish "127.0.0.1::6333" --publish "127.0.0.1::6334" qdrant/qdrant:latest | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Could not start the temporary Qdrant container." }

            $qdrantHttpBinding = (Invoke-Docker port $qdrantContainerName "6333/tcp" | Select-Object -First 1)
            $qdrantGrpcBinding = (Invoke-Docker port $qdrantContainerName "6334/tcp" | Select-Object -First 1)
            if (-not $qdrantHttpBinding -or -not $qdrantGrpcBinding) { throw "Could not read the temporary Qdrant port mappings." }
            $qdrantHttpPort = [int](($qdrantHttpBinding -split ":")[-1])
            $qdrantGrpcPort = [int](($qdrantGrpcBinding -split ":")[-1])
            $qdrantUrlForHosts = "http://127.0.0.1:$qdrantGrpcPort"

            $qdrantDeadline = (Get-Date).AddMinutes(2)
            $qdrantReady = $false
            while ((Get-Date) -lt $qdrantDeadline) {
                try {
                    $null = Invoke-WebRequest -Uri "http://127.0.0.1:$qdrantHttpPort/" -TimeoutSec 2 -ErrorAction Stop -UseBasicParsing
                    $qdrantReady = $true
                    break
                }
                catch {
                    Start-Sleep -Seconds 2
                }
            }
            if (-not $qdrantReady) { throw "The temporary Qdrant container did not become ready." }
        }

        Write-Host "Starting the control plane at $ControlPlaneUrl (gRPC on port 15000)..."
        $controlPlaneHttpPort = ([uri]$ControlPlaneUrl).Port
        $processes += Start-SampleHost -ProjectPath $controlPlaneProject -HttpPort "$controlPlaneHttpPort" -GrpcPort "15000" -LogName "controlplane" -QdrantUrl $qdrantUrlForHosts

        Write-Host "Starting the retrieval worker (gRPC on port 15443)..."
        $processes += Start-SampleHost -ProjectPath $retrievalWorkerProject -HttpPort "15445" -GrpcPort "15443" -LogName "retrieval" -TargetName "cluster-a" -ServiceToken "sample-cluster-a-token-local-demo-only" -QdrantUrl $qdrantUrlForHosts

        Write-Host "Starting a second retrieval worker (gRPC on port 15448)..."
        $processes += Start-SampleHost -ProjectPath $retrievalWorkerProject -HttpPort "15447" -GrpcPort "15448" -LogName "retrieval-b" -TargetName "cluster-b" -ServiceToken "sample-cluster-b-token-local-demo-only" -QdrantUrl $qdrantUrlForHosts

        Write-Host "Starting the memory worker (gRPC on port 15444)..."
        $processes += Start-SampleHost -ProjectPath $memoryWorkerProject -HttpPort "15446" -GrpcPort "15444" -LogName "memory" -TargetName "cluster-a" -ServiceToken "sample-memory-cluster-a-token-local-demo-only"

        $deadline = (Get-Date).AddMinutes(2)
        $up = $false
        while ((Get-Date) -lt $deadline) {
            if (@($processes | Where-Object { $_.HasExited }).Count -gt 0) {
                break
            }

            try {
                $response = Invoke-WebRequest -Uri "$ControlPlaneUrl/api/admin/runtime/overview/tenant-a" -TimeoutSec 3 -ErrorAction Stop -UseBasicParsing
                if ($response.StatusCode -eq 200 -and (Test-TcpPort 15443) -and (Test-TcpPort 15444) -and (Test-TcpPort 15448)) { $up = $true; break }
            }
            catch {
                Start-Sleep -Seconds 2
            }
        }

        if (-not $up) {
            Write-Host "A sample host did not become healthy in time." -ForegroundColor Red
            foreach ($name in @("controlplane", "retrieval", "retrieval-b", "memory")) {
                $errorLog = Join-Path $tempPath "lari-smoke-$name.err.log"
                if (Test-Path $errorLog) {
                    Write-Host "--- $name ---"
                    Get-Content $errorLog -Tail 25
                }
            }
            throw "Distributed sample hosts did not become healthy."
        }
    }

    Write-Host "Binding tenant-b to retrieval cluster-b..."
    $bindingBody = @{ targetName = "cluster-b" } | ConvertTo-Json -Compress
    Invoke-RestMethod -Method Put -Uri "$ControlPlaneUrl/api/admin/distribution/bindings/tenant-b/retrieval" -ContentType "application/json" -Body $bindingBody | Out-Null

    Write-Host "Running the console client against retrieval cluster-a..."
    & dotnet run --no-build --no-restore --project $clientProject -- --base-url $ControlPlaneUrl --tenant tenant-a
    if ($LASTEXITCODE -ne 0) {
        throw "Smoke client returned exit code $LASTEXITCODE."
    }

    Write-Host "Running the console client against retrieval cluster-b..."
    & dotnet run --no-build --no-restore --project $clientProject -- --base-url $ControlPlaneUrl --tenant tenant-b
    if ($LASTEXITCODE -ne 0) {
        throw "Smoke client returned exit code $LASTEXITCODE."
    }

    Write-Host ""
    Write-Host "Distributed sample smoke passed." -ForegroundColor Green
    exit 0
}
catch {
    Write-Host "Distributed sample smoke failed: $_" -ForegroundColor Red
    exit 1
}
finally {
    Stop-Hosts
    if ($qdrantContainerName) {
        Invoke-Docker rm --force $qdrantContainerName | Out-Null
    }
}
