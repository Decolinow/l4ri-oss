# Local package feed

Projects in this repository build from project references. To exercise the package boundary, a consumer can pack the framework to a local NuGet feed under one immutable version and build against it. Local feeds are validation artifacts, never release artifacts. The packages are built from source or from a local feed.

## Scripts

| Script | Purpose |
| --- | --- |
| `scripts/pack-core.ps1` | Packs `Lari.AI.Core` only. |
| `scripts/pack-framework.ps1` | Packs all 59 framework packages listed in [package inventory](packages/index.md). |
| `scripts/new-local-feed-config.ps1` | Writes an isolated `nuget.config` that maps the 59 packed IDs to the local feed and every other ID to nuget.org. Takes `-FeedPath` (must exist) and `-OutputPath` (must not exist). |

Both pack scripts take the mandatory `-Version` and `-OutputDirectory` (created when missing) and need `dotnet` and `git`. They must run from a repository whose root is the Git root, and they require a clean worktree (untracked files count as changes), stamp the source commit into each package's repository metadata, refuse to overwrite an existing package of the same ID and version, and verify ID, version, commit and SHA-256 before reporting success. A failed run can leave earlier packages in the output directory; use a new version or directory afterwards. Neither script publishes.

Packages carry dependencies on the matching version of the packages they reference (Core, `Lari.AI.Storage`, the MongoDB base adapter, the streaming, logging and Distribution contracts), so use one explicit version for the whole feed. `Lari.AI.Observability.OpenTelemetry` does not depend on Runtime. Test projects, `Lari.AI.Api`, `Lari.AI.Benchmarks`, the samples and `Lari.AI.Persistence.Integration.ProcessHost` are not packed.

## Build an isolated feed

```powershell
$version = '0.1.0-local.1'   # never used before in this feed
$feed = Join-Path $env:TEMP "l4ri-feed-$version"
./scripts/pack-framework.ps1 -Version $version -OutputDirectory $feed
$nugetConfig = Join-Path $env:TEMP "l4ri-feed-$version.nuget.config"
./scripts/new-local-feed-config.ps1 -FeedPath $feed -OutputPath $nugetConfig
```

## Build in package mode

`Directory.Build.props` switches production references from project references to packages. `LariUseCorePackage`, `LariUseRuntimePackage`, `LariUseDocumentsPackage` and `LariUseModulePackages` each need a matching `LariCorePackageVersion`, `LariRuntimePackageVersion`, `LariDocumentsPackageVersion` or `LariModulePackageVersion`; the last three also require `LariUseCorePackage=true`, and the build fails otherwise. Test projects stay source projects and only their production references switch; sample hosts are never packages, so `Lari.Samples.ControlPlaneHost.Tests` keeps a project reference to its host.

Check the community HTTP host against the packages it would consume:

```powershell
$properties = @(
  '-p:LariUseCorePackage=true', "-p:LariCorePackageVersion=$version",
  '-p:LariUseRuntimePackage=true', "-p:LariRuntimePackageVersion=$version",
  '-p:LariUseDocumentsPackage=true', "-p:LariDocumentsPackageVersion=$version",
  '-p:LariUseModulePackages=true', "-p:LariModulePackageVersion=$version"
)
dotnet restore Lari/Lari.AI.Api.Tests/Lari.AI.Api.Tests.csproj --configfile $nugetConfig @properties -p:RestoreForce=true
dotnet test Lari/Lari.AI.Api.Tests/Lari.AI.Api.Tests.csproj --configuration Release --no-restore -v:q @properties
```

Run source mode and package mode sequentially; they share each project's `obj` directory.
