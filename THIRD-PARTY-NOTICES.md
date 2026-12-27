# Third-party notices

Lari.AI is distributed under the GNU Affero General Public License, version 3 or later (see [`LICENSE`](LICENSE) and [`NOTICE`](NOTICE)). It builds on the third-party software listed here, which stays under its own license. This file names the main components that the repository's artifacts (the NuGet packages, the `@lari/web` npm package, the reference web host and the container and chart assets) ship or reference, with the version pinned in this repository and the license that the package declares. It does not reproduce the license texts of permissive components; follow the links, or the `license` metadata of each package, for the full terms. The one exception is the font license in [Fonts](#fonts), because that license requires its text to accompany the font files.

This list was derived from `Directory.Packages.props`, the project files, and the `package-lock.json` files of the frontend at version `0.1.0-beta-03`. It is a good-faith inventory, not legal advice, and is not a substitute for the notices shipped inside each package. Packages used only to build or test (test frameworks, Testcontainers, BenchmarkDotNet, bundlers, linters) are not listed because they are not part of the artifacts. When a dependency changes, update this file in the same change.

## .NET packages

Direct package references of the library, host and sample projects (the central versions are in [`Directory.Packages.props`](Directory.Packages.props)). Their own dependencies are mostly further Microsoft, Google, AWS and Azure packages under the MIT or Apache-2.0 licenses; `dotnet list package --include-transitive` shows the full set.

