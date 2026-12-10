#!/usr/bin/env bash
# The Rust benchmark's inputs, from the .NET suite (runtimes/csharp/benchmarks):
#   data/          each case's bytes (Nino.Benchmark --write-data): <Case>.nino.bin, <Case>.protobuf.bin, cases.json
#                  (each case's .NET type) and roots.txt (nino-gen's --roots: the case types that are not [NinoType]s)
#   src/model.rs   the cases' types and codecs (nino-gen --lang rust --serde on Nino.Benchmark.Schema, with roots.txt),
#                  which the benchmark looks up by each case's .NET type (model::with_nino_serde_type): a new C# case
#                  needs no Rust edit
# The Protocol Buffers messages need no step here: build.rs compiles the suite's .proto files.
# With --data, only data/ (CI: the committed src/model.rs is current, ci.yml checks it). NINO_BENCH_DATA moves data/.
# Needs the .NET SDK (runtimes/csharp/global.json).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
inputs=$here/../../csharp/benchmarks/bench-inputs.sh
data=${NINO_BENCH_DATA:-$here/data}

"$inputs" data "$data"
[[ ${1:-} == --data ]] && exit 0

"$inputs" codegen rust "$here/src" --serde --name model.rs --roots "$(cat "$data/roots.txt")"
