#!/usr/bin/env bash
# Measures hold plus release of the budget hold stores (in memory, MongoDB, PostgreSQL, Redis-fronted, Redis down) with one and two replicas.
# Needs Docker: it starts its own throwaway containers and touches no running installation. Extra arguments go to BenchmarkDotNet
# (for example --job dry for a quick check that every arm runs). Results: BenchmarkDotNet.Artifacts/results/.
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.."
exec dotnet run -c Release --project Lari/Lari.AI.Benchmarks -- --filter '*BudgetHoldBenchmarks*' "$@"