| Package | Version | License |
| --- | --- | --- |
| [AWSSDK.Bedrock](https://www.nuget.org/packages/AWSSDK.Bedrock) | 4.0.101 | Apache-2.0 |
| [AWSSDK.BedrockRuntime](https://www.nuget.org/packages/AWSSDK.BedrockRuntime) | 4.0.101.4 | Apache-2.0 |
| [AWSSDK.S3](https://www.nuget.org/packages/AWSSDK.S3) | 4.0.102.4 | Apache-2.0 |
| [Azure.Storage.Blobs](https://www.nuget.org/packages/Azure.Storage.Blobs) | 12.29.2 | MIT |
| [Confluent.Kafka](https://www.nuget.org/packages/Confluent.Kafka) | 2.15.0 | Apache-2.0 (bundles librdkafka, BSD-2-Clause) |
| [DocumentFormat.OpenXml](https://www.nuget.org/packages/DocumentFormat.OpenXml) | 3.5.1 | MIT |
| [ExcelDataReader](https://www.nuget.org/packages/ExcelDataReader) and ExcelDataReader.DataSet | 3.9.0 | MIT |
| [Google.Cloud.AIPlatform.V1](https://www.nuget.org/packages/Google.Cloud.AIPlatform.V1) | 3.76.0 | Apache-2.0 |
| [Google.Cloud.Storage.V1](https://www.nuget.org/packages/Google.Cloud.Storage.V1) | 4.15.0 | Apache-2.0 |
| [Grpc.AspNetCore](https://www.nuget.org/packages/Grpc.AspNetCore), Grpc.Net.Client, Grpc.Tools | 2.83.0 | Apache-2.0 |
| [Microsoft.Extensions.AI](https://www.nuget.org/packages/Microsoft.Extensions.AI) and Microsoft.Extensions.AI.Abstractions | 10.9.0 | MIT |
| [Microsoft.Extensions.\*](https://www.nuget.org/profiles/dotnetframework) (Configuration.Abstractions, Configuration.Binder, DependencyInjection, DependencyInjection.Abstractions, Hosting.Abstractions, Http, Logging.Abstractions, Options) | 10.0.11 | MIT |
| [Microsoft.ML.OnnxRuntime](https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime) | 1.29.0 | MIT |
| [Microsoft.ML.Tokenizers](https://www.nuget.org/packages/Microsoft.ML.Tokenizers) | 2.0.0 | MIT |
| [MongoDB.Driver](https://www.nuget.org/packages/MongoDB.Driver) | 3.11.0 | Apache-2.0 |
| [Neo4j.Driver](https://www.nuget.org/packages/Neo4j.Driver) | 6.3.0 | Apache-2.0 |
| [Npgsql](https://www.nuget.org/packages/Npgsql) | 10.0.3 | PostgreSQL License |
| [OpenTelemetry](https://www.nuget.org/packages/OpenTelemetry) (also .Api, .Extensions.Hosting, .Exporter.OpenTelemetryProtocol, .Instrumentation.AspNetCore, .Instrumentation.Http, .Instrumentation.Runtime) | 1.18.0 | Apache-2.0 |
| [OpenTelemetry.Exporter.Prometheus.AspNetCore](https://www.nuget.org/packages/OpenTelemetry.Exporter.Prometheus.AspNetCore) | 1.18.0-beta.1 | Apache-2.0 (reference host only, not packed) |
| [Magick.NET-Q8-AnyCPU](https://www.nuget.org/packages/Magick.NET-Q8-AnyCPU) (.NET wrapper with the native ImageMagick libraries) | 15.1.0 | Apache-2.0 |
| [Parquet.Net](https://www.nuget.org/packages/Parquet.Net) | 6.1.0 | MIT |
| [PdfPig](https://www.nuget.org/packages/PdfPig) | 0.1.16 | Apache-2.0 |
| [Polly.Core](https://www.nuget.org/packages/Polly.Core) | 8.7.0 | BSD-3-Clause |
| [Qdrant.Client](https://www.nuget.org/packages/Qdrant.Client) | 1.19.0 | Apache-2.0 |
| [Serilog](https://www.nuget.org/packages/Serilog), Serilog.AspNetCore (9.0.0), Serilog.Sinks.Console (6.0.0), Serilog.Sinks.Elasticsearch (10.0.0), Serilog.Sinks.OpenTelemetry (4.2.0) | 4.2.0 | Apache-2.0 |
| [Serilog.Enrichers.Span](https://www.nuget.org/packages/Serilog.Enrichers.Span) | 3.1.0 | MIT |
| [StackExchange.Redis](https://www.nuget.org/packages/StackExchange.Redis) | 3.1.31 | MIT |
| [System.Threading.RateLimiting](https://www.nuget.org/packages/System.Threading.RateLimiting) | 10.0.11 | MIT |
| [Tesseract](https://www.nuget.org/packages/Tesseract) (.NET wrapper with the native Tesseract and Leptonica libraries) | 5.2.0 | Apache-2.0 |

The Tesseract language data (`*.traineddata`) is not part of this repository or its packages; the host that enables OCR deploys it and is responsible for the license of the data it chooses (the official `tessdata` models are Apache-2.0).

## Frontend packages (`@lari/web` and the reference web host)

Direct runtime dependencies of `frontend/packages/web` and `frontend/apps/oss-web`, at the versions resolved in their `package-lock.json` files.

| Package | Version | License |
| --- | --- | --- |
| [react](https://www.npmjs.com/package/react), react-dom | 19.3.1 | MIT |
| [antd](https://www.npmjs.com/package/antd) | 6.7.0 | MIT |
| [@ant-design/icons](https://www.npmjs.com/package/@ant-design/icons) | 6.3.4 | MIT |
| [@ant-design/plots](https://www.npmjs.com/package/@ant-design/plots) (with the AntV G2 family) | 2.6.8 | MIT |
| [@microsoft/signalr](https://www.npmjs.com/package/@microsoft/signalr) | 10.0.11 | MIT |
| [dayjs](https://www.npmjs.com/package/dayjs) | 1.11.23 | MIT |
| [dompurify](https://www.npmjs.com/package/dompurify) | 3.5.2 | MPL-2.0 OR Apache-2.0 (this project uses it under Apache-2.0) |
| [lucide-react](https://www.npmjs.com/package/lucide-react) | 1.69.0 | ISC |
| [marked](https://www.npmjs.com/package/marked) | 18.1.3 | MIT |
| [@fontsource-variable/inter](https://www.npmjs.com/package/@fontsource-variable/inter) | 5.3.0 | SIL Open Font License 1.1 (see [Fonts](#fonts)) |

The production dependency trees of the two lock files resolve to 179 packages besides Lari's own. By declared license: MIT (about 145), ISC (23, including the D3 modules and `internmap`), BSD-3-Clause (`d3-ease`, `d3-regression`, `rw`, `tough-cookie`), BSD-2-Clause (`webidl-conversions`), 0BSD (`tslib`), Unlicense (`fetch-cookie`), MIT AND ISC (`@antv/vendor`), MPL-2.0 OR Apache-2.0 (`dompurify`) and OFL-1.1 (the Inter font). `@antv/g2-extension-plot` declares no `license` field in its metadata, but ships an MIT license file. There is no GPL, AGPL, SSPL, Commons Clause or non-commercial dependency among the .NET packages or the frontend packages above.

## Fonts

`@fontsource-variable/inter` bundles the variable Inter font files, which the web shell imports (`frontend/packages/web/src/index.css`) and the web host build copies into its static assets.

> Copyright 2016 The Inter Project Authors (<https://github.com/rsms/inter>)
>
> This Font Software is licensed under the SIL Open Font License, Version 1.1. The license text is reproduced below and is also available with a FAQ at <https://openfontlicense.org>.

The Open Font License allows the font to be used, embedded, redistributed and modified, including inside commercial software, with these conditions: the copyright notice and the license text must accompany every copy of the font files; the font may not be sold by itself; a modified version must not use a Reserved Font Name (this font declares none) and stays under the OFL. A container image or web bundle that serves the Inter files must therefore carry this notice and the text below, which is why the web host image copies this file next to the bundle.

```text
SIL OPEN FONT LICENSE Version 1.1 - 26 February 2007

PREAMBLE
The goals of the Open Font License (OFL) are to stimulate worldwide
development of collaborative font projects, to support the font creation
efforts of academic and linguistic communities, and to provide a free and
open framework in which fonts may be shared and improved in partnership
with others.

The OFL allows the licensed fonts to be used, studied, modified and
redistributed freely as long as they are not sold by themselves. The
fonts, including any derivative works, can be bundled, embedded,
redistributed and/or sold with any software provided that any reserved
names are not used by derivative works. The fonts and derivatives,
however, cannot be released under any other type of license. The
requirement for fonts to remain under this license does not apply
to any document created using the fonts or their derivatives.

DEFINITIONS
"Font Software" refers to the set of files released by the Copyright
Holder(s) under this license and clearly marked as such. This may
include source files, build scripts and documentation.

"Reserved Font Name" refers to any names specified as such after the
copyright statement(s).

"Original Version" refers to the collection of Font Software components as
distributed by the Copyright Holder(s).

"Modified Version" refers to any derivative made by adding to, deleting,
or substituting -- in part or in whole -- any of the components of the
Original Version, by changing formats or by porting the Font Software to a
new environment.

"Author" refers to any designer, engineer, programmer, technical
writer or other person who contributed to the Font Software.

PERMISSION & CONDITIONS
Permission is hereby granted, free of charge, to any person obtaining
a copy of the Font Software, to use, study, copy, merge, embed, modify,
redistribute, and sell modified and unmodified copies of the Font
Software, subject to the following conditions:

1) Neither the Font Software nor any of its individual components,
in Original or Modified Versions, may be sold by itself.

2) Original or Modified Versions of the Font Software may be bundled,
redistributed and/or sold with any software, provided that each copy
contains the above copyright notice and this license. These can be
included either as stand-alone text files, human-readable headers or
in the appropriate machine-readable metadata fields within text or
binary files as long as those fields can be easily viewed by the user.

3) No Modified Version of the Font Software may use the Reserved Font
Name(s) unless explicit written permission is granted by the corresponding
Copyright Holder. This restriction only applies to the primary font name as
presented to the users.

4) The name(s) of the Copyright Holder(s) or the Author(s) of the Font
Software shall not be used to promote, endorse or advertise any
Modified Version, except to acknowledge the contribution(s) of the
Copyright Holder(s) and the Author(s) or with their explicit written
permission.

5) The Font Software, modified or unmodified, in part or in whole,
must be distributed entirely under this license, and must not be
distributed under any other license. The requirement for fonts to
remain under this license does not apply to any document created
using the Font Software.

TERMINATION
This license becomes null and void if any of the above conditions are
not met.

DISCLAIMER
THE FONT SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO ANY WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT
OF COPYRIGHT, PATENT, TRADEMARK, OR OTHER RIGHT. IN NO EVENT SHALL THE
COPYRIGHT HOLDER BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, INCLUDING ANY GENERAL, SPECIAL, INDIRECT, INCIDENTAL,
OR CONSEQUENTIAL DAMAGES, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF THE USE OR INABILITY TO USE THE FONT
SOFTWARE OR FROM OTHER DEALINGS IN THE FONT SOFTWARE.
```

## Container images that the deployment assets reference

The Compose files and the Helm charts name these images. They are pulled by the operator when installing; they are not part of the Lari.AI source packages and the repository does not redistribute them. Each stays under its own license, and the operator who runs or redistributes an image is responsible for complying with it. The versions below are the defaults at `0.1.0-beta-03`; the charts let you replace every image.

| Component | Default image | License of the upstream project |
| --- | --- | --- |
| MongoDB server | `mongo` 8.0 | SSPL-1.0 (Server Side Public License) |
| Redis | `redis` 8.12 | Redis 8 is tri-licensed: RSALv2, SSPLv1 or AGPLv3, at the recipient's choice |
| Neo4j Community | `neo4j` 2026.10 community | GPL-3.0 (Community Edition) |
| Grafana, Loki, Tempo | `grafana/grafana`, `grafana/loki`, `grafana/tempo` | AGPL-3.0 |
| S3-compatible object storage (embedded store of the infrastructure chart) | `chrislusf/seaweedfs` 4.55 (official SeaweedFS image) | Apache-2.0 |
| PostgreSQL | `postgres` 17 | PostgreSQL License |
| Qdrant | `qdrant/qdrant` 1.20 | Apache-2.0 |
| Prometheus, OpenTelemetry Collector, Apache Kafka, kube-state-metrics, cAdvisor, Percona MongoDB exporter | `prom/prometheus`, `otel/opentelemetry-collector-contrib`, `apache/kafka`, and the others | Apache-2.0 |
| nginx (frontend image base) | `nginxinc/nginx-unprivileged` | BSD-2-Clause |
| .NET runtime and SDK (API image base) | `mcr.microsoft.com/dotnet/aspnet`, `sdk` | MIT |
| BusyBox (init wait step) | `busybox` | GPL-2.0-only |

An optional image (`Lari/Lari.AI.Api/Dockerfile.cli-agents`) installs the Claude Code, Codex and OpenCode command-line tools at build time, with the versions pinned in that file. Those tools are not distributed with this repository; they are installed by whoever builds the image, under their own terms (Claude Code is proprietary software under Anthropic's terms, Codex CLI is Apache-2.0, OpenCode is MIT).

The AGPL, SSPL and GPL conditions of these images apply to the images and to modifications of those programs, not to Lari.AI code that talks to them over the network. Check them against your own distribution and hosting model before you ship an image to others.

## Samples and assets

The avatar studio sample portrait under `Lari/Lari.Samples.AvatarStudio/data` is a synthetic placeholder that shows no real person. Provider names, product names and logos mentioned in the documentation belong to their owners and are used only to identify the services that the adapters talk to.
