#!/usr/bin/env bash
# The Go benchmark's inputs, from the .NET suite (runtimes/csharp/benchmarks):
#   data/        each case's bytes (Nino.Benchmark --write-data): <Case>.nino.bin, <Case>.protobuf.bin, cases.json (each
#                case's .NET type) and roots.txt (nino-gen's --roots: the case types that are not [NinoType]s)
#   model/       the cases' types and codecs (nino-gen --lang go on Nino.Benchmark.Schema, with roots.txt), which the
#                benchmark looks up by each case's .NET type (model.NinoCodecOf): a new C# case needs no Go edit
#   benchpb/     with --proto, only these: the Protocol Buffers messages of the .NET suite's .proto files (cases.proto,
#                workloads.proto), whose bytes protobuf-net writes (buf.gen.yaml; protoc-gen-go and buf on PATH)
# With --data, only data/ (CI: the committed model/ is current, ci.yml checks it). NINO_BENCH_DATA moves data/.
# Needs the .NET SDK (runtimes/csharp/global.json).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
inputs=$here/../../csharp/benchmarks/bench-inputs.sh
data=${NINO_BENCH_DATA:-$here/data}

if [[ ${1:-} == --proto ]]; then
  protos=$(mktemp -d)
  trap 'rm -rf "$protos"' EXIT
  "$inputs" protos "$protos"
  rm -rf "$here/benchpb"
  (cd "$here" && ${BUF:-npx -y @bufbuild/buf} generate "$protos" --template buf.gen.yaml)
  exit 0
fi

"$inputs" data "$data"
[[ ${1:-} == --data ]] && exit 0

roots=$(cat "$data/roots.txt")
rm -rf "$here/model"
"$inputs" codegen go "$here/model" --package model --tags json --roots "$roots"
