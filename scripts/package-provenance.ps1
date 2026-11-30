function Get-LariSourceCommit {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string]$RepositoryRoot
    )

    $root = (Resolve-Path -LiteralPath $RepositoryRoot).Path
    $topLevel = (& git -C $root rev-parse --show-toplevel 2>$null)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($topLevel)) {
        throw "Could not resolve the Git root for package source: $root"
    }
    $topLevel = (Resolve-Path -LiteralPath $topLevel.Trim()).Path
    if (-not [string]::Equals($root.TrimEnd([IO.Path]::DirectorySeparatorChar), $topLevel.TrimEnd([IO.Path]::DirectorySeparatorChar), [StringComparison]::OrdinalIgnoreCase)) {
        throw "Package source is not the root of its Git checkout: $root"
    }

    $commit = (& git -C $root rev-parse HEAD 2>$null).Trim()
    if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{40}$') {
        throw "Could not resolve a full Git commit for package source: $root"
    }

    $changes = @(& git -C $root status --porcelain --untracked-files=all 2>$null)
    if ($LASTEXITCODE -ne 0) {
        throw "Could not verify the package source worktree: $root"
    }
    if ($changes.Count -gt 0) {
        throw "Refusing to package a dirty OSS source tree. Commit or remove these changes first: $($changes -join '; ')"
    }

    return $commit
}

function Test-LariNuGetPackageFeed {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string]$PackageDirectory,

        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string]$Version,

        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string]$RepositoryCommit,

        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string[]]$ExpectedPackageIds
    )

    $directory = (Resolve-Path -LiteralPath $PackageDirectory).Path
    if ($RepositoryCommit -notmatch '^[0-9a-f]{40}$') {
        throw 'RepositoryCommit must be a full lowercase 40-character Git SHA.'
    }
    if ($Version -notmatch '^\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z][0-9A-Za-z.-]*)?(?:\+[0-9A-Za-z][0-9A-Za-z.-]*)?$') {
        throw "Invalid NuGet package version: $Version"
    }
    if (@($ExpectedPackageIds | Sort-Object -Unique).Count -ne $ExpectedPackageIds.Count) {
        throw 'ExpectedPackageIds contains duplicates.'
    }

    Add-Type -AssemblyName System.IO.Compression
    foreach ($packageId in $ExpectedPackageIds) {
        $packagePath = Join-Path $directory "$packageId.$Version.nupkg"
        if (-not (Test-Path -LiteralPath $packagePath -PathType Leaf)) {
            throw "Expected package was not created: $packagePath"
        }

        $fileStream = [IO.File]::OpenRead($packagePath)
        $archive = $null
        try {
            $archive = [IO.Compression.ZipArchive]::new($fileStream, [IO.Compression.ZipArchiveMode]::Read, $false)
            $nuspecEntries = @($archive.Entries | Where-Object { $_.FullName -match '^[^/]+\.nuspec$' })
            if ($nuspecEntries.Count -ne 1) {
                throw "Expected one root nuspec in package: $packagePath"
            }

            $entryStream = $nuspecEntries[0].Open()
            try {
                $reader = [IO.StreamReader]::new($entryStream)
                try {
                    [xml]$nuspec = $reader.ReadToEnd()
                }
                finally {
                    $reader.Dispose()
                }
            }
            finally {
                $entryStream.Dispose()
            }
        }
        finally {
            if ($null -ne $archive) { $archive.Dispose() }
            $fileStream.Dispose()
        }

        $metadata = $nuspec.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
        $idNode = $metadata.SelectSingleNode("./*[local-name()='id']")
        $versionNode = $metadata.SelectSingleNode("./*[local-name()='version']")
        $repositoryNode = $metadata.SelectSingleNode("./*[local-name()='repository']")
        if ($null -eq $idNode -or $idNode.InnerText -ne $packageId) {
            throw "Package id in nuspec does not match '$packageId': $packagePath"
        }
        if ($null -eq $versionNode -or $versionNode.InnerText -ne $Version) {
            throw "Package version in nuspec does not match '$Version': $packagePath"
        }
        if ($null -eq $repositoryNode -or $repositoryNode.GetAttribute('url') -ne 'https://github.com/Decolinow/l4ri-oss') {
            throw "NuGet repository URL is missing or incorrect: $packagePath"
        }
        if ($repositoryNode.GetAttribute('commit') -ne $RepositoryCommit) {
            throw "NuGet repository commit does not match ${RepositoryCommit}: $packagePath"
        }

        [pscustomobject]@{
            PackageId = $packageId
            Version = $Version
            RepositoryCommit = $RepositoryCommit
            Sha256 = (Get-FileHash -LiteralPath $packagePath -Algorithm SHA256).Hash
            Path = $packagePath
        }
    }
}
