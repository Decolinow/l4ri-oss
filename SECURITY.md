# Security policy

## Reporting a vulnerability

Please report suspected vulnerabilities through [GitHub private vulnerability reporting](https://github.com/Decolinow/l4ri-oss/security/advisories/new). This opens a private conversation with the maintainers. Do not disclose an unpatched vulnerability in a public issue, discussion or pull request.

If private reporting is unavailable, open a public issue that says only that you need a private channel for a security report, with no technical details, and a maintainer will arrange one.

Please include:

- the affected package, version and commit;
- a description of the impact and the conditions needed to trigger it;
- steps or a minimal proof of concept to reproduce it;
- whether you plan to disclose it publicly, and any deadline you need us to know about.

Do not include real credentials, customer data or other people's personal information in a report.

## What to expect

We aim to acknowledge a report within a few working days and to keep you informed while we investigate. This is a goal, not a guarantee: the project is maintained by a small team and promises no response or fix time. We ask for coordinated disclosure: please give us a reasonable period to release a fix before you publish details. We credit reporters in the release notes unless they prefer to stay anonymous.

## Scope

In scope are the first-party packages, the community API host, the community web host, the Helm charts and the scripts in this repository. Framework security controls are described in the [security guide](docs/security/index.md).

Out of scope: vulnerabilities in third-party dependencies that are not exploitable through Lari.AI (report those upstream), findings that need a host that is already misconfigured against the documentation, and the deployment, authentication policy, secrets management and product APIs of applications built on Lari.AI, which their owners control.

## Supported versions

During the beta period, reports are triaged against the current default branch, and only the latest beta of the latest release line receives fixes.
