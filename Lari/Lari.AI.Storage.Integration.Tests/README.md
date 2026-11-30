# Lari.AI.Storage.Integration.Tests

Live integration coverage for the community Azure Blob, GCS, and S3 object-storage adapters. Each provider runs the shared `ObjectStorageContractTests` suite against its emulator and creates a uniquely named container or bucket per test class.

`LARI_TEST_INFRA_MODE` controls endpoint selection:

- `auto` (default): use an explicitly configured, reachable external endpoint; otherwise try disposable Testcontainers.
- `external`: use only explicitly configured endpoints and skip provider tests when an endpoint is not configured or unavailable.
- `testcontainers`: require disposable containers; fixture initialization fails if the container runtime cannot start them.

Endpoint variables are `LARI_TEST_AZURE_BLOB`, `LARI_TEST_GCS_HOST`, `LARI_TEST_GCS_PORT`, `LARI_TEST_S3_ENDPOINT`, `LARI_TEST_S3_ACCESS_KEY`, and `LARI_TEST_S3_SECRET_KEY`. They have no defaults: a provider is used externally only when all of its variables are set (`LARI_TEST_AZURE_BLOB`; `LARI_TEST_GCS_HOST` and `LARI_TEST_GCS_PORT`; the three S3 variables), and nothing connects to a local MinIO, Azurite or fake-gcs-server that is not explicitly configured. Without the variables the provider tests are skipped. Testcontainers mode starts Azurite `3.37.0`, fake-gcs-server `1.54.0`, and S3Mock `5.2.3`. The per-adapter contract suites (`Lari.AI.Storage.Aws.S3.Tests`, `Lari.AI.Storage.Azure.Blob.Tests`, `Lari.AI.Storage.Google.Gcs.Tests`) follow the same rule with `LARI_TEST_S3_ENDPOINT` plus keys, `LARI_TEST_AZURE_BLOB_CONNECTION` and `LARI_TEST_GCS_ENDPOINT`. The GCS adapter uses the JSON API base path required by fake-gcs-server, and the fixture publishes the resumable-upload callback URL on the host. `STORAGE_EMULATOR_HOST` is set temporarily by the GCS test and restored afterward.

Run the project with `dotnet test --project Lari/Lari.AI.Storage.Integration.Tests/Lari.AI.Storage.Integration.Tests.csproj`. For a deterministic local emulator run, set `LARI_TEST_INFRA_MODE=testcontainers` and use a working Docker-compatible runtime. Execute .NET in the same OS/runtime environment as the Docker daemon.
