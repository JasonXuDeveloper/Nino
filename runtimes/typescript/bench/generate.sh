#!/usr/bin/env bash
# The TypeScript benchmark's inputs, from the .NET suite (runtimes/csharp/benchmarks), all ignored:
#   out/data/     each case's bytes (Nino.Benchmark --write-data): <Case>.nino.bin, <Case>.protobuf.bin, cases.json (each
#                 case's .NET type) and roots.txt (nino-gen's --roots: the case types that are not [NinoType]s)
#   gen/model.ts  the cases' types and codecs (nino-gen --lang ts on Nino.Benchmark.Schema, with roots.txt), which the
#                 benchmark looks up by each case's .NET type (ninoCodecOf): a new C# case needs no TypeScript edit;
#                 gen/nino.ts is the runtime beside it
#   gen/pb/       the Protocol Buffers messages of the suite's .proto files (protobuf-es, buf.gen.yaml), whose bytes
#                 protobuf-net writes
# NINO_BENCH_DATA moves out/data. Needs the .NET SDK (runtimes/csharp/global.json) and `npm ci` here first (buf).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
inputs=$here/../../csharp/benchmarks/bench-inputs.sh
data=${NINO_BENCH_DATA:-$here/out/data}

"$inputs" data "$data"

rm -rf "$here/gen"
"$inputs" codegen ts "$here/gen" --name model.ts --import-extension .ts --roots "$(cat "$data/roots.txt")"

protos=$(mktemp -d)
trap 'rm -rf "$protos"' EXIT
"$inputs" protos "$protos"
(cd "$here" && npx buf generate "$protos" --template buf.gen.yaml)
