# Contributing to Lari.AI

Thanks for helping improve the framework. This repository contains reusable .NET packages, a community API host, a shared React frontend and samples. The consuming application owns its product API, product screens, deployment and tenant policy.

By taking part you agree to follow the [code of conduct](CODE_OF_CONDUCT.md). Report vulnerabilities privately using [SECURITY.md](SECURITY.md), never in a public issue.

## Ways to contribute

- **Bugs and questions.** Open an issue with the version or commit, what you expected, what happened and the smallest steps to reproduce it. Search existing issues and the [documentation](docs/README.md) first.
- **Feature ideas.** Open an issue before you write a large change, so the design can be agreed first. Search the existing issues first: the gap may already be known.
- **Pull requests.** Fixes, tests and documentation are welcome. See below.

## Development setup

Install the .NET SDK version pinned in `global.json` (10.0.400), then clone and build the solution:

```bash
git clone https://github.com/Decolinow/l4ri-oss.git
cd l4ri-oss
dotnet build Lari.slnx
```

The build treats warnings as errors. Run the whole test suite from the repository root:

```bash
dotnet test --solution Lari.slnx
```

Test projects are xunit v3 executables on Microsoft.Testing.Platform. To run one project, or one class, build first and then run it:

```bash
dotnet run --no-build --project Lari/Lari.AI.Runtime.Tests -- --filter-class "*DelegationTests"
```

The solution contains in-memory unit and contract tests. Persistence integration tests may use Testcontainers and need Docker. Test infrastructure never defaults to a local endpoint: an existing service (a local Redis, MongoDB, Qdrant, Neo4j, PostgreSQL, Kafka or object-storage emulator) is used only when you set its `LARI_TEST_*` connection variable explicitly, and otherwise the dependent tests start a disposable container (`LARI_TEST_INFRA_MODE=auto` or `testcontainers`) or are skipped (`external`). Without Docker, `auto` skips the persistence tests that need a container; CI uses `testcontainers`, which fails instead. A test that needs infrastructure must follow the same rule; an architecture test rejects loopback addresses with well-known infrastructure ports in test sources. Channel and provider tests use fake HTTP servers and fixtures; they do not need real provider credentials or publish live content. Live tests are opt-in through environment variables that the relevant guide names (for example `LARI_TEST_LIVE_<PROVIDER>=1`, `LARI_OBS_CONTRACT=1`) and do not run by default. The distributed sample smoke runs with `./scripts/smoke-distributed.ps1`.

For the frontend, Node.js 20 or later is required; the commands are in the [frontend README](frontend/README.md):

```bash
npm ci --prefix frontend/packages/web
npm test --prefix frontend/packages/web
```

The CI workflow ([ci.yml](.github/workflows/ci.yml)) additionally checks the host build, the container and Compose smoke tests and the Helm charts; [scripts/README.md](scripts/README.md) lists the scripts and their prerequisites.

## Project boundaries

- Keep provider-neutral domain contracts and ports in `Lari.AI.Core`. Core references no database, HTTP or vendor SDK.
- Keep orchestration and in-process implementations in `Lari.AI.Runtime`.
- Put vendor SDKs, HTTP request mapping, credentials and service registration in the corresponding adapter project.
- Keep product APIs, workflows, screens and domain modules out of this repository.
- Treat service tokens, OAuth values and API keys as secrets. Use environment variables or a secret manager; never commit real credentials, customer data or machine-specific paths.

Read [the architecture guide](docs/ARCHITECTURE.md) before changing dependency direction; the architecture tests enforce it. When a public contract, configuration key or sample behavior changes, update the corresponding guide under `docs/` in the same change. Do not edit the [changelog](CHANGELOG.md): a change that a user can notice adds a changelog fragment (below).

## Changelog fragments

Add `changelog/unreleased/<slug>.md` in the same commit as the code; the release builds `CHANGELOG.md` from these files.

```markdown
---
type: fixed
scope: web
---
What changed for the user, in one paragraph
```

`type` is `breaking`, `security`, `added`, `changed`, `fixed` or `documentation`; `scope` is optional. Links are relative to the fragment (`../../docs/upgrading.md`). Every `feat`, `fix`, `perf` or breaking commit needs a new or changed fragment (`type: breaking` for a breaking one), unless its message has the line `Changelog: skip`. `node scripts/check-changelog.mjs` checks this, and CI runs it.

## Pull requests

Keep each change focused, include tests for behavior changes, and state which commands you ran. Run `git diff --check` before opening the pull request, and `node scripts/check-doc-links.mjs`, `node scripts/check-doc-claims.mjs` (add `--identifiers` after a larger documentation change) and `node scripts/check-mojibake.mjs` when you change Markdown. Commit messages follow the `type(scope): summary` style used in the history (`feat`, `fix`, `test`, `docs`, `refactor`). Documentation, code comments and identifiers are in English. Packages are not published; local validation feeds are for testing only, and releases are prepared by the maintainers.

Public APIs are pre-1.0 and can change between beta versions, but flag a breaking change in the pull request description and in the commit (`!` after the type, or a `BREAKING CHANGE:` line in the body), and add a `breaking` fragment, so the changelog lists it first.

## License of contributions

Contributions are distributed under the [GNU Affero General Public License, version 3 or later](LICENSE) (SPDX `AGPL-3.0-or-later`), and contributors retain their copyright. Because the project also offers a separate paid commercial license, by opening a pull request you confirm that you have the right to submit the contribution and you grant the maintainer a perpetual, worldwide, non-exclusive, royalty-free right to use, modify and relicense it, including under commercial terms, while you keep your copyright. If you cannot give that grant (for example because your employer owns the work), say so in the pull request before it is reviewed; such a contribution can only be accepted under the AGPL and is excluded from the commercial license. See the [licensing guide](docs/licensing.md). Framework security controls are described in the [security guide](docs/security/index.md).
